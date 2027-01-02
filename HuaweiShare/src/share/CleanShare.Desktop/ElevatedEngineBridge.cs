using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using CleanShare.LiveProbe;

namespace CleanShare.Desktop;

internal sealed record EnginePipePacket(
    string Kind,
    string? SessionId = null,
    string? State = null,
    string? Message = null,
    IncomingApprovalRequest? Approval = null,
    TransferProgress? Progress = null,
    CompletedBatchResult? Completed = null,
    bool? Approved = null);

/// <summary>
/// Manages either an in-process zero-UAC ShareReceiverHost (default) OR an on-demand elevated
/// Intel HCI engine worker over a user-scoped Named Pipe (zero UAC on startup).
/// </summary>
internal sealed class ReceiverEngineClient : IAsyncDisposable
{
    private readonly ShareSettings settings;
    private readonly ReceiverCallbacks callbacks;
    private readonly SemaphoreSlim lifecycleGate = new(1, 1);

    private CancellationTokenSource? runCts;
    private Task? runTask;
    private ShareReceiverHost? inProcHost;
    private Process? workerProcess;
    private StreamWriter? pipeWriter;

    public bool IsRunning => runTask is { IsCompleted: false };
    public bool IsElevatedWorker => workerProcess is { HasExited: false };
    public string StatusSummary { get; private set; } = "未启动";

    public ReceiverEngineClient(ShareSettings settings, ReceiverCallbacks callbacks)
    {
        this.settings = settings;
        this.callbacks = callbacks;
    }

    private async Task<bool> ApproveIncomingAsync(IncomingApprovalRequest request, CancellationToken ct)
    {
        if (callbacks.OnIncomingApprovalAsync == null) return false;
        ct.ThrowIfCancellationRequested();
        return await callbacks.OnIncomingApprovalAsync(request, ct);
    }

    public async Task StartInProcessAsync(RadioBackendKind backend = RadioBackendKind.Auto)
    {
        await lifecycleGate.WaitAsync();
        try
        {
            await StopCoreAsync();
            runCts = new CancellationTokenSource();
            var ct = runCts.Token;
            var hostCallbacks = new ReceiverCallbacks
            {
                OnStateChanged = (state, msg) =>
                {
                    StatusSummary = msg;
                    callbacks.OnStateChanged?.Invoke(state, msg);
                },
                OnIncomingApprovalAsync = ApproveIncomingAsync,
                OnProgress = callbacks.OnProgress,
                OnCompleted = callbacks.OnCompleted,
                OnFailed = callbacks.OnFailed,
            };

            inProcHost = new ShareReceiverHost(
                settings.ReceiveDirectory,
                backend,
                settings.DisplayName,
                hostCallbacks,
                settings.PreserveSubdirectories);

            runTask = Task.Run(async () =>
            {
                try
                {
                    await inProcHost.RunAsync(ct);
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    StatusSummary = $"接收启动失败：{ex.Message}";
                    callbacks.OnStateChanged?.Invoke("error", StatusSummary);
                }
            });
        }
        finally { lifecycleGate.Release(); }
    }

    public async Task StartElevatedWorkerAsync(string exePath, bool loopbackNoRunAs = false)
    {
        await lifecycleGate.WaitAsync();
        NamedPipeServerStream? connecting = null;
        try
        {
            await StopCoreAsync();
            runCts = new CancellationTokenSource();
            var ct = runCts.Token;
            string pipeName = "HuaweiShareLocal.Engine." + Guid.NewGuid().ToString("N");
            string pipeSecret = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));

            // Use explicit TokenUser SID ACL instead of PipeOptions.CurrentUserOnly so a UAC-elevated
            // split-token child process (TokenOwner = BUILTIN\Administrators, same TokenUser SID)
            // can connect cleanly while still kernel-blocking every other user account.
            var pipeSecurity = new PipeSecurity();
            var currentUserSid = WindowsIdentity.GetCurrent().User
                ?? throw new IOException("无法获取当前 Windows 用户安全标识。");
            pipeSecurity.AddAccessRule(new PipeAccessRule(currentUserSid, PipeAccessRights.FullControl, AccessControlType.Allow));
            var server = connecting = NamedPipeServerStreamAcl.Create(
                pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous, 0, 0, pipeSecurity);

