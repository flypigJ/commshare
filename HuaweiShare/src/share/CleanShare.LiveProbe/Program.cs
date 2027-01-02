using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CleanShare.DFile;
using NearbyShare;
using Windows.Devices.Bluetooth;

namespace CleanShare.LiveProbe;

public sealed record ReceivedFileRecord(
    ushort FileId,
    string SavedFileName,
    long ByteLength,
    string Sha256Hex);

public sealed record LiveProbeSummary(
    int BleHandshakes,
    int TcpHandshakes,
    int PreviewOffers,
    int CompletedTransfers,
    IReadOnlyList<ReceivedFileRecord> ReceivedFiles)
{
    public bool OfferObserved => PreviewOffers > 0;
    public bool FileTransferComplete => CompletedTransfers > 0 && ReceivedFiles.Count > 0;
}

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;

        if (args is ["discover"] or ["discover", "--legacy" or "--scan-only"])
            return await PhoneDiscovery.ListAsync(legacyOnly: args is [_, "--legacy"], invite: args is not [_, "--scan-only"]);
        if (args is ["check-phone", var name])
            return await PhoneDiscovery.CheckPairedAsync(name);
        if (args is ["handshake", var peer])
            return await PhoneGatt.RunAsync(peer);
        if (args is ["negotiate", var peerId])
            return await PhoneGatt.RunAsync(peerId, negotiateOnly: true);
        if (args is ["negotiate", var endpoint, "--notify"])
            return await PhoneGatt.RunAsync(endpoint, negotiateOnly: true, notify: true);
        if (args is ["--offer-check", var shortName])
            return await OfferCheck.RunAsync(shortName, false);
        if (args is ["--offer-check", var pcName, "--intel"])
            return await OfferCheck.RunAsync(pcName, true);
        if (args is ["--offer-check", var advertised, "--intel", "--events", var output])
            return await OfferCheck.RunAsync(advertised, true, output);
        if (args is ["send", var id, .. var paths] && paths.Length != 0)
            return await PhoneGatt.RunAsync(id, paths);
        if (args is ["send-text", var textId, var textBody])
            return await PhoneGatt.RunTextAsync(textId, textBody);
        if (args is ["radio-probe"])
        {
            var probe = await RadioBackendSelector.ProbeAsync();
            Console.WriteLine(JsonSerializer.Serialize(probe, new JsonSerializerOptions { WriteIndented = true }));
            return probe.HasBluetoothAdapter ? 0 : 1;
        }
        if (args is ["receive", "--continuous", .. var rest])
        {
            string outDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "HuaweiShareLocal");
            string broadcastName = "HuaweiShare-PC";
            string backendName = "auto";
            for (int i = 0; i < rest.Length; i += 2)
            {
                if (i + 1 >= rest.Length) return 2;
                if (rest[i] == "--out-dir") outDir = rest[i + 1];
                else if (rest[i] == "--name") broadcastName = rest[i + 1];
                else if (rest[i] == "--backend") backendName = rest[i + 1];
                else return 2;
            }
            using var continuousCts = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; continuousCts.Cancel(); };
            await using var host = new ShareReceiverHost(outDir, RadioBackendSelector.Parse(backendName), broadcastName,
                new ReceiverCallbacks
                {
                    OnStateChanged = (state, msg) => Console.WriteLine($"[{state}] {msg}"),
                    OnCompleted = res => Console.WriteLine($"[完成] {res.SenderOrPeerName} -> {res.OutputDirectory} ({res.Files.Count} 项)"),
                    OnFailed = (sid, msg) => Console.WriteLine($"[会话 {sid} 未完成] {msg}")
                });
            await host.RunAsync(continuousCts.Token);
            return 0;
        }
        if (args is ["--sender-test"])
            return await SenderChecks.RunAsync();
        if (args is ["--sender-test", "--verify-samples", var folder])
            return await SenderChecks.RunAsync(folder);

        if (args is ["--self-test"])
        {
            await RunLocalAdapterSelfTestAsync();
            return 0;
        }

        if (args is ["--check"])
        {
            try
            {
                Console.WriteLine(JsonSerializer.Serialize(IntelAdvertisement.ProbeRadio()));
                IntelAdvertisement.ValidateEnvironment();
                Console.WriteLine("Intel 广播前置检查通过。未启动蓝牙广播或 Wi-Fi Direct。");
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex.Message);
                return 1;
            }
        }

        CliOptions? options;
        try { options = ParseArgs(args); }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine(ex.Message);
            return 2;
        }
        if (options == null)
        {
            Console.Error.WriteLine("用法: CleanShare.LiveProbe receive [--out-dir <目录>] [--seconds 15..600] [--name <广播名>] [--backend <模式>] [--max-batches 1..100] [--summary-out <文件>] [--events <新文件>]");
            Console.Error.WriteLine("发送: CleanShare.LiveProbe discover，然后 send <发现编号> <文件> [其他文件...]");
            Console.Error.WriteLine("检查: CleanShare.LiveProbe --check | --self-test");
            Console.Error.WriteLine("发送端检查: discover | check-phone <配对名称> | handshake <发现编号> | --sender-test");
            return args is ["--help"] ? 0 : 2;
        }

        if (Console.IsInputRedirected || Console.IsOutputRedirected)
        {
            Console.Error.WriteLine("接收需要交互式控制台确认。");
            return 2;
        }
        using var instance = new Mutex(false, @"Local\CleanShareLocal.LiveProbe.Receiver", out bool created);
        if (!created)
        {
            Console.Error.WriteLine("当前会话已有接收器运行。");
            return 1;
        }
        Console.WriteLine($"接收目录为 {options.OutputDirectory}");
        using var cts = new CancellationTokenSource();
        ConsoleCancelEventHandler onCancel = (_, e) =>
        {
            e.Cancel = true;
            Console.WriteLine("\n[中断] 收到 Ctrl+C，正在安全关闭无线广播...");
            cts.Cancel();
        };
        Console.CancelKeyPress += onCancel;

        Task? stopTask = null;
        try
        {
            if (options.StopSignalPath != null)
            {
                string stopFile = Path.GetFullPath(options.StopSignalPath);
                stopTask = Task.Run(async () =>
                {
                    try
                    {
                        while (!File.Exists(stopFile))
                        {
                            await Task.Delay(150, cts.Token);
                        }

                        cts.Cancel();
                    }
                    catch (OperationCanceledException)
                    {
                    }
                });
            }

            var summary = await LiveShareReceiver.RunAsync(
                options.Seconds,
                options.EventsPath,
                options.OutputDirectory,
                options.Backend,
                options.DisplayName,
                cts.Token,
                options.MaxBatches);

            string summaryJson = JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true });
            if (options.SummaryOutPath != null)
            {
                string? parent = Path.GetDirectoryName(options.SummaryOutPath);
                if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                await File.WriteAllTextAsync(options.SummaryOutPath, summaryJson, new UTF8Encoding(false));
            }
            Console.WriteLine(summaryJson);
            return summary.FileTransferComplete ? 0 : (summary.OfferObserved ? 4 : 3);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[错误] {ex.GetType().Name}: {ex.Message}");
            return 1;
        }
        finally
        {
            cts.Cancel();
            if (stopTask != null)
            {
                await stopTask;
            }

            Console.CancelKeyPress -= onCancel;
        }
    }

    private sealed record CliOptions(
        int Seconds,
        string? EventsPath,
        string OutputDirectory,
        string Backend,
        string DisplayName,
        string? StopSignalPath,
        int MaxBatches,
        string? SummaryOutPath);

    private static CliOptions? ParseArgs(string[] args)
    {
        bool standalone = args is ["receive", ..];
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = standalone ? 1 : 0; i < args.Length;)
        {
            string arg = args[i];
            if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]) ||
                arg is not ("--events" or "--out-dir" or "--seconds" or "--name" or "--backend" or "--stop" or "--max-batches" or "--summary-out") ||
                !map.TryAdd(arg, args[i + 1])) return null;
            i += 2;
        }

        if (!standalone && (!map.ContainsKey("--events") || !map.ContainsKey("--out-dir"))) return null;
        if (!int.TryParse(map.GetValueOrDefault("--seconds", "180"), NumberStyles.None,
                CultureInfo.InvariantCulture, out int seconds) || seconds is < 15 or > 600) return null;
        if (!int.TryParse(map.GetValueOrDefault("--max-batches", "1"), NumberStyles.None,
                CultureInfo.InvariantCulture, out int maxBatches) || maxBatches is < 1 or > 100) return null;
        string backend = map.GetValueOrDefault("--backend", "intel-extended");
        if (backend is not ("auto" or "intel-extended" or "intel" or "winrt-extended" or "winrt" or "winrt-combined")) return null;
        string displayName = map.GetValueOrDefault("--name", "Independent-PC");
        _ = ShareAdvertisement.ScanResponsePayload(displayName);
        string? eventsPath = map.TryGetValue("--events", out var path) ? Path.GetFullPath(path) : null;
        if (eventsPath != null && (Path.Exists(eventsPath) || !Directory.Exists(Path.GetDirectoryName(eventsPath))))
            throw new ArgumentException("--events 必须指向已存在目录中的新文件路径。");
        string outDir = Path.GetFullPath(map.GetValueOrDefault("--out-dir",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "HuaweiShareLocal")));
        string? stopPath = map.GetValueOrDefault("--stop");
        string? summaryOut = map.TryGetValue("--summary-out", out var sumPath) ? Path.GetFullPath(sumPath) : null;
        return new CliOptions(seconds, eventsPath, outDir, backend, displayName, stopPath,
            maxBatches, summaryOut);
    }

    private static async Task RunLocalAdapterSelfTestAsync()
    {
        Console.WriteLine("=== CleanShare.LiveProbe 多块/扩展帧兼容接收器本机自检 ===");
        string tempRoot = Path.Combine(Path.GetTempPath(), "cleanshare-liveprobe-selftest-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempRoot);
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await using var dfileReceiver = new CleanShareLiveDFileReceiver(
                IPAddress.Loopback,
                IPAddress.Loopback,
                tempRoot,
                [new OfferedFile("photo-test.bin", 3500)],
                (kind, detail) => Console.WriteLine($"  [trace] {kind}: {JsonSerializer.Serialize(detail)}"),
                cts.Token);

            byte[] samplePayload = new byte[3500];
            RandomNumberGenerator.Fill(samplePayload);
            string expectedHash = Convert.ToHexString(SHA256.HashData(samplePayload));

            var recvTask = dfileReceiver.AcceptAndReceiveAllAsync(cts.Token);

            using var sender = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            var serverEp = new IPEndPoint(IPAddress.Loopback, dfileReceiver.Port);

            // 0. 模拟真机先发送 1472 字节全零 UDP PMTU 探测包（验证服务端丢弃探测包并继续等待 SETTING_FRAME）
            byte[] pmtuProbe = new byte[1472];
            await sender.SendAsync(pmtuProbe, serverEp, cts.Token);

            // 1. 模拟手机发送 32 字节标准或 108 字节扩展 SETTING_FRAME（[BE16 mtu=1472][BE16 connType=1][BE32 ver=2]...）
            byte[] phoneSettings = new byte[8 + 100];
            new DFileFrameHeader(DFileFrameType.Setting, 0, 0, 0, 100).WriteTo(phoneSettings);
            BinaryPrimitives.WriteUInt16BigEndian(phoneSettings.AsSpan(8, 2), 1472);
            BinaryPrimitives.WriteUInt16BigEndian(phoneSettings.AsSpan(10, 2), 1);
            BinaryPrimitives.WriteUInt32BigEndian(phoneSettings.AsSpan(12, 4), 2);
            await sender.SendAsync(phoneSettings, serverEp, cts.Token);

            var settingReply = await sender.ReceiveAsync(cts.Token);
            if (settingReply.Buffer.Length != 32 || settingReply.Buffer[0] != (byte)DFileFrameType.Setting)
            {
                throw new InvalidDataException($"未收到预期的 32 字节 SETTING_FRAME 回复（实际长度={settingReply.Buffer.Length}）。");
            }

            // 2. 发送 FILE_HEADER_FRAME (transId=1, 1 个 3500B 文件，分 4 块传输)
            byte[] headerFrame = DFileFrameCodec.EncodeFileHeaderFrame(
                sessionId: 0,
                transId: 1,
                [new DFileHeaderEntry(1, samplePayload.Length, "photo-test.bin")]);
            await sender.SendAsync(headerFrame, serverEp, cts.Token);

            var confirmReply = await sender.ReceiveAsync(cts.Token);
            var confirmedIds = DFileFrameCodec.DecodeFileIdListFrame(confirmReply.Buffer, DFileFrameType.FileHeaderConfirm);
            if (confirmedIds.Count != 1 || confirmedIds[0] != 1)
            {
                throw new InvalidDataException("未收到预期的 FILE_HEADER_CONFIRM_FRAME。");
            }

            // 3. 乱序/丢包模拟：先发块 3、块 0、块 2（故意漏掉块 1），验证 FILE_DATA_ACK_FRAME 索要块 1 后补发
            int chunkSize = 1024;
            // Continuous traffic must get feedback without waiting for an idle gap.
            var firstBlock = DFileFrameCodec.EncodeFileDataFrame(
                DFileDataFlags.ForBlock(0, 4), 0, 1, 1, 0, samplePayload.AsSpan(0, chunkSize));
            var heartbeat = sender.ReceiveAsync(cts.Token).AsTask();
            for (int i = 0; i < 20 && !heartbeat.IsCompleted; i++)
            {
                await sender.SendAsync(firstBlock, serverEp, cts.Token);
                await Task.WhenAny(heartbeat, Task.Delay(40, cts.Token));
            }
            if (!heartbeat.IsCompleted || DFileFrameCodec.DecodeFileDataAckFrame((await heartbeat).Buffer).MissingBlocks.Count != 0)
                throw new InvalidDataException("连续传输期间缺少确认，或要求补发尚未发送的块。");

            foreach (uint blk in new uint[] { 3, 0, 2 })
            {
                byte flags = DFileDataFlags.ForBlock(blk, 4);
                int start = (int)(blk * chunkSize);
                byte[] dataFrame = DFileFrameCodec.EncodeFileDataFrame(
                    flags, 0, 1, 1, blk, samplePayload.AsSpan(start, Math.Min(chunkSize, samplePayload.Length - start)));
                await sender.SendAsync(dataFrame, serverEp, cts.Token);
            }

            var nackPkt = await sender.ReceiveAsync(cts.Token);
            var nack = DFileFrameCodec.DecodeFileDataAckFrame(nackPkt.Buffer);
            if (nack.MissingBlocks.Count != 1 || nack.MissingBlocks[0].MissingBlockIndex != 1)
            {
                throw new InvalidDataException("未收到针对缺失块 #1 的 FILE_DATA_ACK_FRAME。");
            }

            byte[] retryBlk1 = DFileFrameCodec.EncodeFileDataFrame(
                DFileDataFlags.ForBlock(1, 4), 0, 1, 1, 1, samplePayload.AsSpan(chunkSize, chunkSize));
            await sender.SendAsync(retryBlk1, serverEp, cts.Token);

            // 4. 发送 FILE_TRANSFER_DONE_FRAME 或接收服务端的完成通知并确认
            byte[] doneFrame = DFileFrameCodec.EncodeFileIdListFrame(DFileFrameType.FileTransferDone, 0, 1, [1]);
            await sender.SendAsync(doneFrame, serverEp, cts.Token);

            var doneReply = await sender.ReceiveAsync(cts.Token);
            if (doneReply.Buffer[0] is not ((byte)DFileFrameType.FileTransferDone or (byte)DFileFrameType.FileTransferDoneAck))
            {
                throw new InvalidDataException($"预期完成帧，实际收到 0x{doneReply.Buffer[0]:X2}");
            }

            if (doneReply.Buffer[0] == (byte)DFileFrameType.FileTransferDone)
            {
                byte[] doneAck = DFileFrameCodec.EncodeFileIdListFrame(DFileFrameType.FileTransferDoneAck, 0, 1, [1]);
                await sender.SendAsync(doneAck, serverEp, cts.Token);
            }

            var savedFiles = await recvTask;
            if (savedFiles.Count != 1 || savedFiles[0].ByteLength != samplePayload.Length || savedFiles[0].Sha256Hex != expectedHash)
            {
                throw new InvalidDataException("自检落盘文件大小或 SHA-256 不匹配！");
            }

            await ReceiverLinkChecks.RunAsync(cts.Token);
            await ReceiveBatchChecks.RunAsync(tempRoot, cts.Token);
            await ExtendedProtocolChecks.RunAsync(tempRoot, cts.Token);
            Console.WriteLine($"[PASS] 自检通过：接收文件 {savedFiles[0].SavedFileName} ({savedFiles[0].ByteLength} B, SHA256={savedFiles[0].Sha256Hex[..16]}...)");
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }
}

