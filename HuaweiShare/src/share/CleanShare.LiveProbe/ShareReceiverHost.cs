using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CleanShare.Dtcp;
using NearbyShare;
using Windows.Devices.Bluetooth;

namespace CleanShare.LiveProbe;

/// <summary>
/// Continuous multi-batch receiver host shared by CLI (--continuous) and CleanShare.Desktop.
/// Stays alive across completed transfers, rejections, cancellations, and peer disconnects.
/// </summary>
internal sealed class ShareReceiverHost : IAsyncDisposable
{
    private readonly string outputDirectory;
    private readonly RadioBackendKind requestedBackend;
    private readonly string displayName;
    private readonly ReceiverCallbacks callbacks;
    private readonly bool preserveSubdirectories;
    private readonly string? eventsPath;

    private readonly object activeTransferGate = new();
    private CancellationTokenSource? activeTransferCts;
    private RadioBackendKind activeBackend;

    public RadioBackendKind ActiveBackend => activeBackend;
    public string ActiveBackendSummary { get; private set; } = "";

    public ShareReceiverHost(
        string outputDirectory,
        RadioBackendKind requestedBackend,
        string displayName,
        ReceiverCallbacks callbacks,
        bool preserveSubdirectories = true,
        string? eventsPath = null)
    {
        this.outputDirectory = Path.GetFullPath(outputDirectory);
        this.requestedBackend = requestedBackend;
        this.displayName = displayName;
        this.callbacks = callbacks;
        this.preserveSubdirectories = preserveSubdirectories;
        this.eventsPath = eventsPath;
        _ = ShareAdvertisement.ScanResponsePayload(displayName);
    }

