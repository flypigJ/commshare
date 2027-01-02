using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading.Channels;
using NearbyShare;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Bluetooth.Rfcomm;
using Windows.Devices.Enumeration;
using Windows.Networking.Sockets;
using Windows.Storage.Streams;

namespace CleanShare.LiveProbe;

internal static class PhoneGatt
{
    private const string ContainerProperty = "System.Devices.Aep.ContainerId";
    private const string AddressProperty = "System.Devices.Aep.DeviceAddress";
    private const string MajorProperty = "System.Devices.Aep.Bluetooth.Cod.Major";

    private sealed record PairedClassicDevice(ulong Address, Guid Container, string Name, bool IsPhone);

    private interface IShareControlTransport : IAsyncDisposable
    {
        PhoneCandidate Phone { get; }
        string TransportName { get; }
        Task PrepareAsync(bool printCharacteristics, CancellationToken token);
        Task WriteAsync(byte[] wire, CancellationToken token);
        Task<Frame> ReadFrameAsync(CancellationToken token);
    }

    private sealed class RfcommShareControlTransport : IShareControlTransport
    {
        private readonly BluetoothDevice classicDevice;
        private readonly RfcommDeviceService service;
        private readonly StreamSocket socket;
        private readonly bool verbose;
        private readonly Channel<Frame> frames = Channel.CreateBounded<Frame>(32);
        private readonly FrameStream parser = new();
        private readonly CancellationTokenSource readerCts = new();
        private Task? readerTask;

        public PhoneCandidate Phone { get; }
        public string TransportName => "RFCOMM/FE35";

        public RfcommShareControlTransport(
            BluetoothDevice classicDevice,
            RfcommDeviceService service,
            StreamSocket socket,
            PhoneCandidate phone,
            bool verbose)
        {
            this.classicDevice = classicDevice;
            this.service = service;
            this.socket = socket;
            Phone = phone;
            this.verbose = verbose;
        }

        public Task PrepareAsync(bool printCharacteristics, CancellationToken token)
        {
            if (verbose) Console.WriteLine("已就绪经典蓝牙 RFCOMM/FE35 帧流通道。");
            readerTask = Task.Run(ReadLoopAsync);
            return Task.CompletedTask;
        }

        private async Task ReadLoopAsync()
        {
            try
            {
                while (!readerCts.IsCancellationRequested)
                {
                    var scratch = new Windows.Storage.Streams.Buffer(4096);
                    var rxBuf = await socket.InputStream
                        .ReadAsync(scratch, 4096, InputStreamOptions.Partial)
                        .AsTask(readerCts.Token);
                    if (rxBuf.Length == 0)
                    {
                        frames.Writer.TryComplete();
                        return;
                    }

                    byte[] chunk = BluetoothDiscovery.Bytes(rxBuf);
                    IReadOnlyList<Frame> parsed;
                    lock (parser) parsed = parser.Feed(chunk);
                    foreach (var frame in parsed)
                    {
                        await frames.Writer.WriteAsync(frame, readerCts.Token);
                    }
                }
                frames.Writer.TryComplete();
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or COMException)
            {
                frames.Writer.TryComplete();
            }
            catch (Exception ex)
            {
                frames.Writer.TryComplete(ex);
            }
        }

        public async Task WriteAsync(byte[] wire, CancellationToken ct)
        {
            await socket.OutputStream.WriteAsync(GattTransport.Buffer(wire)).AsTask(ct);
            await socket.OutputStream.FlushAsync().AsTask(ct);
            if (verbose) Console.WriteLine($"TX RFCOMM bytes={wire.Length}");
        }