internal static class LiveShareReceiver
{
    // Wait for a different owner to release its group. ShareHotspot rechecks
    // ownership immediately before it starts a publisher.
    public static async Task<LiveProbeSummary> RunAsync(
        int seconds,
        string? eventsPath,
        string outputDirectory,
        string backend,
        string displayName,
        CancellationToken cancellationToken,
        int maxBatches = 1)
    {
        if (seconds is < 15 or > 600)
        {
            throw new ArgumentOutOfRangeException(nameof(seconds), "探测时长需在 15..600 秒之间。");
        }

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        if (backend == "auto")
        {
            var probe = await RadioBackendSelector.ProbeAsync(lifetime.Token);
            backend = RadioBackendSelector.ToWireName(probe.RecommendedBackend);
        }

        if (backend.StartsWith("intel", StringComparison.Ordinal))
        {
            IntelAdvertisement.ValidateEnvironment();
        }

        using var rsa = RSA.Create(2048);
        var adapter = await BluetoothAdapter.GetDefaultAsync() ?? throw new IOException("未检测到本机默认蓝牙适配器。");
        byte[] localMac = Convert.FromHexString(adapter.BluetoothAddress.ToString("X12"));

        using var hotspot = new ShareHotspot();
        await using var gatt = new GattTransport();
        using var advertisement = new ShareBeaconSet(localMac, rsa.ExportSubjectPublicKeyInfo(), backend == "winrt-combined" ? displayName : null);
        using var winRtExtended = backend == "winrt-extended"
            ? new WinRtExtendedAdvertisement(localMac, rsa.ExportSubjectPublicKeyInfo(), displayName)
            : null;
        var intelAdvertisement = backend.StartsWith("intel", StringComparison.Ordinal)
            ? new IntelAdvertisement(backend == "intel-extended")
            : null;

        Directory.CreateDirectory(outputDirectory);
        using var eventWriter = eventsPath == null ? null : new StreamWriter(
            new FileStream(eventsPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read),
            new UTF8Encoding(false))
        {
            AutoFlush = true
        };
        var logLock = new object();
        bool logClosed = false;

        void Log(string kind, object details)
        {
            lock (logLock)
            {
                if (logClosed || eventWriter == null) return;
                eventWriter.WriteLine(JsonSerializer.Serialize(new
                {
                    time = DateTimeOffset.UtcNow,
                    kind,
                    details
                }));
            }
        }

        string pubHash = Convert.ToHexString(ShareCrypto.PublicHash(rsa.ExportSubjectPublicKeyInfo()));
        Log("probe-identity", new { displayName, publicDiscoveryHash = pubHash });

        var sessions = new ConcurrentDictionary<string, KeyResponder>();
        ReceiverLink.Peer? expectedTcpPeer = null;
        int bleReady = 0, tcpReady = 0, previewOffers = 0, completedTransfers = 0, dtcpSessionSeq = 0;
        int batchLimit = Math.Clamp(maxBatches, 1, 100);
        var allReceived = new ConcurrentQueue<ReceivedFileRecord>();
        using var receiving = new SemaphoreSlim(1, 1);
        string? selectedBleConnection = null;

        hotspot.Status += s => Log("hotspot-status", new { status = s });
        gatt.Status += s => Log("gatt-status", new { status = s });
        advertisement.Status += s => Log("manufacturer-status", new { status = s });
        if (intelAdvertisement != null)
        {
            intelAdvertisement.Status += s => Log("intel-status", new { status = s });
        }

        TcpListener? tcp = null;
        Task? acceptTask = null;
        var workers = new List<Task>();

        gatt.Disconnected += connection =>
        {
            Interlocked.CompareExchange(ref selectedBleConnection, null, connection.Id);
            if (sessions.TryRemove(connection.Id, out var session))
            {
                session.Dispose();
            }

            Log("ble-disconnected", new { closed = true });
            intelAdvertisement?.ResumeAfterDisconnect();
        };

        try
        {
            if (ShareHotspot.InUse) Console.WriteLine($"Wi-Fi 直连正在使用，最多等待 {seconds} 秒。不会断开已有连接。");
            await ShareHotspot.WaitForFreeAsync(seconds, Log, lifetime.Token);
            Console.WriteLine("[1/4] 正在启动本机 Wi-Fi Direct 接收热点...");
            await hotspot.StartAsync(lifetime.Token);
            tcp = new TcpListener(hotspot.Address!, 0);
            tcp.Start(8);
            ushort port = checked((ushort)((IPEndPoint)tcp.LocalEndpoint).Port);

            async Task HandleTcpClientAsync(TcpClient client, ReceiverLink.Peer peer)
            {
                using (client)
                using (var responder = new KeyResponder(rsa, localMac, peer.PublicHash))
                {
                    var remote = (IPEndPoint)client.Client.RemoteEndPoint!;
                    await using var applications = new PeerApplicationChannels(
                        hotspot.Address!,
                        remote.Address,
                        TimeSpan.FromSeconds(Math.Min(seconds, 300)),
                        lifetime.Token);
                    CancellationToken appToken = applications.Token;
                    Task? appTask = null;

                    async Task RunDtcpAndCleanShareDFileAsync()
                    {
                        bool ownsReceiver = false;
                        try
                        {
                            Stream cmdRawStream = await applications.WaitForStreamAsync("DTCP:Cmd", appToken);
                            var command = new CleanShare.Dtcp.DtcpCommandStream(cmdRawStream);

                            // 对齐原厂 ServerCmdVersionHandler (Huawei.DTCP.Version:800) 与 ServerCmdSessionHandler (%04d 自 0001 递增)
                            await command.WriteLineAsync("Huawei.DTCP.Version:800", appToken);
                            string peerVerLine = await command.ReadRequiredLineAsync(appToken);
                            int peerVersion = CleanShare.Dtcp.DtcpProtocolConstants.ParseVersion(peerVerLine);

                            int seq = ((Interlocked.Increment(ref dtcpSessionSeq) - 1) % 1024) + 1;
                            string sessionId = seq.ToString("D4", CultureInfo.InvariantCulture);
                            await command.WriteLineAsync(sessionId, appToken);

                            Stream dataRawStream = await applications.WaitForStreamAsync("DTCP:Data", appToken);
                            string returnedSession = await CleanShare.Dtcp.DtcpPreviewCodec.ReadUtfAsync(dataRawStream, appToken);
                            string normReturned = returnedSession.Trim();
                            if (normReturned.StartsWith("Session:", StringComparison.OrdinalIgnoreCase))
                            {
                                normReturned = normReturned["Session:".Length..].Trim();
                            }

                            bool exactMatch = string.Equals(returnedSession, sessionId, StringComparison.Ordinal);
                            bool numericMatch = int.TryParse(normReturned, NumberStyles.None, CultureInfo.InvariantCulture, out int parsedRet)
                                                && parsedRet == seq;
                            Log("dtcp-session-check", new
                            {
                                seq,
                                sentLen = sessionId.Length,
                                recvLen = returnedSession.Length,
                                exactMatch,
                                numericMatch
                            });

                            if (!exactMatch && !numericMatch)
                            {
                                throw new InvalidDataException($"DTCP 数据通道会话不匹配 (sent={sessionId}, recvLen={returnedSession.Length})");
                            }

                            var incomingOffer = await IncomingOfferCodec.ReadOfferAsync(dataRawStream, peerVersion, appToken);
                            Interlocked.Increment(ref previewOffers);
                            Log("dtcp-preview-ready", new
                            {
                                peerVersion,
                                kind = incomingOffer.Kind.ToString(),
                                items = incomingOffer.FilePreview?.Items.Count ?? (incomingOffer.Kind == IncomingOfferKind.Text ? 1 : 0),
                                totalBytes = incomingOffer.FilePreview?.TotalBytes ?? Encoding.UTF8.GetByteCount(incomingOffer.TextContent ?? "")
                            });
                            ownsReceiver = receiving.Wait(0);
                            if (!ownsReceiver || Volatile.Read(ref completedTransfers) >= batchLimit)
                            {
                                await command.WriteLineAsync(CleanShare.Dtcp.DtcpProtocolConstants.Reject, appToken);
                                return;
                            }

                            IReadOnlyList<ReceivedFileRecord> savedList;
                            if (incomingOffer.Kind == IncomingOfferKind.Text)
                            {
                                savedList = await ReceiveBatch.RunTextAsync(
                                    command,
                                    incomingOffer,
                                    outputDirectory,
                                    async (_, ct) =>
                                    {
                                        if (Console.IsInputRedirected || Console.IsOutputRedirected) return false;
                                        Console.WriteLine($"[3/4] 收到文本分享（{incomingOffer.TextContent?.Length ?? 0} 字符）。30 秒内按 Y 接收，其他键拒绝。");
                                        using var dl = CancellationTokenSource.CreateLinkedTokenSource(ct);
                                        dl.CancelAfter(TimeSpan.FromSeconds(30));
                                        try
                                        {
                                            while (!Console.KeyAvailable) await Task.Delay(80, dl.Token);
                                            bool accepted = Console.ReadKey(intercept: true).Key == ConsoleKey.Y;
                                            if (accepted) lifetime.CancelAfter(Timeout.Infinite);
                                            return accepted;
                                        }
                                        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return false; }
                                    },
                                    Log,
                                    lifetime.Token);
                            }
                            else
                            {
                                // The channel-open timeout and advertisement window must
                                // not interrupt a confirmed large transfer or its final hash.
                                savedList = await ReceiveBatch.RunAsync(
                                    command,
                                    incomingOffer.FilePreview!,
                                    hotspot.Address!,
                                    remote.Address,
                                    outputDirectory,
                                    ReceiveBatch.AskAsync,
                                    Log,
                                    lifetime.Token,
                                    onAccepted: () => lifetime.CancelAfter(Timeout.Infinite),
                                    preserveSubdirectories: true);
                            }

                            if (savedList.Count == 0) return;
                            foreach (var rec in savedList)
                            {
                                allReceived.Enqueue(rec);
                                Console.WriteLine($"[4/4] 文件落盘成功：{rec.SavedFileName} | {rec.ByteLength:N0} 字节 | SHA-256: {rec.Sha256Hex}");
                            }

                            int totalCompleted = Interlocked.Increment(ref completedTransfers);
                            if (totalCompleted >= batchLimit)
                            {
                                lifetime.CancelAfter(TimeSpan.FromMilliseconds(400));
                            }
                            else if (!lifetime.IsCancellationRequested)
                            {
                                lifetime.CancelAfter(TimeSpan.FromSeconds(seconds));
                            }
                        }
                        catch (Exception ex)
                        {
                            if (!lifetime.IsCancellationRequested)
                                Console.WriteLine($"[未完成] {ex.GetType().Name}，可在手机上重新选择 {displayName}。");
                            Log("dtcp-dfile-error", new { type = ex.GetType().Name });
                        }
                        finally
                        {
                            if (ownsReceiver)
                            {
                                if (Volatile.Read(ref completedTransfers) == 0 && !lifetime.IsCancellationRequested)
                                    lifetime.CancelAfter(TimeSpan.FromSeconds(seconds));
                                receiving.Release();
                            }
                        }
                    }

                    try
                    {
                        var stream = client.GetStream();
                        var frames = new FrameStream();
                        var buffer = new byte[8192];

                        while (!lifetime.IsCancellationRequested)
                        {
                            int count = await stream.ReadAsync(buffer, lifetime.Token);
                            if (count == 0) break;
                            // A TCP read can start in the middle of a frame.
                            foreach (var frame in frames.Feed(buffer.AsSpan(0, count)))
                            {
                                if (frame.Type == 0)
                                {
                                    foreach (var wire in responder.Handle(frame))
                                    {
                                        await stream.WriteAsync(wire, lifetime.Token);
                                    }

                                    if (responder.Stage == KeyExchangeStage.ReadyForChannelNegotiation)
                                    {
                                        Interlocked.Increment(ref tcpReady);
                                    }
                                }
                                else
                                {
                                    bool confirming = responder.Stage == KeyExchangeStage.KeyExchanged;
                                    var body = responder.DecryptTcpChannel(frame, null);
                                    if (confirming)
                                    {
                                        Interlocked.Increment(ref tcpReady);
                                    }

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
                                                    try
                                                    {
                                                        await stream.WriteAsync(responder.PackChannel(4, reply), lifetime.Token);
                                                    }
                                                    finally
                                                    {
                                                        CryptographicOperations.ZeroMemory(reply);
                                                    }

                                                    Log("tcp-socket-accepted", new
                                                    {
                                                        service = channel.Service is "DTCP:Cmd" or "DTCP:Data" ? channel.Service : "other"
                                                    });
                                                    appTask ??= RunDtcpAndCleanShareDFileAsync();
                                                }
                                            }
                                            finally
                                            {
                                                CryptographicOperations.ZeroMemory(resource.Body);
                                                foreach (var f in resource.Metadata) CryptographicOperations.ZeroMemory(f.Value);
                                            }
                                        }
                                    }
                                    finally
                                    {
                                        CryptographicOperations.ZeroMemory(body);
                                    }
                                }
                            }
                        }
                    }
                    catch (OperationCanceledException)
                    {
                    }
                    catch (Exception ex)
                    {
                        Log("tcp-error", new { error = ex.Message });
                    }
                    finally
                    {
                        await applications.DisposeAsync();
                        if (appTask != null) await appTask;
                    }
                }
            }

            acceptTask = Task.Run(async () =>
            {
                try
                {
                    while (!lifetime.IsCancellationRequested)
                    {
                        var client = await tcp.AcceptTcpClientAsync(lifetime.Token);
                        workers.RemoveAll(task => task.IsCompletedSuccessfully);
                        var peer = Volatile.Read(ref expectedTcpPeer);
                        if (peer == null || workers.Count >= 8)
                        {
                            client.Dispose();
                            continue;
                        }

                        workers.Add(HandleTcpClientAsync(client, peer));
                    }
                }
                catch (OperationCanceledException) { }
                catch (SocketException) { }
                catch (ObjectDisposedException) { }
            });

            gatt.FrameReceived = async (connection, frame) =>
            {
                var selected = Interlocked.CompareExchange(ref selectedBleConnection, connection.Id, null);
                if (selected != null && !string.Equals(selected, connection.Id, StringComparison.Ordinal))
                {
                    return;
                }

                var responder = sessions.GetOrAdd(connection.Id, _ => new KeyResponder(rsa, localMac));
                if (frame.Type == 0)
                {
                    if (responder.Stage == KeyExchangeStage.Initial)
                    {
                        Console.WriteLine("[2/4] 检测到手机蓝牙近场连接，正在执行 BLE 密钥协商与 Wi-Fi Direct 引导...");
                    }

                    foreach (var wire in responder.Handle(frame))
                    {
                        await gatt.SendAsync(connection, wire);
                    }

                    if (responder.Stage == KeyExchangeStage.ReadyForChannelNegotiation)
                    {
                        var peerHash = responder.PeerPublicHash ?? throw new InvalidDataException("缺少接收端握手身份。");
                        Volatile.Write(ref expectedTcpPeer, new ReceiverLink.Peer(connection.Id, peerHash));
                        Interlocked.Increment(ref bleReady);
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
                                    var config = new P2pConfiguration(hotspot.Address!, hotspot.Ssid, hotspot.Mac!, hotspot.Passphrase, 0, port, false);
                                    var first = P2pReceivePlan.Start(request, config);
                                    try
                                    {
                                        await gatt.SendAsync(connection, responder.PackChannel(first.MessageType, first.Payload));
                                        Log("p2p-config-sent", new { proactive = first.ChannelResponseDeferred });
                                    }
                                    finally
                                    {
                                        CryptographicOperations.ZeroMemory(first.Payload);
                                    }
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
                                var config = new P2pConfiguration(hotspot.Address!, hotspot.Ssid, hotspot.Mac!, hotspot.Passphrase, 0, port, false);
                                await gatt.SendAsync(connection, responder.PackChannel(33, P2pCodec.Encode(P2pCommand.SendGcInfo, P2pCodec.Configuration(config))));
                                Log("p2p-config-sent", new { requestJoin = true });
                            }
                        }
                    }
                    finally
                    {
                        CryptographicOperations.ZeroMemory(body);
                    }
                }
            };

            await gatt.CreateAsync();
            gatt.Advertise(ShareAdvertisement.ScanResponsePayload(displayName));
            var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
            while (gatt.AdvertisementStatus != "Started" && DateTimeOffset.UtcNow < deadline)
            {
                await Task.Delay(100, lifetime.Token);
            }

            if (gatt.AdvertisementStatus != "Started")
            {
                throw new IOException($"GATT 广播未能启动：{gatt.AdvertisementStatus}");
            }

            if (intelAdvertisement != null)
            {
                await intelAdvertisement.StartAsync(localMac, rsa.ExportSubjectPublicKeyInfo(), displayName);
            }
            else if (winRtExtended != null)
            {
                winRtExtended.Start();
                deadline = DateTimeOffset.UtcNow.AddSeconds(10);
                while (!winRtExtended.Started && DateTimeOffset.UtcNow < deadline)
                {
                    await Task.Delay(100, lifetime.Token);
                }

                if (!winRtExtended.Started)
                {
                    throw new IOException($"WinRT 扩展广播未启动：{winRtExtended.AdvertisementStatus}");
                }
            }
            else
            {
                advertisement.Start();
                deadline = DateTimeOffset.UtcNow.AddSeconds(10);
                while (!advertisement.Started && DateTimeOffset.UtcNow < deadline)
                {
                    await Task.Delay(100, lifetime.Token);
                }

                if (!advertisement.Started)
                {
                    throw new IOException("厂家 BLE 广播未启动。");
                }
            }

            lifetime.CancelAfter(TimeSpan.FromSeconds(seconds));
            Log("receiver-ready", new { seconds, backend, displayName });
            Console.WriteLine("======================================================================");
            Console.WriteLine($"[就绪] 电脑广播名: \"{displayName}\"（等待窗口 {seconds} 秒，按 Ctrl+C 可随时提前结束）");
            Console.WriteLine("👉 请现在在华为手机上：");
            Console.WriteLine("   1. 打开蓝牙与 WLAN，选中任意一张图片、文档或文本文件；");
            Console.WriteLine($"   2. 点击「分享」-> 在华为分享栏点击「{displayName}」；");
            Console.WriteLine("   3. 如提示确认，请核对文件清单，按 Y 接收，其他键拒绝。");
            Console.WriteLine("======================================================================");

            try
            {
                await Task.Delay(Timeout.Infinite, lifetime.Token);
            }
            catch (OperationCanceledException)
            {
            }

        }
        catch (Exception ex) when (!lifetime.IsCancellationRequested)
        {
            Log("receiver-error", new { type = ex.GetType().Name, ex.Message });
            throw;
        }
        finally
        {
            lifetime.Cancel();
            advertisement.Dispose();
            try
            {
                if (intelAdvertisement != null) await intelAdvertisement.DisposeAsync();
            }
            catch (Exception ex)
            {
                Log("intel-stop-error", new { error = ex.Message });
            }

            await gatt.DisposeAsync();
            tcp?.Stop();
            if (acceptTask != null) await acceptTask;
            await Task.WhenAll(workers);
            foreach (var s in sessions.Values) s.Dispose();
            sessions.Clear();
            Log("receiver-stopped", new { stopped = true });
            lock (logLock) logClosed = true;
        }

        return new LiveProbeSummary(bleReady, tcpReady, previewOffers, completedTransfers, allReceived.ToArray());
    }
}