            var psi = new ProcessStartInfo(exePath)
            {
                UseShellExecute = !loopbackNoRunAs,
                Verb = loopbackNoRunAs ? "" : "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
                CreateNoWindow = loopbackNoRunAs,
                WorkingDirectory = Path.GetDirectoryName(exePath) ?? AppContext.BaseDirectory
            };
            foreach (string argument in new[] { "--elevated-engine", "--pipe", pipeName, "--pipe-secret", pipeSecret,
                "--owner-pid", Environment.ProcessId.ToString(), "--name", settings.DisplayName,
                "--out-dir", settings.ReceiveDirectory }) psi.ArgumentList.Add(argument);
            if (loopbackNoRunAs) psi.ArgumentList.Add("--loopback-NoRunAs");
            if (!settings.PreserveSubdirectories) psi.ArgumentList.Add("--flatten");

            workerProcess = Process.Start(psi) ?? throw new IOException("无法启动增强接收引擎进程。");
            using var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectTimeout.CancelAfter(TimeSpan.FromSeconds(25));
            var waitConn = server.WaitForConnectionAsync(connectTimeout.Token);
            var waitExit = workerProcess.WaitForExitAsync(connectTimeout.Token);
            if (await Task.WhenAny(waitConn, waitExit) == waitExit)
            {
                server.Dispose();
                throw new IOException("增强接收引擎未完成授权或已提前退出。");
            }
            await waitConn;