        public async Task<Frame> ReadFrameAsync(CancellationToken ct)
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
            wait.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                var frame = await frames.Reader.ReadAsync(wait.Token);
                if (verbose) Console.WriteLine($"RX RFCOMM type={frame.Type} flag={frame.Flag} bytes={frame.Payload.Length}");
                return frame;
            }
            catch (ChannelClosedException ex)
            {
                if (ex.InnerException != null) throw ex.InnerException;
                throw new IOException("对端已关闭经典蓝牙 FE35 通道。");
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException("等待经典蓝牙 FE35 应答超时。");
            }
        }

        public async ValueTask DisposeAsync()
        {
            try { readerCts.Cancel(); } catch { }
            try { socket.Dispose(); } catch { }
            try { service.Dispose(); } catch { }
            try { classicDevice.Dispose(); } catch { }
            if (readerTask != null)
            {
                try { await readerTask.WaitAsync(TimeSpan.FromSeconds(1)); } catch { }
            }
            try { readerCts.Dispose(); } catch { }
        }
    }

    private sealed class BleGattShareControlTransport : IShareControlTransport
    {
        private readonly BluetoothLEDevice device;
        private readonly GattSession session;
        private readonly GattDeviceService shareService;
        private readonly IReadOnlyList<GattDeviceService> allServices;
        private readonly bool verbose;
        private readonly Channel<Frame> frames = Channel.CreateBounded<Frame>(16);
        private readonly FrameStream parser = new();
        private GattCharacteristic? tx;
        private GattCharacteristic? rx;
        private GattWriteOption writeOption;
        private ushort firstCharacteristic;
        private bool subscribed;

        public PhoneCandidate Phone { get; }
        public string TransportName => "BLE-GATT/FE35";

        public BleGattShareControlTransport(
            BluetoothLEDevice device,
            GattSession session,
            GattDeviceService shareService,
            IReadOnlyList<GattDeviceService> allServices,
            PhoneCandidate phone,
            bool verbose)
        {
            this.device = device;
            this.session = session;
            this.shareService = shareService;
            this.allServices = allServices;
            Phone = phone;
            this.verbose = verbose;
        }

        private void OnValue(GattCharacteristic _, GattValueChangedEventArgs args)
        {
            try
            {
                lock (parser)
                    foreach (var frame in parser.Feed(BluetoothDiscovery.Bytes(args.CharacteristicValue)))
                        if (!frames.Writer.TryWrite(frame)) throw new InvalidDataException("握手通知过多。");
            }
            catch (Exception ex) { frames.Writer.TryComplete(ex); }
        }

        public async Task PrepareAsync(bool printCharacteristics, CancellationToken token)
        {
            var result = await shareService.GetCharacteristicsAsync(BluetoothCacheMode.Cached).AsTask(token);
            if (result.Status != GattCommunicationStatus.Success)
                throw new IOException($"读取 FE35 特征失败：{result.Status}。");
            if (printCharacteristics)
                foreach (var c in result.Characteristics)
                    Console.WriteLine($"FE35/{c.Uuid.ToString()[4..8]} {c.CharacteristicProperties}");
            GattCharacteristic? Find(ushort n) => result.Characteristics.SingleOrDefault(c => c.Uuid == GattTransport.Characteristic(n));
            firstCharacteristic = Find(0x2a00) != null && Find(0x2a01) != null ? (ushort)0x2a00 : (ushort)0x2a02;
            tx = Find(firstCharacteristic) ?? throw new IOException("缺少分享写入特征。");
            rx = Find((ushort)(firstCharacteristic + 1)) ?? throw new IOException("缺少分享通知特征。");
            writeOption = tx.CharacteristicProperties.HasFlag(GattCharacteristicProperties.Write)
                ? GattWriteOption.WriteWithResponse : GattWriteOption.WriteWithoutResponse;

            rx.ValueChanged += OnValue;
            if (verbose) Console.WriteLine($"订阅 {(firstCharacteristic + 1):X4}");
            var status = await rx.WriteClientCharacteristicConfigurationDescriptorWithResultAsync(
                GattClientCharacteristicConfigurationDescriptorValue.Notify).AsTask(token);
            if (status.Status != GattCommunicationStatus.Success)
                throw new IOException($"订阅分享通知失败：{status.Status}，协议错误 {status.ProtocolError?.ToString() ?? "无"}。");
            subscribed = true;
            if (verbose) Console.WriteLine("已订阅手机的分享通知。");
        }

        public async Task WriteAsync(byte[] wire, CancellationToken ct)
        {
            if (tx == null) throw new InvalidOperationException("BLE GATT 通道未就绪。");
            int chunk = Math.Clamp(shareService.Session.MaxPduSize - 3, 1, 512);
            for (int start = 0; start < wire.Length; start += chunk)
            {
                var buffer = GattTransport.Buffer(wire.AsSpan(start, Math.Min(chunk, wire.Length - start)).ToArray());
                var status = await tx.WriteValueAsync(buffer, writeOption).AsTask(ct);
                if (verbose) Console.WriteLine($"TX {firstCharacteristic:X4} bytes={buffer.Length} status={status}");
                if (status != GattCommunicationStatus.Success) throw new IOException($"分享写入失败：{status}。");
            }
        }

        public async Task<Frame> ReadFrameAsync(CancellationToken ct)
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
            wait.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                var frame = await frames.Reader.ReadAsync(wait.Token);
                if (verbose) Console.WriteLine($"RX {(firstCharacteristic + 1):X4} type={frame.Type} flag={frame.Flag} bytes={frame.Payload.Length}");
                return frame;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException($"等待 FE35/{(firstCharacteristic + 1):X4} 通知超时。");
            }
        }

        public async ValueTask DisposeAsync()
        {
            // The phone can drop BLE as soon as the Wi-Fi link is up.
            // A closed WinRT object must not mask the TCP result.
            try
            {
                if (rx != null)
                {
                    rx.ValueChanged -= OnValue;
                    if (subscribed && shareService.Session.SessionStatus == GattSessionStatus.Active)
                    {
                        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                        await rx.WriteClientCharacteristicConfigurationDescriptorAsync(
                            GattClientCharacteristicConfigurationDescriptorValue.None).AsTask(stop.Token);
                    }
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or COMException) { }

            foreach (var service in allServices)
            {
                try { service.Dispose(); } catch { }
            }
            try { session.Dispose(); } catch { }
            try { device.Dispose(); } catch { }
        }
    }

    public static async Task<int> RunTextAsync(string id, string text)
    {
        using var batch = SendBatch.FromText(text);
        return await RunBatchCliAsync(id, batch);
    }

    internal static PhoneCandidate? SelectTargetCandidate(IEnumerable<PhoneCandidate> candidates, string id)
    {
        var matching = candidates
            .Where(p => p.Id.Equals(id, StringComparison.OrdinalIgnoreCase) && p.CanConnect)
            .ToArray();
        if (matching.Length == 0 || matching.Any(p => p.ConflictingName))
            return null;
        byte[] key = matching[0].Keys[0];
        if (matching.Any(p => !p.Keys[0].SequenceEqual(key)))
            return null;
        return matching.OrderByDescending(p => p.Reports).First();
    }

    internal static bool MatchesTruncatedBleName(string? bleName, string? classicName)
    {
        if (string.IsNullOrWhiteSpace(bleName) || string.IsNullOrWhiteSpace(classicName))
            return false;
        string ble = bleName.Trim();
        string full = classicName.Trim();
        if (string.Equals(ble, full, StringComparison.OrdinalIgnoreCase))
            return true;
        int ellipsis = ble.IndexOf("...", StringComparison.Ordinal);
        if (ellipsis < 0)
            return false;
        string prefix = ble[..ellipsis];
        string suffix = ble[(ellipsis + 3)..];
        return prefix.Length > 0 &&
               suffix.Length > 0 &&
               full.Length >= prefix.Length + suffix.Length &&
               full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
               full.EndsWith(suffix, StringComparison.OrdinalIgnoreCase);
    }

    public static async Task<bool> SendBatchAsync(
        string id,
        SendBatch batch,
        Action<string>? onStatus,
        Action<TransferProgress>? onProgress,
        CancellationToken cancellationToken,
        PhoneCandidate? recentCandidate = null)
    {
        if (id.Length != 16 || !id.All(char.IsAsciiHexDigit))
            throw new ArgumentException("请指定 16 位接收端编号。");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = deadline.Token;
        deadline.CancelAfter(TimeSpan.FromSeconds(85));
        var adapter = await BluetoothAdapter.GetDefaultAsync().AsTask(token) ?? throw new IOException("找不到蓝牙适配器。");
        using var invitation = new ShareInvitation(adapter.BluetoothAddress);
        invitation.Start();
        PhoneCandidate? phone = recentCandidate != null &&
                                recentCandidate.CanConnect &&
                                recentCandidate.Id.Equals(id, StringComparison.OrdinalIgnoreCase)
            ? recentCandidate
            : null;
        if (phone == null)
        {
            onStatus?.Invoke("正在重新定位目标设备…");
            var candidates = await PhoneDiscovery.ScanAsync(token, seconds: 6);
            phone = SelectTargetCandidate(candidates, id)
                ?? throw new IOException("找不到目标设备，请刷新附近设备后重试。");
        }
        using var link = new SenderLink();
        onStatus?.Invoke($"正在连接 {phone.Name ?? phone.Id}…");
        await using var transport = await ConnectControlTransportAsync(id, phone, onStatus, verbose: false, token);
        using var identity = RSA.Create(2048);
        var mac = Convert.FromHexString(adapter.BluetoothAddress.ToString("X12"));
        return await ExchangeAsync(transport, identity, mac, link, batch, deadline, false, false,
            invitation.Dispose, onStatus, onProgress);
    }

    internal static async Task<(string TransportName, long ElapsedMs)> VerifyLiveNegotiateAsync(
        PhoneCandidate target,
        CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = deadline.Token;
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        var adapter = await BluetoothAdapter.GetDefaultAsync().AsTask(token) ?? throw new IOException("找不到蓝牙适配器。");
        using var invitation = new ShareInvitation(adapter.BluetoothAddress);
        invitation.Start();
        var sw = Stopwatch.StartNew();
        await using var transport = await ConnectControlTransportAsync(target.Id, target, null, verbose: true, token);
        using var identity = RSA.Create(2048);
        var mac = Convert.FromHexString(adapter.BluetoothAddress.ToString("X12"));
        await ExchangeAsync(transport, identity, mac, link: null, batch: null, deadline,
            negotiateOnly: true, notify: true, invitation.Dispose);
        sw.Stop();
        return (transport.TransportName, sw.ElapsedMilliseconds);
    }

    private static async Task<IReadOnlyList<PairedClassicDevice>> GetPairedClassicDevicesAsync(CancellationToken token)
    {
        var result = new List<PairedClassicDevice>();
        try
        {
            var items = await DeviceInformation.FindAllAsync(
                BluetoothDevice.GetDeviceSelectorFromPairingState(true),
                [ContainerProperty, AddressProperty, MajorProperty]).AsTask(token);
            foreach (var item in items)
            {
                if (item.Properties.GetValueOrDefault(AddressProperty) is not string mac)
                    continue;
                if (!ulong.TryParse(mac.Replace(":", "").Replace("-", ""), NumberStyles.AllowHexSpecifier,
                        CultureInfo.InvariantCulture, out ulong addr) || addr is 0 or >= 0xffffffffffff)
                    continue;
                Guid cid = item.Properties.GetValueOrDefault(ContainerProperty) is Guid g ? g : Guid.Empty;
                bool isPhone = Convert.ToInt32(item.Properties.GetValueOrDefault(MajorProperty)) == (int)BluetoothMajorClass.Phone;
                result.Add(new PairedClassicDevice(addr, cid, item.Name ?? "", isPhone));
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch { }
        return result;
    }

    private static async Task<(bool IsPaired, Guid? ContainerId)> ProbeBlePairingMetadataAsync(
        PhoneCandidate candidate,
        bool verbose,
        CancellationToken token)
    {
        try
        {
            using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            probeCts.CancelAfter(TimeSpan.FromSeconds(4));
            using var ble = await BluetoothLEDevice.FromBluetoothAddressAsync(candidate.Address, candidate.AddressType).AsTask(probeCts.Token);
            if (ble == null) return (false, null);
            bool paired = ble.DeviceInformation?.Pairing?.IsPaired == true;
            Guid? container = null;
            string? bleInfoId = ble.DeviceInformation?.Id;
            if (!string.IsNullOrWhiteSpace(bleInfoId))
            {
                try
                {
                    var info = await DeviceInformation.CreateFromIdAsync(bleInfoId, [ContainerProperty]).AsTask(probeCts.Token);
                    if (info.Properties.TryGetValue(ContainerProperty, out object? rawCid) && rawCid is Guid cid && cid != Guid.Empty)
                        container = cid;
                }
                catch { }
            }
            if (verbose)
                Console.WriteLine($"BLE probe state={ble.ConnectionStatus} type={ble.BluetoothAddressType} paired={paired} container={container?.ToString() ?? "none"}");
            return (paired, container);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch { return (false, null); }
    }

    private static async Task<IShareControlTransport?> TryConnectRfcommAsync(
        ulong classicAddress,
        PhoneCandidate phone,
        bool verbose,
        CancellationToken token)
    {
        BluetoothDevice? btDevice = null;
        try
        {
            using var openCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            openCts.CancelAfter(TimeSpan.FromSeconds(6));
            btDevice = await BluetoothDevice.FromBluetoothAddressAsync(classicAddress).AsTask(openCts.Token);
            if (btDevice == null) return null;

            var activeBt = btDevice;
            var svcId = RfcommServiceId.FromUuid(DiscoveryCodec.ServiceUuid);
            foreach (var cacheMode in new[] { BluetoothCacheMode.Cached, BluetoothCacheMode.Uncached })
            {
                RfcommDeviceServicesResult? servicesResult = null;
                try
                {
                    using var sdpCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                    sdpCts.CancelAfter(TimeSpan.FromSeconds(6));
                    servicesResult = await activeBt.GetRfcommServicesForIdAsync(svcId, cacheMode).AsTask(sdpCts.Token);
                    if (verbose)
                        Console.WriteLine($"RFCOMM FE35 ({cacheMode}) addr=0x{classicAddress:X12} err={servicesResult.Error} count={servicesResult.Services.Count}");
                    if (servicesResult.Error != BluetoothError.Success || servicesResult.Services.Count == 0)
                    {
                        foreach (var s in servicesResult.Services) s.Dispose();
                        continue;
                    }

                    var selectedService = servicesResult.Services[0];
                    for (int i = 1; i < servicesResult.Services.Count; i++)
                        servicesResult.Services[i].Dispose();

                    var socket = new StreamSocket();
                    try
                    {
                        using var connCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                        connCts.CancelAfter(TimeSpan.FromSeconds(6));
                        var sw = Stopwatch.StartNew();
                        await socket.ConnectAsync(selectedService.ConnectionHostName, selectedService.ConnectionServiceName).AsTask(connCts.Token);
                        if (verbose)
                            Console.WriteLine($"已建立经典蓝牙 RFCOMM FE35 控制通道 (0x{classicAddress:X12}, {sw.ElapsedMilliseconds} ms)");
                        btDevice = null;
                        return new RfcommShareControlTransport(activeBt, selectedService, socket, phone, verbose);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        socket.Dispose();
                        selectedService.Dispose();
                        throw;
                    }
                    catch (Exception ex)
                    {
                        if (verbose) Console.WriteLine($"RFCOMM ({cacheMode}) 连接失败: {ex.Message}");
                        socket.Dispose();
                        selectedService.Dispose();
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    if (verbose) Console.WriteLine($"RFCOMM ({cacheMode}) 查询异常: {ex.Message}");
                }
            }
            return null;
        }
        finally
        {
            btDevice?.Dispose();
        }
    }

    private static async Task<(IShareControlTransport? Transport, GattCommunicationStatus Status, int Count)> TryConnectBleGattAsync(
        PhoneCandidate currentPhone,
        bool verbose,
        CancellationToken token)
    {
        BluetoothLEDevice? device = null;
        GattSession? connection = null;
        GattDeviceServicesResult? services = null;
        bool handedOff = false;
        GattCommunicationStatus status = GattCommunicationStatus.Unreachable;
        int count = 0;

        try
        {
            using var gattCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            gattCts.CancelAfter(TimeSpan.FromSeconds(8));
            var gattToken = gattCts.Token;

            device = await BluetoothLEDevice.FromBluetoothAddressAsync(currentPhone.Address, currentPhone.AddressType).AsTask(gattToken);
            if (device == null) return (null, status, count);

            if (verbose)
                Console.WriteLine($"BLE state={device.ConnectionStatus} type={device.BluetoothAddressType} paired={device.DeviceInformation.Pairing.IsPaired}");
            connection = await GattSession.FromDeviceIdAsync(device.BluetoothDeviceId).AsTask(gattToken);
            if (connection == null) return (null, status, count);

            if (verbose)
            {
                device.ConnectionStatusChanged += (sender, _) => Console.WriteLine($"蓝牙连接状态 {sender.ConnectionStatus}");
                connection.SessionStatusChanged += (_, e) => Console.WriteLine($"GATT 会话 {e.Status} {e.Error}");
            }
            if (connection.CanMaintainConnection) connection.MaintainConnection = true;

            // Query Uncached directly with a bounded timeout so paired-phone ATT descriptor stalls cannot block for 30s.
            services = await device.GetGattServicesForUuidAsync(DiscoveryCodec.ServiceUuid, BluetoothCacheMode.Uncached).AsTask(gattToken);
            if (verbose)
                Console.WriteLine($"FE35 status={services.Status} count={services.Services.Count} session={connection.SessionStatus} mtu={connection.MaxPduSize}");

            if ((services.Status != GattCommunicationStatus.Success || services.Services.Count == 0) &&
                connection.SessionStatus == GattSessionStatus.Active)
            {
                foreach (var s in services.Services) s.Dispose();
                services = await device.GetGattServicesAsync(BluetoothCacheMode.Uncached).AsTask(gattToken);
                if (verbose)
                    Console.WriteLine($"BLE services={services.Status} count={services.Services.Count} session={connection.SessionStatus} mtu={connection.MaxPduSize}");
            }

            var share = services.Services.Where(s => s.Uuid == DiscoveryCodec.ServiceUuid).ToArray();
            status = services.Status;
            count = share.Length;
            if (services.Status == GattCommunicationStatus.Success && share.Length == 1)
            {
                handedOff = true;
                return (new BleGattShareControlTransport(device, connection, share[0], services.Services, currentPhone, verbose), status, count);
            }
            return (null, status, count);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            if (verbose) Console.WriteLine("BLE GATT FE35 发现超时（8 秒），跳过阻塞等待。");
            return (null, GattCommunicationStatus.Unreachable, 0);
        }
        finally
        {
            if (!handedOff)
            {
                if (services != null)
                    foreach (var s in services.Services) s.Dispose();
                connection?.Dispose();
                device?.Dispose();
            }
        }
    }

    private static async Task<IShareControlTransport> ConnectControlTransportAsync(
        string id,
        PhoneCandidate initialPhone,
        Action<string>? onStatus,
        bool verbose,
        CancellationToken token)
    {
        var currentPhone = initialPhone;
        GattCommunicationStatus lastStatus = GattCommunicationStatus.Unreachable;
        int lastCount = 0;
        var classicDevices = await GetPairedClassicDevicesAsync(token);
        var classicPhones = classicDevices.Where(d => d.IsPhone).ToArray();

        for (int attempt = 0; attempt < 3; attempt++)
        {
            if (attempt > 0)
            {
                onStatus?.Invoke($"正在重试连接 {currentPhone.Name ?? currentPhone.Id}（第 {attempt + 1} 次）…");
                if (verbose) Console.WriteLine($"第 {attempt + 1} 次尝试连接 FE35 服务…");
                await Task.Delay(700, token);
                try
                {
                    var refreshed = await PhoneDiscovery.ScanAsync(token, seconds: 3);
                    var match = SelectTargetCandidate(refreshed, id);
                    if (match != null)
                    {
                        currentPhone = match;
                        if (verbose) Console.WriteLine($"刷新目标 {currentPhone.Id} type={currentPhone.AddressType} reports={currentPhone.Reports}");
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch { }
            }

            var (leIsPaired, leContainer) = await ProbeBlePairingMetadataAsync(currentPhone, verbose, token);

            var rfcommCandidates = new List<ulong>();
            if (leContainer != null)
            {
                foreach (var d in classicDevices.Where(d => d.Container == leContainer))
                    if (!rfcommCandidates.Contains(d.Address)) rfcommCandidates.Add(d.Address);
            }
            bool matchedByName = false;
            foreach (var d in classicPhones.Where(d => MatchesTruncatedBleName(currentPhone.Name, d.Name)))
            {
                matchedByName = true;
                if (!rfcommCandidates.Contains(d.Address)) rfcommCandidates.Add(d.Address);
            }
            if (classicPhones.Length == 1 && !rfcommCandidates.Contains(classicPhones[0].Address))
            {
                rfcommCandidates.Add(classicPhones[0].Address);
            }

            bool matchedByContainer = leContainer != null && classicDevices.Any(d => d.Container == leContainer);
            bool preferRfcommFirst = rfcommCandidates.Count > 0 && (leIsPaired || matchedByContainer || matchedByName);

            if (preferRfcommFirst)
            {
                foreach (ulong classicAddr in rfcommCandidates)
                {
                    var rfcomm = await TryConnectRfcommAsync(classicAddr, currentPhone, verbose, token);
                    if (rfcomm != null) return rfcomm;
                }
                var gattFallback = await TryConnectBleGattAsync(currentPhone, verbose, token);
                lastStatus = gattFallback.Status;
                lastCount = gattFallback.Count;
                if (gattFallback.Transport != null) return gattFallback.Transport;
            }
            else
            {
                var gatt = await TryConnectBleGattAsync(currentPhone, verbose, token);
                lastStatus = gatt.Status;
                lastCount = gatt.Count;
                if (gatt.Transport != null) return gatt.Transport;

                foreach (ulong classicAddr in rfcommCandidates)
                {
                    var rfcomm = await TryConnectRfcommAsync(classicAddr, currentPhone, verbose, token);
                    if (rfcomm != null) return rfcomm;
                }
            }
        }

        throw new IOException($"分享服务不可用：{lastStatus}，数量 {lastCount}。");
    }

    private static async Task<int> RunBatchCliAsync(string id, SendBatch batch)
    {
        using var cancelled = new CancellationTokenSource();
        void Cancel(object? _, ConsoleCancelEventArgs e) { e.Cancel = true; cancelled.Cancel(); }
        Console.CancelKeyPress += Cancel;
        try
        {
            using var instance = new Mutex(false, @"Local\CleanShareLocal.LiveProbe.Receiver", out bool created);
            if (!created) throw new IOException("本机已有独立收发会话，请等待它结束。");
            bool sent = await SendBatchAsync(id, batch, Console.WriteLine,
                p => Console.WriteLine($"已发送 {p.Percent}% ({p.BytesTransferred:N0} / {p.TotalBytes:N0} B)"), cancelled.Token);
            Console.WriteLine(sent ? "已收到接收端的 DFile 完成确认。" : "对端拒收或取消传输。");
            return sent ? 0 : 4;
        }
        catch (OperationCanceledException) { Console.Error.WriteLine("已取消或超时。"); return 3; }
        catch (Exception ex) { Console.Error.WriteLine(ex.Message); return 1; }
        finally { Console.CancelKeyPress -= Cancel; }
    }

    public static async Task<int> RunAsync(string id, string[]? paths = null, bool negotiateOnly = false, bool notify = false)
    {
        using var cancelled = new CancellationTokenSource();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancelled.Token);
        var token = deadline.Token;
        void Cancel(object? sender, ConsoleCancelEventArgs e) { e.Cancel = true; cancelled.Cancel(); }
        Console.CancelKeyPress += Cancel;
        try
        {
            if (id.Length != 16 || !id.All(char.IsAsciiHexDigit))
                throw new ArgumentException("请指定 discover 输出的 16 位接收端编号。");
            using var batch = paths == null ? null : new SendBatch(paths);
            using var instance = new Mutex(false, @"Local\CleanShareLocal.LiveProbe.Receiver", out bool created);
            if (!created) throw new IOException("本机已有独立收发会话，请等待它结束。");
            deadline.CancelAfter(TimeSpan.FromSeconds(80));
            var adapter = await BluetoothAdapter.GetDefaultAsync() ?? throw new IOException("找不到蓝牙适配器。");
            using var invitation = new ShareInvitation(adapter.BluetoothAddress);
            invitation.Start();
            var candidates = await PhoneDiscovery.ScanAsync(token);
            var phone = SelectTargetCandidate(candidates, id)
                ?? throw new IOException("找不到唯一且带公钥摘要的目标，请重新 discover。");
            Console.WriteLine($"已匹配 {phone.Id} type={phone.AddressType} connectable={phone.Connectable} reports={phone.Reports}");
            using var link = batch == null ? null : new SenderLink();
            if (link != null)
            {
                Console.WriteLine($"准备向 {phone.Name ?? phone.Id} 发送 {batch!.Count} 个文件，共 {batch.TotalBytes:N0} 字节。");
            }
            await using var transport = await ConnectControlTransportAsync(id, phone, null, verbose: true, token);
            using var identity = RSA.Create(2048);
            var mac = Convert.FromHexString(adapter.BluetoothAddress.ToString("X12"));
            bool sent = await ExchangeAsync(transport, identity, mac, link, batch, deadline, negotiateOnly, notify,
                invitation.Dispose);
            Console.WriteLine(negotiateOnly ? "已收到对端的 Wi-Fi Direct 建链消息，未发送网络配置或文件。" :
                batch == null ? $"已完成 {transport.TransportName} 握手和公钥摘要核对。未发送文件。" :
                sent ? "已收到接收端的 DFile 完成确认。" : "对端拒收或取消传输。");
            return sent ? 0 : 4;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            Console.Error.WriteLine(cancelled.IsCancellationRequested ? "已取消。" : "分享连接超时。");
            return 3;
        }
        catch (OperationCanceledException ex)
        {
            Console.Error.WriteLine($"系统或对端取消了当前连接操作（0x{ex.HResult:X8}）。");
            return 3;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex.Message); return 1; }
        finally { Console.CancelKeyPress -= Cancel; }
    }

    private static async Task<bool> ExchangeAsync(IShareControlTransport transport, RSA identity,
        byte[] address, SenderLink? link, SendBatch? batch, CancellationTokenSource deadline, bool negotiateOnly, bool notify,
        Action stopInvitation, Action<string>? onStatus = null, Action<TransferProgress>? onProgress = null)
    {
        var token = deadline.Token;
        await transport.PrepareAsync(printCharacteristics: batch == null, token);

        using var session = await ShareInitiator.OpenAsync(identity, address, transport.Phone.Keys,
            transport.WriteAsync, transport.ReadFrameAsync, token);
        stopInvitation();
        Console.WriteLine($"{transport.TransportName} 公钥摘要和会话挑战已验证。");
        if (negotiateOnly && notify) await SenderLink.RequestOfferAsync(session, null, transport.WriteAsync, transport.ReadFrameAsync, token);
        else if (negotiateOnly) await SenderLink.NegotiateAsync(session, null, transport.WriteAsync, transport.ReadFrameAsync, token);
        if (link == null || batch == null) return true;
        onStatus?.Invoke("正在建立 Wi-Fi Direct 传输通道…");
        Console.WriteLine("正在建立本次专用无线组。");
        await link.StartAsync(token);
        Console.WriteLine("正在协商 Wi-Fi Direct。");
        using var client = await link.ConnectAsync(session, transport.WriteAsync, transport.ReadFrameAsync, token);
        deadline.CancelAfter(Timeout.Infinite);
        if (client.Client.Available == 0) await Task.Delay(350, token);
        if (client.Client.Available != 0) Console.WriteLine("手机已主动发来 TCP 握手数据。");
        onStatus?.Invoke("等待手机确认接收…");
        return await new SenderChannels(client.GetStream()).SendAsync(identity, address, session.PeerHash, batch, token, onProgress);
    }
}