/// <summary>
/// 基于 <see cref="CleanShare.DFile"/> 帧编解码器的真机多文件、多块（UDP/TCP 双栈 + 丢包选择性重传 + 扩展帧兼容）接收引擎。
/// </summary>
internal sealed class CleanShareLiveDFileReceiver : IAsyncDisposable
{
    private readonly TcpListener _tcpListener;
    private readonly UdpClient _udpClient;
    private readonly IPAddress _expectedPeer;
    private readonly string _outputDir;
    private readonly IReadOnlyList<OfferedFile> _manifest;
    private readonly Action<string, object> _log;
    private readonly CancellationTokenSource _lifetime;
    private readonly bool _preserveSubdirectories;
    private readonly Action<long, long, string>? _onProgress;

    private TcpClient? _acceptedTcp;
    private IPEndPoint? _udpPeer;
    private bool _isUdp;

    public int Port { get; }

    public CleanShareLiveDFileReceiver(
        IPAddress localAddress,
        IPAddress expectedPeer,
        string outputDirectory,
        IReadOnlyList<OfferedFile> manifest,
        Action<string, object> log,
        CancellationToken cancellationToken,
        bool preserveSubdirectories = false,
        Action<long, long, string>? onProgress = null)
    {
        _expectedPeer = expectedPeer;
        _outputDir = outputDirectory;
        _manifest = manifest;
        _log = log;
        _preserveSubdirectories = preserveSubdirectories;
        _onProgress = onProgress;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        _tcpListener = new TcpListener(localAddress, 0);
        _tcpListener.Start(2);
        Port = ((IPEndPoint)_tcpListener.LocalEndpoint).Port;

        try
        {
            _udpClient = new UdpClient(new IPEndPoint(localAddress, Port));
            _udpClient.Client.ReceiveBufferSize = 8 * 1024 * 1024;
            _udpClient.Client.SendBufferSize = 4 * 1024 * 1024;
        }
        catch
        {
            _tcpListener.Stop();
            _lifetime.Dispose();
            throw;
        }
    }