            pipeWriter = new StreamWriter(server, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            var reader = new StreamReader(server, Encoding.UTF8, leaveOpen: true);

            string? helloLine = await reader.ReadLineAsync(connectTimeout.Token);
            var helloPkt = string.IsNullOrEmpty(helloLine) ? null : JsonSerializer.Deserialize<EnginePipePacket>(helloLine);
            if (helloPkt?.Kind != "hello" || !string.Equals(helloPkt.Message, pipeSecret, StringComparison.Ordinal))
            {
                pipeWriter = null;
                server.Dispose();
                throw new IOException("增强接收引擎管道身份核验失败。");
            }

            runTask = Task.Run(async () =>
            {
                try
                {
                    while (!ct.IsCancellationRequested)
                    {
                        string? line = await reader.ReadLineAsync(ct);
                        if (line == null) break;
                        var pkt = JsonSerializer.Deserialize<EnginePipePacket>(line);
                        if (pkt == null) continue;
                        await HandleWorkerPacketAsync(pkt, ct);
                    }
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    StatusSummary = $"增强引擎通信中断：{ex.Message}";
                    callbacks.OnStateChanged?.Invoke("error", StatusSummary);
                }
                finally
                {
                    pipeWriter = null;
                    server.Dispose();
                    callbacks.OnStateChanged?.Invoke("stopped", "接收已停止");
                }
            });
            connecting = null; // the reader task now owns the connected server
        }
        catch
        {
            connecting?.Dispose();
            pipeWriter = null;
            await StopCoreAsync();
            throw;
        }
        finally { lifecycleGate.Release(); }
    }

    private async Task HandleWorkerPacketAsync(EnginePipePacket pkt, CancellationToken ct)
    {
        switch (pkt.Kind)
        {
            case "state":
                StatusSummary = pkt.Message ?? "";
                callbacks.OnStateChanged?.Invoke(pkt.State ?? "ready", StatusSummary);
                break;
            case "approval-request" when pkt.Approval != null:
                _ = Task.Run(async () =>
                {
                    bool approved = false;
                    var approval = pkt.Approval;
                    try
                    {
                        approved = await ApproveIncomingAsync(approval, ct);
                    }
                    catch { approved = false; }
                    await SendToWorkerAsync(new EnginePipePacket("approval-reply", SessionId: approval.SessionId, Approved: approved));
                });
                break;
            case "progress" when pkt.Progress != null:
                callbacks.OnProgress?.Invoke(pkt.Progress);
                break;
            case "completed" when pkt.Completed != null:
                callbacks.OnCompleted?.Invoke(pkt.Completed);
                break;
            case "failed":
                callbacks.OnFailed?.Invoke(pkt.SessionId ?? "", pkt.Message ?? "传输失败");
                break;
        }
    }

    public void CancelActiveTransfer()
    {
        inProcHost?.CancelActiveTransfer();
        if (pipeWriter != null)
            _ = SendToWorkerAsync(new EnginePipePacket("cancel"));
    }

    private async Task SendToWorkerAsync(EnginePipePacket pkt)
    {
        try
        {
            var writer = pipeWriter;
            if (writer != null)
                await writer.WriteLineAsync(JsonSerializer.Serialize(pkt));
        }
        catch { }
    }

    public async Task StopAsync()
    {
        await lifecycleGate.WaitAsync();
        try { await StopCoreAsync(); }
        finally { lifecycleGate.Release(); }
    }

    private async Task StopCoreAsync()
    {
        if (pipeWriter != null)
        {
            await SendToWorkerAsync(new EnginePipePacket("stop"));
        }
        try { runCts?.Cancel(); } catch { }
        if (runTask != null)
        {
            await runTask.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            runTask = null;
        }
        if (inProcHost != null)
        {
            await inProcHost.DisposeAsync();
            inProcHost = null;
        }
        if (workerProcess != null)
        {
            try
            {
                if (!workerProcess.HasExited && !workerProcess.WaitForExit(2000))
                    workerProcess.Kill();
            }
            catch { }
            workerProcess.Dispose();
            workerProcess = null;
        }
        runCts?.Dispose();
        runCts = null;
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        lifecycleGate.Dispose();
    }

    /// <summary>
    /// Entrypoint executed inside the elevated engine child process (or --loopback-NoRunAs self-test process).
    /// </summary>
    public static async Task<int> RunWorkerMainAsync(string[] args)
    {
        string pipeName = "", pipeSecret = "", displayName = "HuaweiShare-PC", outDir = "";
        int ownerPid = 0;
        bool loopback = false;
        bool preserveSubdirectories = true;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--pipe" && i + 1 < args.Length) pipeName = args[++i];
            else if (args[i] == "--pipe-secret" && i + 1 < args.Length) pipeSecret = args[++i];
            else if (args[i] == "--owner-pid" && i + 1 < args.Length) int.TryParse(args[++i], out ownerPid);
            else if (args[i] == "--name" && i + 1 < args.Length) displayName = args[++i];
            else if (args[i] == "--out-dir" && i + 1 < args.Length) outDir = args[++i];
            else if (args[i] == "--loopback-NoRunAs") loopback = true;
            else if (args[i] == "--flatten") preserveSubdirectories = false;
        }
        if (string.IsNullOrEmpty(pipeName) || string.IsNullOrEmpty(pipeSecret) || ownerPid <= 0) return 2;

        using var cts = new CancellationTokenSource();
        using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await client.ConnectAsync(15000, cts.Token);
        using var writer = new StreamWriter(client, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        using var reader = new StreamReader(client, Encoding.UTF8, leaveOpen: true);
        var writeLock = new SemaphoreSlim(1, 1);

        async Task SendAsync(EnginePipePacket pkt)
        {
            await writeLock.WaitAsync(cts.Token);
            try { await writer.WriteLineAsync(JsonSerializer.Serialize(pkt)); }
            finally { writeLock.Release(); }
        }

        await SendAsync(new EnginePipePacket("hello", Message: pipeSecret));

        // Monitor owner PID so worker exits automatically if UI crashes or closes.
        _ = Task.Run(async () =>
        {
            try
            {
                using var owner = Process.GetProcessById(ownerPid);
                await owner.WaitForExitAsync(cts.Token);
                cts.Cancel();
            }
            catch { cts.Cancel(); }
        });

        var approvals = new ConcurrentDictionary<string, TaskCompletionSource<bool>>();
        ShareReceiverHost? host = null;

        var readLoop = Task.Run(async () =>
        {
            try
            {
                while (!cts.IsCancellationRequested)
                {
                    string? line = await reader.ReadLineAsync(cts.Token);
                    if (line == null) { cts.Cancel(); break; }
                    var pkt = JsonSerializer.Deserialize<EnginePipePacket>(line);
                    if (pkt == null) continue;
                    if (pkt.Kind == "stop") { cts.Cancel(); break; }
                    if (pkt.Kind == "cancel") { host?.CancelActiveTransfer(); }
                    if (pkt.Kind == "approval-reply" && pkt.SessionId != null &&
                        approvals.TryRemove(pkt.SessionId, out var tcs))
                    {
                        tcs.TrySetResult(pkt.Approved == true);
                    }
                }
            }
            catch { cts.Cancel(); }
        });

        if (loopback)
        {
            // Deterministic cross-process pipe protocol test without hardware radio or UAC.
            await SendAsync(new EnginePipePacket("state", State: "ready", Message: $"{displayName} · 跨进程管道回环就绪"));
            var req = new IncomingApprovalRequest("LOOP-01", "Pura 80 Pro", IncomingOfferKind.Files,
                [new OfferedFile("test.bin", 4096)], 4096, null);
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            approvals[req.SessionId] = tcs;
            await SendAsync(new EnginePipePacket("approval-request", SessionId: req.SessionId, Approval: req));
            bool ok = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(10), cts.Token);
            if (ok)
            {
                await SendAsync(new EnginePipePacket("progress", SessionId: req.SessionId,
                    Progress: new TransferProgress(req.SessionId, true, 2048, 4096, 1024 * 1024, 50, "test.bin")));
                await SendAsync(new EnginePipePacket("progress", SessionId: req.SessionId,
                    Progress: new TransferProgress(req.SessionId, true, 4096, 4096, 1024 * 1024, 100, "test.bin")));
                await SendAsync(new EnginePipePacket("completed", SessionId: req.SessionId,
                    Completed: new CompletedBatchResult(req.SessionId, true, IncomingOfferKind.Files, "Pura 80 Pro", outDir,
                        [new ReceivedFileRecord(1, "file_001_test.bin", 4096, "00")], null)));
            }
            await readLoop.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            return 0;
        }

        host = new ShareReceiverHost(outDir, RadioBackendKind.IntelExtended, displayName, new ReceiverCallbacks
        {
            OnStateChanged = (st, msg) => _ = SendAsync(new EnginePipePacket("state", State: st, Message: msg)),
            OnIncomingApprovalAsync = async (req, ct) =>
            {
                var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                approvals[req.SessionId] = tcs;
                await SendAsync(new EnginePipePacket("approval-request", SessionId: req.SessionId, Approval: req));
                using var reg = ct.Register(() => tcs.TrySetCanceled());
                return await tcs.Task;
            },
            OnProgress = p => _ = SendAsync(new EnginePipePacket("progress", SessionId: p.SessionId, Progress: p)),
            OnCompleted = c => _ = SendAsync(new EnginePipePacket("completed", SessionId: c.SessionId, Completed: c)),
            OnFailed = (sid, msg) => _ = SendAsync(new EnginePipePacket("failed", SessionId: sid, Message: msg)),
        }, preserveSubdirectories);

        try { await host.RunAsync(cts.Token); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { await SendAsync(new EnginePipePacket("state", State: "error", Message: ex.Message)); }
        finally { await host.DisposeAsync(); }
        return 0;
    }
}