    public void CancelActiveTransfer()
    {
        lock (activeTransferGate)
        {
            try { activeTransferCts?.Cancel(); } catch { }
        }
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var probe = await RadioBackendSelector.ProbeAsync(cancellationToken);
        if (!probe.HasBluetoothAdapter)
            throw new IOException("未检测到本机默认蓝牙适配器。");

        activeBackend = RadioBackendSelector.SelectBackend(
            requestedBackend, probe.IsIntelRadio, probe.IsAdministrator, probe.IsExtendedAdvertisingSupported);

        if (activeBackend is RadioBackendKind.IntelExtended or RadioBackendKind.IntelLegacy)
            IntelAdvertisement.ValidateEnvironment();

        ActiveBackendSummary = activeBackend switch
        {
            RadioBackendKind.IntelExtended => "Intel 扩展广播（完整可见）",
            RadioBackendKind.IntelLegacy => "Intel 传统广播",
            RadioBackendKind.WinRtExtended => probe.IsIntelRadio && !probe.IsAdministrator
                ? "Windows 原生扩展广播（免管理员模式）"
                : "Windows 原生扩展广播（非 Intel 兼容模式）",
            RadioBackendKind.WinRtCombined => "Windows 传统组合广播（兼容模式）",
            _ => "Windows 传统广播"
        };

        using var rsa = RSA.Create(2048);
        var adapter = await BluetoothAdapter.GetDefaultAsync().AsTask(cancellationToken)
            ?? throw new IOException("未检测到本机默认蓝牙适配器。");
        byte[] localMac = Convert.FromHexString(adapter.BluetoothAddress.ToString("X12"));
        byte[] spki = rsa.ExportSubjectPublicKeyInfo();

        Directory.CreateDirectory(outputDirectory);
        using var eventWriter = eventsPath == null ? null : new StreamWriter(
            new FileStream(eventsPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read),
            new UTF8Encoding(false)) { AutoFlush = true };
        var logLock = new object();
        bool logClosed = false;

        void Log(string kind, object details)
        {
            lock (logLock)
            {
                if (logClosed || eventWriter == null) return;
                eventWriter.WriteLine(JsonSerializer.Serialize(new { time = DateTimeOffset.UtcNow, kind, details }));
            }
        }

        ReceiverLink? link = null;
        await using var gatt = new GattTransport();
        using var winRtLegacy = activeBackend is RadioBackendKind.WinRtLegacy or RadioBackendKind.WinRtCombined
            ? new ShareBeaconSet(localMac, spki, activeBackend == RadioBackendKind.WinRtCombined ? displayName : null)
            : null;
        using var winRtExtended = activeBackend == RadioBackendKind.WinRtExtended
            ? new WinRtExtendedAdvertisement(localMac, spki, displayName)
            : null;
        var intelAdvertisement = activeBackend is RadioBackendKind.IntelExtended or RadioBackendKind.IntelLegacy
            ? new IntelAdvertisement(activeBackend == RadioBackendKind.IntelExtended)
            : null;

        var sessions = new ConcurrentDictionary<string, KeyResponder>();
        ReceiverLink.Peer? expectedTcpPeer = null;
        int dtcpSessionSeq = 0;
        using var receivingGate = new SemaphoreSlim(1, 1);
        string? selectedBleConnection = null;

        gatt.Status += s => Log("gatt-status", new { status = s });
        if (winRtLegacy != null) winRtLegacy.Status += s => Log("manufacturer-status", new { status = s });
        if (winRtExtended != null) winRtExtended.Status += s => Log("winrt-extended-status", new { status = s });
        if (intelAdvertisement != null) intelAdvertisement.Status += s => Log("intel-status", new { status = s });

        gatt.Disconnected += connection =>
        {
            Interlocked.CompareExchange(ref selectedBleConnection, null, connection.Id);
            if (sessions.TryRemove(connection.Id, out var session))
                session.Dispose();
            Log("ble-disconnected", new { closed = true });
            intelAdvertisement?.ResumeAfterDisconnect();
        };

        try
        {
            callbacks.OnStateChanged?.Invoke("starting", "正在准备蓝牙广播…");

            async Task HandleTcpClientAsync(TcpClient client, IPAddress local, ReceiverLink.Peer peer, CancellationToken linkToken)
            {
                using var controlLifetime = CancellationTokenSource.CreateLinkedTokenSource(linkToken);
                controlLifetime.CancelAfter(TimeSpan.FromSeconds(60));
                var controlToken = controlLifetime.Token;
                using (var responder = new KeyResponder(rsa, localMac, peer.PublicHash))
                {
                    var remote = (IPEndPoint)client.Client.RemoteEndPoint!;
                    await using var applications = new PeerApplicationChannels(
                        local, remote.Address, TimeSpan.FromSeconds(180), linkToken);
                    CancellationToken appToken = applications.Token;
                    Task? appTask = null;

                    async Task RunDtcpSessionAsync()
                    {
                        bool ownsReceiver = false;
                        CancellationTokenSource? sessionCts = null;
                        string sessionId = "0000";
                        try
                        {
                            Stream cmdRawStream = await applications.WaitForStreamAsync("DTCP:Cmd", appToken);
                            var command = new DtcpCommandStream(cmdRawStream);
                            await command.WriteLineAsync("Huawei.DTCP.Version:800", appToken);
                            string peerVerLine = await command.ReadRequiredLineAsync(appToken);
                            int peerVersion = DtcpProtocolConstants.ParseVersion(peerVerLine);

                            int seq = ((Interlocked.Increment(ref dtcpSessionSeq) - 1) % 1024) + 1;
                            sessionId = seq.ToString("D4", CultureInfo.InvariantCulture);
                            await command.WriteLineAsync(sessionId, appToken);

                            Stream dataRawStream = await applications.WaitForStreamAsync("DTCP:Data", appToken);
                            string returnedSession = await DtcpPreviewCodec.ReadUtfAsync(dataRawStream, appToken);
                            string normReturned = returnedSession.Trim();
                            if (normReturned.StartsWith("Session:", StringComparison.OrdinalIgnoreCase))
                                normReturned = normReturned["Session:".Length..].Trim();

                            if (!string.Equals(returnedSession, sessionId, StringComparison.Ordinal) &&
                                !(int.TryParse(normReturned, NumberStyles.None, CultureInfo.InvariantCulture, out int parsedRet) && parsedRet == seq))
                                throw new InvalidDataException("DTCP 数据通道会话不匹配。");

                            var offer = await IncomingOfferCodec.ReadOfferAsync(dataRawStream, peerVersion, appToken);
                            Log("dtcp-offer-ready", new { peerVersion, kind = offer.Kind.ToString(), sender = offer.SenderName });

                            ownsReceiver = receivingGate.Wait(0);
                            if (!ownsReceiver)
                            {
                                await command.WriteLineAsync(DtcpProtocolConstants.Reject, appToken);
                                return;
                            }

                            // The setup timeout must not interrupt a large accepted transfer.
                            controlLifetime.CancelAfter(Timeout.Infinite);
                            sessionCts = CancellationTokenSource.CreateLinkedTokenSource(linkToken);
                            lock (activeTransferGate) { activeTransferCts = sessionCts; }

                            if (offer.Kind == IncomingOfferKind.Text)
                            {
                                var req = new IncomingApprovalRequest(
                                    sessionId, offer.SenderName, IncomingOfferKind.Text,
                                    [], Encoding.UTF8.GetByteCount(offer.TextContent ?? ""),
                                    offer.TextContent);
                                var saved = await ReceiveBatch.RunTextAsync(
                                    command, offer, outputDirectory,
                                    async (_, ct) =>
                                    {
                                        if (callbacks.OnIncomingApprovalAsync == null) return false;
                                        return await callbacks.OnIncomingApprovalAsync(req, ct);
                                    },
                                    Log, sessionCts.Token);
                                if (saved.Count > 0)
                                {
                                    string batchDir = Path.GetDirectoryName(Path.Combine(outputDirectory, saved[0].SavedFileName)) ?? outputDirectory;
                                    callbacks.OnCompleted?.Invoke(new CompletedBatchResult(
                                        sessionId, true, IncomingOfferKind.Text, offer.SenderName, batchDir,
                                        saved, offer.TextContent));
                                }
                                return;
                            }

                            var preview = offer.FilePreview!;
                            var savedFiles = await ReceiveBatch.RunAsync(
                                command, preview, local, remote.Address, outputDirectory,
                                async (offeredFiles, ct) =>
                                {
                                    var req = new IncomingApprovalRequest(
                                        sessionId, offer.SenderName, IncomingOfferKind.Files,
                                        offeredFiles, preview.TotalBytes, null);
                                    if (callbacks.OnIncomingApprovalAsync == null) return await ReceiveBatch.AskAsync(offeredFiles, ct);
                                    return await callbacks.OnIncomingApprovalAsync(req, ct);
                                },
                                Log, sessionCts.Token,
                                samples: null, onAccepted: null,
                                preserveSubdirectories: preserveSubdirectories,
                                onProgress: callbacks.OnProgress,
                                sessionId: sessionId);

                            if (savedFiles.Count > 0)
                            {
                                // Saved names include the batch directory followed by any nested sender path.
                                string batchDir = Path.Combine(outputDirectory, savedFiles[0].SavedFileName.Split('\\', '/')[0]);
                                string? maybeText = TryReadSmallTextNote(outputDirectory, savedFiles);
                                callbacks.OnCompleted?.Invoke(new CompletedBatchResult(
                                    sessionId, true, maybeText != null ? IncomingOfferKind.Text : IncomingOfferKind.Files,
                                    offer.SenderName, batchDir, savedFiles, maybeText));
                            }
                        }
                        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                        {
                            callbacks.OnFailed?.Invoke(sessionId, "已取消本次接收");
                            Log("dtcp-session-cancelled", new { sessionId });
                        }
                        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                        {
                            callbacks.OnFailed?.Invoke(sessionId, ex.Message);
                            Log("dtcp-session-error", new { sessionId, type = ex.GetType().Name, ex.Message });
                        }
                        finally
                        {
                            lock (activeTransferGate)
                            {
                                if (ReferenceEquals(activeTransferCts, sessionCts))
                                    activeTransferCts = null;
                            }
                            sessionCts?.Dispose();
                            if (ownsReceiver) receivingGate.Release();
                            // A peer can leave its control socket open after sending the final acknowledgment.
                            controlLifetime.CancelAfter(TimeSpan.FromSeconds(2));
                        }
                    }

                    try
                    {
                        var stream = client.GetStream();
                        var frames = new FrameStream();
                        var buffer = new byte[8192];
                        while (!controlToken.IsCancellationRequested)
                        {
                            int count = await stream.ReadAsync(buffer, controlToken);
                            if (count == 0) break;
                            foreach (var frame in frames.Feed(buffer.AsSpan(0, count)))
                            {
                                if (frame.Type == 0)
                                {
                                    foreach (var wire in responder.Handle(frame))
                                        await stream.WriteAsync(wire, controlToken);
                                }
                                else
                                {
                                    var body = responder.DecryptTcpChannel(frame, null);
                                    try
                                    {
                                        if (frame.Type == 4)
                                        {
                                            var resource = DataNegotiation.ReadResource(body);
                                            try
                                            {
                                                if (resource.Command == 3)
                                                {
                                                    var channel = SocketResource.DecodeInfo(resource.Body, 0, null);
                                                    byte[] reply = applications.Open(channel);
                                                    try { await stream.WriteAsync(responder.PackChannel(4, reply), controlToken); }
                                                    finally { CryptographicOperations.ZeroMemory(reply); }
                                                    appTask ??= RunDtcpSessionAsync();
                                                }
                                            }
                                            finally
                                            {
                                                CryptographicOperations.ZeroMemory(resource.Body);
                                                foreach (var f in resource.Metadata) CryptographicOperations.ZeroMemory(f.Value);
                                            }
                                        }
                                    }
                                    finally { CryptographicOperations.ZeroMemory(body); }
                                }
                            }
                        }
                    }
                    catch (OperationCanceledException) { }
                    catch (Exception ex) { Log("tcp-error", new { error = ex.Message }); }
                    finally
                    {
                        if (ReferenceEquals(Interlocked.CompareExchange(ref expectedTcpPeer, null, peer), peer)
                            && !sessions.ContainsKey(peer.DeviceId))
                            Interlocked.CompareExchange(ref selectedBleConnection, null, peer.DeviceId);
                        await applications.DisposeAsync();
                        if (appTask != null) await appTask;
                    }
                }
            }

            void Ready() => callbacks.OnStateChanged?.Invoke("ready", $"{displayName} · {ActiveBackendSummary}");
            link = new ReceiverLink(HandleTcpClientAsync, active =>
            {
                if (active) callbacks.OnStateChanged?.Invoke("linking", "正在建立附近接收通道…");
                else Ready();
            }, Log, cancellationToken);

            async Task<P2pConfiguration?> OpenForAsync(string deviceId)
            {
                var peer = Volatile.Read(ref expectedTcpPeer);
                if (peer == null || peer.DeviceId != deviceId) return null;
                try
                {
                    var config = await link.TryOpenAsync(peer);
                    if (config == null && ShareHotspot.InUse)
                        callbacks.OnStateChanged?.Invoke("busy", ShareHotspot.BusyMessage);
                    return config;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (Exception error)
                {
                    Log("receive-channel-unavailable", new { error = error.GetType().Name });
                    callbacks.OnStateChanged?.Invoke("busy", "暂时无法建立 Wi-Fi 直连，请稍后重试。");
                    return null;
                }
            }

            gatt.FrameReceived = async (connection, frame) =>
            {
                var selected = Interlocked.CompareExchange(ref selectedBleConnection, connection.Id, null);
                if (selected != null && !string.Equals(selected, connection.Id, StringComparison.Ordinal))
                    return;

                var responder = sessions.GetOrAdd(connection.Id, _ => new KeyResponder(rsa, localMac));
                if (frame.Type == 0)
                {
                    foreach (var wire in responder.Handle(frame))
                        await gatt.SendAsync(connection, wire);

                    if (responder.Stage == KeyExchangeStage.ReadyForChannelNegotiation)
                    {
                        if (responder.PeerPublicHash is not { } peerHash) throw new InvalidDataException("无法核对接收端身份。");
                        Volatile.Write(ref expectedTcpPeer, new ReceiverLink.Peer(connection.Id, peerHash));
                        Log("ble-handshake-complete", new { ready = true });
                    }
                }
                else
                {
                    var body = responder.DecryptChannel(frame);
                    try
                    {
                        if (frame.Type == 4)
                        {
                            var resource = DataNegotiation.ReadResource(body);
                            try
                            {
                                if (resource.Command == 1)
                                {
                                    var request = DataNegotiation.DecodeRequest(resource.Body);
                                    var config = request.RequestedChannel is 0 or 3 && request.Capabilities.Any(f => f.Tag == 3)
                                        ? await OpenForAsync(connection.Id) : null;
                                    if (config == null)
                                    {
                                        var refused = DataNegotiation.EncodeResponse(new(request.RequestedChannel, 2, []));
                                        await gatt.SendAsync(connection, responder.PackChannel(4, DataNegotiation.PackResource(2, refused)));
                                        return;
                                    }
                                    var first = P2pReceivePlan.Start(request, config);
                                    try
                                    {
                                        await gatt.SendAsync(connection, responder.PackChannel(first.MessageType, first.Payload));
                                        Log("p2p-config-sent", new { proactive = first.ChannelResponseDeferred });
                                    }
                                    finally { CryptographicOperations.ZeroMemory(first.Payload); }
                                }
                            }
                            finally
                            {
                                CryptographicOperations.ZeroMemory(resource.Body);
                                foreach (var f in resource.Metadata) CryptographicOperations.ZeroMemory(f.Value);
                            }
                        }
                        else if (frame.Type == 33)
                        {
                            var command = P2pCodec.Decode(body);
                            if (command.Command == P2pCommand.RequestJoin)
                            {
                                var config = await OpenForAsync(connection.Id);
                                if (config == null) return;
                                await gatt.SendAsync(connection, responder.PackChannel(33, P2pCodec.Encode(P2pCommand.SendGcInfo, P2pCodec.Configuration(config))));
                                Log("p2p-config-sent", new { requestJoin = true });
                            }
                        }
                    }
                    finally { CryptographicOperations.ZeroMemory(body); }
                }
            };

            await gatt.CreateAsync();
            gatt.Advertise(ShareAdvertisement.ScanResponsePayload(displayName));
            var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
            while (gatt.AdvertisementStatus != "Started" && DateTimeOffset.UtcNow < deadline)
                await Task.Delay(100, cancellationToken);
            if (gatt.AdvertisementStatus != "Started")
                throw new IOException($"GATT 广播未能启动：{gatt.AdvertisementStatus}");

            if (intelAdvertisement != null)
            {
                await intelAdvertisement.StartAsync(localMac, spki, displayName);
            }
            else if (winRtExtended != null)
            {
                winRtExtended.Start();
                deadline = DateTimeOffset.UtcNow.AddSeconds(10);
                while (!winRtExtended.Started && DateTimeOffset.UtcNow < deadline)
                    await Task.Delay(100, cancellationToken);
                if (!winRtExtended.Started)
                    throw new IOException($"WinRT 扩展广播未能启动：{winRtExtended.AdvertisementStatus}");
            }
            else if (winRtLegacy != null)
            {
                winRtLegacy.Start();
                deadline = DateTimeOffset.UtcNow.AddSeconds(10);
                while (!winRtLegacy.Started && DateTimeOffset.UtcNow < deadline)
                    await Task.Delay(100, cancellationToken);
                if (!winRtLegacy.Started)
                    throw new IOException("Windows BLE 广播未能启动。");
            }

            Log("receiver-ready", new { backend = RadioBackendSelector.ToWireName(activeBackend), displayName, continuous = true });
            Ready();

            try { await Task.Delay(Timeout.Infinite, cancellationToken); }
            catch (OperationCanceledException) { }
        }
        finally
        {
            CancelActiveTransfer();
            winRtExtended?.Dispose();
            winRtLegacy?.Dispose();
            if (intelAdvertisement != null)
            {
                try { await intelAdvertisement.DisposeAsync(); } catch { }
            }
            await gatt.DisposeAsync();
            if (link != null) await link.DisposeAsync();
            foreach (var s in sessions.Values) s.Dispose();
            sessions.Clear();
            Log("receiver-stopped", new { stopped = true });
            lock (logLock) logClosed = true;
            callbacks.OnStateChanged?.Invoke("stopped", "接收已停止");
        }
    }

    private static string? TryReadSmallTextNote(string root, IReadOnlyList<ReceivedFileRecord> files)
    {
        if (files.Count != 1 || files[0].ByteLength is <= 0 or > 65536) return null;
        string name = Path.GetFileName(files[0].SavedFileName);
        if (!name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)) return null;
        if (!name.Contains("分享文本", StringComparison.Ordinal) && !name.StartsWith("Text-", StringComparison.OrdinalIgnoreCase))
            return null;
        try { return File.ReadAllText(Path.Combine(root, files[0].SavedFileName), Encoding.UTF8); }
        catch { return null; }
    }

    public ValueTask DisposeAsync()
    {
        CancelActiveTransfer();
        return ValueTask.CompletedTask;
    }
}