    private sealed class IncomingFileState : IDisposable
    {
        public required ushort FileId { get; init; }
        public required string Name { get; init; }
        public required string TempFilePath { get; init; }
        public required long ExpectedSize { get; init; }
        public required FileStream Stream { get; init; }
        public int ChunkStride { get; set; }
        public System.Collections.BitArray? ReceivedBlocks { get; set; }
        public int FirstMissing { get; set; }
        public uint MaxObservedBlock { get; set; }
        public bool SawLastChunk { get; set; }
        public uint LastChunkIndex { get; set; }
        public long WrittenUniqueBytes { get; set; }
        public bool IsComplete =>
            ExpectedSize == 0
                ? SawLastChunk || WrittenUniqueBytes == 0
                : SawLastChunk && WrittenUniqueBytes == ExpectedSize && FirstMissing == LastChunkIndex + 1;

        public void Dispose() => Stream.Dispose();
    }

    public async Task<IReadOnlyList<ReceivedFileRecord>> AcceptAndReceiveAllAsync(CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        linked.CancelAfter(TimeSpan.FromSeconds(45));
        CancellationToken token = linked.Token;

        byte[] firstFrame = await AcceptFirstFrameAsync(token);
        var files = new Dictionary<ushort, IncomingFileState>();
        var remaining = _manifest.CountBy(x => x).ToDictionary();

        bool BatchComplete() => files.Count == _manifest.Count && files.Values.All(x => x.IsComplete);
        ushort activeSession = 0;
        ushort activeTrans = 0;
        ushort negotiatedMtu = 1472;
        uint retryRound = 0;
        long bitmapBits = 0;
        long batchWritten = 0;
        long batchBytes = _manifest.Sum(x => x.Size);
        long nextProgress = 16L * 1024 * 1024;
        int doneSendCount = 0;
        int droppedNonFrames = 0;
        bool transferDoneSent = false;
        bool peerDoneConfirmed = false;
        long lastFeedback = Environment.TickCount64;
        int periodicAcks = 0;

        async Task FeedbackAsync(bool idle)
        {
            var missing = CollectMissingBlocks(files.Values, maxItems: 64, includeNext: idle);
            uint retry = missing.Count == 0 ? 0 : ++retryRound;
            await SendFrameAsync(DFileFrameCodec.EncodeFileDataAckFrame(
                activeSession, activeTrans, new DFileDataAckPayload(1000, retry, missing)), token);
            lastFeedback = Environment.TickCount64;
            if (missing.Count > 0) _log("dfile-nack-sent", new { retryRound, missingCount = missing.Count });
            if (!idle && ++periodicAcks == 1) _log("dfile-periodic-ack", new { batchWritten });
        }

        try
        {
            byte[]? current = firstFrame;
            MemoryStream? partialSuperFrame = null;
            int expectedSuperFrameBytes = 0;

            while (!peerDoneConfirmed)
            {
                if (current == null)
                {
                    current = await ReadNextFrameOrTimeoutAsync(TimeSpan.FromMilliseconds(220), token);
                    if (current == null)
                    {
                        partialSuperFrame?.Dispose();
                        partialSuperFrame = null;
                        expectedSuperFrameBytes = 0;

                        // 超时周期检查缺块、发送心跳 ACK 或重发完成帧
                        if (files.Count > 0)
                        {
                            if (!BatchComplete())
                            {
                                await FeedbackAsync(idle: true);
                            }
                            else
                            {
                                if (doneSendCount < 5)
                                {
                                    doneSendCount++;
                                    byte[] done = EncodeFlexibleTransferDone(
                                        DFileFrameType.FileTransferDone,
                                        activeSession,
                                        activeTrans,
                                        files.Keys.OrderBy(k => k).ToArray());
                                    await SendFrameAsync(done, token);
                                    transferDoneSent = true;
                                    _log("dfile-transfer-done-sent", new { files = files.Count, attempt = doneSendCount });
                                }
                                else
                                {
                                    throw new IOException("未收到 DFile 完成应答。");
                                }
                            }
                        }

                        continue;
                    }
                }

                byte[] frame;
                if (partialSuperFrame != null)
                {
                    partialSuperFrame.Write(current, 0, current.Length);
                    current = null;
                    if (partialSuperFrame.Length < expectedSuperFrameBytes)
                    {
                        continue;
                    }

                    if (partialSuperFrame.Length == expectedSuperFrameBytes)
                    {
                        frame = partialSuperFrame.ToArray();
                        partialSuperFrame.Dispose();
                        partialSuperFrame = null;
                        expectedSuperFrameBytes = 0;
                    }
                    else
                    {
                        // 分片丢包导致拼接越界，丢弃当前超帧等待 NACK 重传
                        partialSuperFrame.Dispose();
                        partialSuperFrame = null;
                        expectedSuperFrameBytes = 0;
                        continue;
                    }
                }
                else if (!TryUnwrapDFileDatagram(current, out frame))
                {
                    // 兼容对端将大块 FILE_DATA_FRAME 按 UDP MTU 拆分为多个连续数据报（UDP GSO 拆分）
                    if (_isUdp &&
                        current.Length >= 8 &&
                        current[0] == (byte)DFileFrameType.FileData &&
                        current[1] is 0x00 or 0x01 or 0x03)
                    {
                        ushort declPayload = BinaryPrimitives.ReadUInt16BigEndian(current.AsSpan(6, 2));
                        int totalSuper = DFileFrameHeader.Size + declPayload;
                        if (totalSuper > current.Length && totalSuper <= 65543)
                        {
                            partialSuperFrame = new MemoryStream(totalSuper);
                            partialSuperFrame.Write(current, 0, current.Length);
                            expectedSuperFrameBytes = totalSuper;
                            current = null;
                            continue;
                        }
                    }

                    if (droppedNonFrames < 16)
                    {
                        droppedNonFrames++;
                        _log("dfile-udp-nonframe-dropped", new
                        {
                            droppedNonFrames,
                            rawBytes = current.Length,
                            b0 = current.Length > 0 ? current[0] : -1,
                            b1 = current.Length > 1 ? current[1] : -1
                        });
                    }

                    current = null;
                    continue;
                }
                else
                {
                    current = null;
                }

                byte rawType = frame[0];
                byte flags = frame[1];
                ushort sessionId = BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(2, 2));
                ushort transId = BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(4, 2));
                ushort payloadLen = BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(6, 2));
                ReadOnlySpan<byte> payload = frame.AsSpan(DFileFrameHeader.Size, payloadLen);

                var type = (DFileFrameType)rawType;
                if (files.Count != 0 && type is (DFileFrameType.FileHeader or DFileFrameType.FileData or
                        DFileFrameType.FileTransferDone or DFileFrameType.FileTransferDoneAck) &&
                    (activeSession != sessionId || activeTrans != transId))
                    throw new InvalidDataException("DFile 事务与文件头不一致。");

                switch (type)
                {
                    case DFileFrameType.Setting:
                    {
                        ushort peerFirstWord = payload.Length >= 2 ? BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(0, 2)) : (ushort)1472;
                        ushort peerSecondWord = payload.Length >= 4 ? BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(2, 2)) : (ushort)1;
                        // 兼容 [mtu, connType]（原厂实测顺序）与 [connType, mtu]（标准双顺序自动识别）
                        ushort connType;
                        if (peerFirstWord is 1 or 2 && peerSecondWord >= 64)
                        {
                            connType = peerFirstWord;
                            negotiatedMtu = Math.Clamp(peerSecondWord, (ushort)512, (ushort)1472);
                        }
                        else
                        {
                            negotiatedMtu = Math.Clamp(peerFirstWord >= 64 ? peerFirstWord : (ushort)1472, (ushort)512, (ushort)1472);
                            connType = peerSecondWord is 1 or 2 ? peerSecondWord : (_isUdp ? (ushort)1 : (ushort)2);
                        }

                        uint peerVer = payload.Length >= 8 ? BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(4, 4)) : 1u;
                        uint peerCap = payload.Length >= 16 ? BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(12, 4)) : 0u;
                        uint peerDataFrameSize = payload.Length >= 20 ? BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(16, 4)) : 0u;
                        uint peerCapsCheck = payload.Length >= 24 ? BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(20, 4)) : 0u;
                        _log("dfile-setting-received", new { payloadLen, negotiatedMtu, connType, peerVer, peerCap, peerDataFrameSize, peerCapsCheck });

                        // 回复严格对齐的 32 字节（24 字节载荷）基线 SETTING_FRAME：
                        // dataFrameSize 设为单包 negotiatedMtu (1472)，避免对端按 4416B 超帧做跨包拆分
                        byte[] reply = new byte[DFileFrameHeader.Size + 24];
                        new DFileFrameHeader(DFileFrameType.Setting, 0, 0, 0, 24).WriteTo(reply);
                        BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(8, 2), negotiatedMtu);
                        BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(10, 2), connType);
                        BinaryPrimitives.WriteUInt32BigEndian(reply.AsSpan(12, 4), 1u);
                        BinaryPrimitives.WriteUInt32BigEndian(reply.AsSpan(16, 4), 0u);
                        BinaryPrimitives.WriteUInt32BigEndian(reply.AsSpan(20, 4), 0u);
                        BinaryPrimitives.WriteUInt32BigEndian(reply.AsSpan(24, 4), negotiatedMtu);
                        BinaryPrimitives.WriteUInt32BigEndian(reply.AsSpan(28, 4), 0x0Cu);
                        await SendFrameAsync(reply, token);
                        break;
                    }

                    case DFileFrameType.FileHeader:
                    {
                        activeSession = sessionId;
                        activeTrans = transId;
                        var parsedItems = ParseFlexibleFileHeader(flags, payload);
                        var confirmIds = new List<ushort>(parsedItems.Count);
                        foreach (var item in parsedItems)
                        {
                            confirmIds.Add(item.FileId);
                            if (item.FileId == 0) continue; // Metadata, never a file.
                            string safeName = _preserveSubdirectories
                                ? IncomingOfferCodec.SafeOfferPath(item.RawName)
                                : ReceiveBatch.Leaf(item.RawName);
                            var offered = new OfferedFile(safeName, item.FileSize);
                            if (files.TryGetValue(item.FileId, out var previous))
                            {
                                if (previous.Name != offered.Name || previous.ExpectedSize != offered.Size)
                                    throw new InvalidDataException("DFile 重发的文件头不一致。");
                                continue;
                            }

                            if (!remaining.TryGetValue(offered, out int left) || left == 0)
                                throw new InvalidDataException("DFile 文件名、大小或数量与确认清单不一致。");
                            remaining[offered] = left - 1;
                            string tempPath = Path.Combine(_outputDir, $"{item.FileId:D3}.partial");
                            files.Add(item.FileId, new IncomingFileState
                            {
                                FileId = item.FileId,
                                Name = offered.Name,
                                TempFilePath = tempPath,
                                ExpectedSize = offered.Size,
                                Stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.ReadWrite,
                                    FileShare.None, 65536, useAsync: true)
                            });
                        }

                        _log("dfile-file-header", new { transId, flags, count = parsedItems.Count, realFiles = files.Count });

                        byte[] confirmFrame = EncodeFlexibleTransferDone(DFileFrameType.FileHeaderConfirm, sessionId, transId, confirmIds);
                        await SendFrameAsync(confirmFrame, token);

                        // 若全为空文件（0 字节），直接发完成帧
                        if (files.Count > 0 && BatchComplete() && !transferDoneSent)
                        {
                            doneSendCount = 1;
                            byte[] done = EncodeFlexibleTransferDone(
                                DFileFrameType.FileTransferDone,
                                activeSession,
                                activeTrans,
                                files.Keys.OrderBy(k => k).ToArray());
                            await SendFrameAsync(done, token);
                            transferDoneSent = true;
                        }

                        break;
                    }

                    case DFileFrameType.FileData:
                    {
                        if (payload.Length < 6)
                        {
                            throw new InvalidDataException("FILE_DATA_FRAME 载荷不足 6 字节。");
                        }

                        ushort fileId = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(0, 2));
                        uint blockIdx = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(2, 4));
                        ReadOnlyMemory<byte> dataSlice = frame.AsMemory(DFileFrameHeader.Size + 6, payload.Length - 6);

                        if (fileId == 0 && !files.ContainsKey(0))
                        {
                            break;
                        }

                        if (!files.TryGetValue(fileId, out var state))
                        {
                            throw new InvalidDataException($"收到未宣告 fileId={fileId} 的数据块。");
                        }

                        bool isLast = (flags & DFileDataFlags.LastOrSingleChunk) == DFileDataFlags.LastOrSingleChunk;
                        if (state.ExpectedSize == 0)
                        {
                            if (!isLast || blockIdx != 0 || dataSlice.Length != 0)
                                throw new InvalidDataException("空文件含非空数据块。");
                            break;
                        }

                        // A short last block can arrive first. Its end, not the negotiated MTU,
                        // determines the stride of the full blocks preceding it.
                        int length = dataSlice.Length;
                        if (length == 0 || length > state.ExpectedSize)
                            throw new InvalidDataException("DFile 数据块超出限制。");
                        long stride = isLast && blockIdx > 0 ? (state.ExpectedSize - length) / blockIdx : length;
                        if (stride < length || stride > ushort.MaxValue ||
                            (state.ChunkStride != 0 && stride != state.ChunkStride))
                            throw new InvalidDataException("DFile 数据块间距不一致。");

                        long offset = blockIdx * stride;
                        if (isLast ? offset + length != state.ExpectedSize : offset + length >= state.ExpectedSize)
                            throw new InvalidDataException("DFile 数据块超出清单声明的长度。");
                        state.ChunkStride = (int)stride;
                        if (state.ReceivedBlocks == null)
                        {
                            long bits = (state.ExpectedSize + stride - 1) / stride;
                            bitmapBits += bits;
                            if (bitmapBits > 32L * 1024 * 1024) throw new InvalidDataException("批次分块过多。");
                            state.ReceivedBlocks = new System.Collections.BitArray((int)bits);
                        }
                        var blocks = state.ReceivedBlocks;
                        if (!blocks[(int)blockIdx])
                        {
                            blocks[(int)blockIdx] = true;
                            while (state.FirstMissing < blocks.Length && blocks[state.FirstMissing]) state.FirstMissing++;
                            // Seeking even to the current offset flushes the file buffer.
                            if (state.Stream.Position != offset) state.Stream.Position = offset;
                            await state.Stream.WriteAsync(dataSlice, token);
                            state.WrittenUniqueBytes += length;
                            batchWritten += length;
                            _onProgress?.Invoke(batchWritten, batchBytes, state.Name);
                            linked.CancelAfter(TimeSpan.FromSeconds(45));
                            if (batchWritten >= nextProgress)
                            {
                                _log("dfile-progress", new { batchWritten, batchBytes });
                                Console.WriteLine($"已接收 {batchWritten:N0} / {batchBytes:N0} 字节");
                                nextProgress += 16L * 1024 * 1024;
                            }
                        }

                        if (blockIdx > state.MaxObservedBlock)
                        {
                            state.MaxObservedBlock = blockIdx;
                        }

                        if (isLast)
                        {
                            state.SawLastChunk = true;
                            state.LastChunkIndex = blockIdx;
                        }

                        // A busy UDP stream may never enter the idle timeout path.
                        if (_isUdp && !transferDoneSent && Environment.TickCount64 - lastFeedback >= 200 && !BatchComplete())
                            await FeedbackAsync(idle: false);

                        if (state.IsComplete && BatchComplete() && !transferDoneSent)
                        {
                            doneSendCount = 1;
                            byte[] done = EncodeFlexibleTransferDone(
                                DFileFrameType.FileTransferDone,
                                activeSession,
                                activeTrans,
                                files.Keys.OrderBy(k => k).ToArray());
                            await SendFrameAsync(done, token);
                            transferDoneSent = true;
                            _log("dfile-transfer-done-sent", new { files = files.Count, attempt = doneSendCount });
                        }

                        break;
                    }

                    case DFileFrameType.FileTransferDone:
                    {
                        // 对端主动发来 FILE_TRANSFER_DONE_FRAME：核对字节已收齐后回 FILE_TRANSFER_DONE_ACK_FRAME
                        if (BatchComplete())
                        {
                            var ids = files.Keys.OrderBy(k => k).ToArray();
                            byte[] doneAck = EncodeFlexibleTransferDone(DFileFrameType.FileTransferDoneAck, sessionId, transId, ids);
                            await SendFrameAsync(doneAck, token);
                            peerDoneConfirmed = true;
                            _log("dfile-peer-transfer-done-acked", new { count = ids.Length });
                        }
                        else
                        {
                            var missing = CollectMissingBlocks(files.Values, maxItems: 64);
                            if (missing.Count > 0)
                            {
                                retryRound++;
                                byte[] ack = DFileFrameCodec.EncodeFileDataAckFrame(
                                    sessionId,
                                    transId,
                                    new DFileDataAckPayload(1000, retryRound, missing));
                                await SendFrameAsync(ack, token);
                            }
                        }

                        break;
                    }

                    case DFileFrameType.PeerDown:
                        throw new IOException("对端在完成确认前离线。");

                    case DFileFrameType.FileTransferDoneAck:
                    {
                        if (transferDoneSent && BatchComplete())
                        {
                            peerDoneConfirmed = true;
                            _log("dfile-transfer-done-ack-received", new { frameType = rawType, completed = true });
                        }

                        break;
                    }

                    default:
                    {
                        _log("dfile-aux-frame", new { type = rawType, flags, payloadLen });
                        break;
                    }
                }
            }

            linked.CancelAfter(Timeout.Infinite);
            var results = new List<ReceivedFileRecord>(files.Count);
            foreach (var st in files.Values.OrderBy(f => f.FileId))
            {
                await st.Stream.FlushAsync(token);
                st.Stream.Flush(flushToDisk: true);
                if (st.Stream.Length != st.ExpectedSize)
                    throw new InvalidDataException("暂存文件长度与清单不一致。");
                st.Stream.Position = 0;
                byte[] hash = await SHA256.HashDataAsync(st.Stream, token);
                st.Stream.Dispose();
                string normalizedName = st.Name.Replace('\\', '/');
                string relSaved;
                if (_preserveSubdirectories && normalizedName.Contains('/'))
                {
                    string[] segs = normalizedName.Split('/');
                    string subDir = Path.Combine(segs[..^1]);
                    string leaf = $"file_{st.FileId:D3}_{segs[^1]}";
                    relSaved = Path.Combine(subDir, leaf);
                    Directory.CreateDirectory(Path.Combine(_outputDir, subDir));
                }
                else
                {
                    relSaved = $"file_{st.FileId:D3}_{normalizedName}";
                }
                File.Move(st.TempFilePath, Path.Combine(_outputDir, relSaved + ".partial"));
                results.Add(new ReceivedFileRecord(st.FileId, relSaved, st.ExpectedSize, Convert.ToHexString(hash)));
            }

            return results;
        }
        finally
        {
            foreach (var st in files.Values)
            {
                try { st.Dispose(); } catch { }
                try { if (File.Exists(st.TempFilePath)) File.Delete(st.TempFilePath); } catch { }
            }
        }
    }

    private static List<DFileMissingBlock> CollectMissingBlocks(IEnumerable<IncomingFileState> states, int maxItems, bool includeNext = true)
    {
        var list = new List<DFileMissingBlock>();
        foreach (var s in states)
        {
            if (s.ExpectedSize == 0 || s.IsComplete || (!includeNext && s.ReceivedBlocks == null)) continue;
            uint upper = s.SawLastChunk ? s.LastChunkIndex : s.MaxObservedBlock + (includeNext && s.ChunkStride != 0 ? 1u : 0u);
            for (uint b = (uint)s.FirstMissing; b <= upper; b++)
            {
                if (s.ReceivedBlocks == null || !s.ReceivedBlocks[(int)b])
                {
                    list.Add(new DFileMissingBlock(s.FileId, b));
                    if (list.Count >= maxItems) return list;
                }
            }
        }

        return list;
    }

    private static List<(ushort FileId, long FileSize, string RawName)> ParseFlexibleFileHeader(byte flags, ReadOnlySpan<byte> payload)
    {
        int offset = 0;
        if ((flags & 0x08) != 0 && payload.Length >= 18)
        {
            // VTrans 16 字节扩展前缀
            offset = 16;
        }

        if (payload.Length - offset < 2)
        {
            throw new InvalidDataException("FILE_HEADER_FRAME 缺少 nodeNumber。");
        }

        ushort totalNodes = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(offset, 2));
        offset += 2;

        var items = new List<(ushort, long, string)>(Math.Min((int)totalNodes, 64));
        while (offset < payload.Length)
        {
            if (payload.Length - offset < 12)
            {
                throw new InvalidDataException("FILE_HEADER_FRAME 条目截断。");
            }

            ushort fileId = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(offset, 2));
            long fileSize = checked((long)BinaryPrimitives.ReadUInt64BigEndian(payload.Slice(offset + 2, 8)));
            ushort nameLen = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(offset + 10, 2));
            offset += 12;

            if (nameLen > payload.Length - offset)
            {
                throw new InvalidDataException("FILE_HEADER_FRAME 文件名长度越界。");
            }

            string rawName = Encoding.UTF8.GetString(payload.Slice(offset, nameLen));
            offset += nameLen;
            items.Add((fileId, fileSize, rawName));
        }

        return items;
    }

    private static byte[] EncodeFlexibleTransferDone(
        DFileFrameType frameType,
        ushort sessionId,
        ushort transId,
        IReadOnlyList<ushort> fileIds)
    {
        if (fileIds.Count > 0 && fileIds.All(id => id >= 1))
        {
            return DFileFrameCodec.EncodeFileIdListFrame(frameType, sessionId, transId, fileIds);
        }

        ushort payloadLen = (ushort)(fileIds.Count * 2);
        byte[] frame = new byte[DFileFrameHeader.Size + payloadLen];
        new DFileFrameHeader(frameType, DFileDataFlags.LastOrSingleChunk, sessionId, transId, payloadLen).WriteTo(frame);
        for (int i = 0; i < fileIds.Count; i++)
        {
            BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(DFileFrameHeader.Size + i * 2, 2), fileIds[i]);
        }

        return frame;
    }

    private static bool TryUnwrapDFileDatagram(byte[] raw, out byte[] frame)
    {
        if (raw.Length >= 8)
        {
            ushort declared = BinaryPrimitives.ReadUInt16BigEndian(raw.AsSpan(6, 2));
            if (raw[0] is >= 1 and <= 14)
            {
                if (raw.Length == 8 + declared)
                {
                    frame = raw;
                    return true;
                }

                // 兼容尾部附加 4 字节 LinkSeq 的 UDP 数据报
                if (raw.Length == 8 + declared + 4)
                {
                    frame = raw.AsSpan(0, 8 + declared).ToArray();
                    return true;
                }
            }

            // 兼容头部前置 4 字节 LinkSeq 的 UDP 数据报
            if (raw.Length >= 12 && raw[4] is >= 1 and <= 14)
            {
                ushort shiftedDeclared = BinaryPrimitives.ReadUInt16BigEndian(raw.AsSpan(10, 2));
                if (raw.Length == 4 + 8 + shiftedDeclared)
                {
                    frame = raw.AsSpan(4, 8 + shiftedDeclared).ToArray();
                    return true;
                }
            }
        }

        frame = [];
        return false;
    }

    private async Task<byte[]> AcceptFirstFrameAsync(CancellationToken token)
    {
        using var raceCts = CancellationTokenSource.CreateLinkedTokenSource(token);

        async Task<(bool IsUdp, TcpClient? Client, IPEndPoint? Peer, byte[] Frame)> WaitTcpAsync()
        {
            while (true)
            {
                var candidate = await _tcpListener.AcceptTcpClientAsync(raceCts.Token);
                try
                {
                    if (!((IPEndPoint)candidate.Client.RemoteEndPoint!).Address.Equals(_expectedPeer))
                    {
                        candidate.Dispose();
                        continue;
                    }

                    byte[] frame = await ReadTcpFrameAsync(candidate.GetStream(), raceCts.Token);
                    _log("dfile-first-packet", new
                    {
                        transport = "tcp",
                        rawBytes = frame.Length,
                        b0 = frame[0],
                        b1 = frame[1],
                        declaredLen = BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(6, 2))
                    });
                    return (false, candidate, null, frame);
                }
                catch
                {
                    candidate.Dispose();
                    throw;
                }
            }
        }

        async Task<(bool IsUdp, TcpClient? Client, IPEndPoint? Peer, byte[] Frame)> WaitUdpAsync()
        {
            int preHandshakeDrops = 0;
            while (true)
            {
                var dgram = await _udpClient.ReceiveAsync(raceCts.Token);
                if (!dgram.RemoteEndPoint.Address.Equals(_expectedPeer))
                {
                    continue;
                }

                byte[] buf = dgram.Buffer;
                if (!TryUnwrapDFileDatagram(buf, out byte[] validFrame))
                {
                    // 真机在发送 SETTING_FRAME 前会先发 1472 字节全零 PMTU 探测包；对应 DFileSessionHandleReadBuffer 丢弃并继续等待有效帧
                    if (preHandshakeDrops < 16)
                    {
                        preHandshakeDrops++;
                        bool allZero = buf.All(b => b == 0);
                        _log("dfile-pmtu-probe-dropped", new
                        {
                            attempt = preHandshakeDrops,
                            rawBytes = buf.Length,
                            allZero,
                            b0 = buf.Length > 0 ? buf[0] : -1,
                            b1 = buf.Length > 1 ? buf[1] : -1
                        });
                    }

                    continue;
                }

                _log("dfile-first-packet", new
                {
                    transport = "udp",
                    rawBytes = validFrame.Length,
                    b0 = validFrame[0],
                    b1 = validFrame[1],
                    u16_2 = BinaryPrimitives.ReadUInt16BigEndian(validFrame.AsSpan(2, 2)),
                    u16_4 = BinaryPrimitives.ReadUInt16BigEndian(validFrame.AsSpan(4, 2)),
                    declaredLen = BinaryPrimitives.ReadUInt16BigEndian(validFrame.AsSpan(6, 2))
                });
                return (true, null, dgram.RemoteEndPoint, validFrame);
            }
        }

        var tTask = WaitTcpAsync();
        var uTask = WaitUdpAsync();
        var winner = await Task.WhenAny(tTask, uTask);
        try
        {
            var res = await winner;
            _isUdp = res.IsUdp;
            _acceptedTcp = res.Client;
            _udpPeer = res.Peer;
            return res.Frame;
        }
        finally
        {
            raceCts.Cancel();
            var other = winner == tTask ? uTask : tTask;
            try { (await other).Client?.Dispose(); }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException) { }
        }
    }

    private async Task<byte[]?> ReadNextFrameOrTimeoutAsync(TimeSpan timeout, CancellationToken outerToken)
    {
        using var stepCts = CancellationTokenSource.CreateLinkedTokenSource(outerToken);
        if (_isUdp) stepCts.CancelAfter(timeout); // A TCP timeout mid-frame loses framing.
        try
        {
            if (_isUdp)
            {
                while (true)
                {
                    var dgram = await _udpClient.ReceiveAsync(stepCts.Token);
                    if (dgram.RemoteEndPoint.Equals(_udpPeer))
                    {
                        return dgram.Buffer;
                    }
                }
            }
            else
            {
                return await ReadTcpFrameAsync(_acceptedTcp!.GetStream(), stepCts.Token);
            }
        }
        catch (OperationCanceledException) when (!outerToken.IsCancellationRequested)
        {
            return null;
        }
    }

    internal static async Task<byte[]> ReadTcpFrameAsync(NetworkStream stream, CancellationToken token)
    {
        byte[] hdr = new byte[DFileFrameHeader.Size];
        await stream.ReadExactlyAsync(hdr, token);
        ushort payloadLen = BinaryPrimitives.ReadUInt16BigEndian(hdr.AsSpan(6, 2));
        byte[] full = new byte[DFileFrameHeader.Size + payloadLen];
        hdr.CopyTo(full, 0);
        if (payloadLen > 0)
        {
            await stream.ReadExactlyAsync(full.AsMemory(DFileFrameHeader.Size, payloadLen), token);
        }

        return full;
    }

    private async Task SendFrameAsync(byte[] frame, CancellationToken token)
    {
        if (_isUdp)
        {
            await _udpClient.SendAsync(frame, _udpPeer!, token);
        }
        else
        {
            var s = _acceptedTcp!.GetStream();
            await s.WriteAsync(frame, token);
            await s.FlushAsync(token);
        }
    }

    public ValueTask DisposeAsync()
    {
        _lifetime.Cancel();
        _acceptedTcp?.Dispose();
        _tcpListener.Stop();
        _udpClient.Dispose();
        _lifetime.Dispose();
        return ValueTask.CompletedTask;
    }
}
