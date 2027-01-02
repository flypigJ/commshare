using System.Security.Cryptography;
using NearbyShare;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Enumeration;

namespace CleanShare.LiveProbe;

internal sealed class PhoneCandidate(ulong address, BluetoothAddressType type)
{
    public ulong Address { get; } = address;
    public BluetoothAddressType AddressType { get; } = type;
    // Bind a selection to the same announced public key, even across BLE address rotation.
    public string Id => Keys.Count == 1 ? Convert.ToHexString(SHA256.HashData(Keys[0]))[..16] : "—";
    public HashSet<byte> Kinds { get; } = [];
    public List<byte[]> Keys { get; } = [];
    public string? Name { get; private set; }
    public bool ConflictingName { get; private set; }
    public bool HasService { get; set; }
    public bool Connectable { get; set; }
    public int Reports { get; set; }
    public int InvalidFields { get; set; }
    public bool CanConnect => !ConflictingName && (HasService || Kinds.Contains(0x0f)) && Keys.Count == 1;

    public void Add(SharePeer item)
    {
        Kinds.Add(item.Kind);
        if (item is { Kind: 0x0f, Name: not null } && !item.Name.Any(c => char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format))
        {
            if (Name != null && Name != item.Name) ConflictingName = true;
            Name = item.Name;
        }
        if (item.PublicHash is {Length: 20} key && !Keys.Any(x => x.SequenceEqual(key)) && Keys.Count < 4)
            Keys.Add(key);
    }
}

internal static class PhoneDiscovery
{
    public static async Task<int> CheckPairedAsync(string name)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var token = limit.Token;
        try
        {
            var paired = await DeviceInformation.FindAllAsync(BluetoothDevice.GetDeviceSelectorFromPairingState(true)).AsTask(token);
            var matching = paired.Where(d => string.Equals(d.Name, name, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matching.Length != 1) throw new IOException($"同名已配对设备数为 {matching.Length}，停止连接。");
            using var phone = await BluetoothDevice.FromIdAsync(matching[0].Id).AsTask(token);
            if (phone == null || phone.ClassOfDevice.MajorClass != BluetoothMajorClass.Phone || !phone.DeviceInformation.Pairing.IsPaired)
                throw new IOException("指定设备并非已配对手机。");
            Console.WriteLine("已找到已配对手机，正在查询 FE35。");
            var entries = await DeviceInformation.FindAllAsync(BluetoothLEDevice.GetDeviceSelectorFromPairingState(true)).AsTask(token);
            var lowEnergy = entries.Where(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase)).ToArray();
            Console.WriteLine($"同名已配对 BLE 设备 {lowEnergy.Length}。");
            if (lowEnergy.Length > 1) throw new IOException("低功耗蓝牙名称重复，停止连接。");
            using var ble = lowEnergy.Length == 1
                ? await BluetoothLEDevice.FromIdAsync(lowEnergy[0].Id).AsTask(token)
                : await BluetoothLEDevice.FromBluetoothAddressAsync(phone.BluetoothAddress).AsTask(token);
            if (ble == null) throw new IOException("无法从该配对记录取得低功耗蓝牙设备。");
            Console.WriteLine($"BLE state={ble.ConnectionStatus} paired={ble.DeviceInformation.Pairing.IsPaired}");
            await ScanAsync(token, true, ble.BluetoothAddress);
            var services = await ble.GetGattServicesForUuidAsync(DiscoveryCodec.ServiceUuid, BluetoothCacheMode.Uncached).AsTask(token);
            try
            {
                Console.WriteLine($"FE35 status={services.Status} count={services.Services.Count}");
                if (services.Status != GattCommunicationStatus.Success || services.Services.Count != 1) return 3;
                var chars = await services.Services[0].GetCharacteristicsAsync(BluetoothCacheMode.Uncached).AsTask(token);
                foreach (var c in chars.Characteristics)
                    Console.WriteLine($"{c.Uuid.ToString()[4..8]} {c.CharacteristicProperties}");
                return chars.Status == GattCommunicationStatus.Success ? 0 : 3;
            }
            finally { foreach (var s in services.Services) s.Dispose(); }
        }
        catch (OperationCanceledException) { Console.Error.WriteLine("FE35 查询超时。"); return 3; }
        catch (Exception ex) { Console.Error.WriteLine(ex.Message); return 1; }
    }

    public static async Task<PhoneCandidate[]> ScanAsync(CancellationToken token, bool diagnostics = false,
        ulong? pairedAddress = null, bool legacyOnly = false, bool invite = false,
        int seconds = 8)
    {
        var seen = new Dictionary<(ulong, BluetoothAddressType), PhoneCandidate>();
        bool closed = false;
        var scanner = new BluetoothLEAdvertisementWatcher { ScanningMode = BluetoothLEScanningMode.Active };
        var radio = await BluetoothAdapter.GetDefaultAsync() ?? throw new IOException("未找到蓝牙适配器。");
        // A visible phone can listen for the sender's discovery announcement
        // without advertising a receiver. Use only our own adapter summary.
        using var invitation = invite ? new ShareInvitation(radio.BluetoothAddress) : null;
        if (radio.IsExtendedAdvertisingSupported && !legacyOnly) scanner.AllowExtendedAdvertisements = true;
        var totals = new System.Collections.Concurrent.ConcurrentDictionary<string, int>();
        void Count(string label)
        {
            if (diagnostics) totals.AddOrUpdate(label, 1, (_, n) => n + 1);
        }
        var stopped = new TaskCompletionSource<BluetoothError>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnAdvertisement(BluetoothLEAdvertisementWatcher sender, BluetoothLEAdvertisementReceivedEventArgs args)
        {
            var adv = args.Advertisement;
            Count("reports");
            if (args.BluetoothAddress == pairedAddress) Count("paired-reports");
            bool service = adv.ServiceUuids.Contains(DiscoveryCodec.ServiceUuid);
            if (service) Count("uuid-FE35");
            var parts = new List<(string Source, byte[] Bytes)>();
            foreach (var data in adv.ManufacturerData)
            {
                if (data.CompanyId == DiscoveryCodec.CompanyId)
                {
                    var bytes = BluetoothDiscovery.Bytes(data.Data);
                    if (bytes.Length > 0) Count($"027D-{bytes[0]:X2}/{bytes.Length}");
                    parts.Add(("Manufacturer", bytes));
                }
            }
            foreach (var field in adv.GetSectionsByType(0x16))
            {
                byte[] raw = BluetoothDiscovery.Bytes(field.Data);
                if (raw is [0x35, 0xfe, ..]) { Count("service-FE35"); service = true; parts.Add(("ServiceData", raw[2..])); }
            }
            if (!service && parts.Count == 0) return;
            lock (seen)
            {
                if (closed) return;
                var id = (args.BluetoothAddress, args.BluetoothAddressType);
                if (!seen.TryGetValue(id, out var candidate))
                {
                    if (seen.Count >= 128) return;
                    seen.Add(id, candidate = new(id.Item1, id.Item2));
                }
                candidate.HasService |= service;
                candidate.Connectable |= args.IsConnectable;
                candidate.Reports++;
                foreach (var part in parts)
                {
                    try
                    {
                        var peer = DiscoveryCodec.Parse(id.Item1, id.Item2.ToString(), args.RawSignalStrengthInDBm,
                            args.Timestamp, part.Source, part.Bytes);
                        if (peer.Layout == "Known") candidate.Add(peer);
                    }
                    catch (InvalidDataException) { candidate.InvalidFields++; }
                }
            }
        }
        scanner.Received += OnAdvertisement;
        scanner.Stopped += (_, e) => stopped.TrySetResult(e.Error);
        try
        {
            scanner.Start();
            invitation?.Start();
            if (diagnostics) Console.WriteLine($"BLE radio={(await radio.GetRadioAsync())?.State} extended={scanner.AllowExtendedAdvertisements}");
            var wait = Task.Delay(TimeSpan.FromSeconds(seconds), token);
            if (await Task.WhenAny(wait, stopped.Task) == stopped.Task)
                throw new IOException($"蓝牙扫描提前结束：{await stopped.Task}");
            await wait;
        }
        finally
        {
            // A callback can already be in flight after removal from Received.
            lock (seen) closed = true;
            if (invitation != null && diagnostics)
                Console.WriteLine($"发送端发现广播 {invitation.AdvertisementStatus}");
            scanner.Received -= OnAdvertisement;
            scanner.Stop();
            if (diagnostics) Console.WriteLine(string.Join(" ", totals.OrderByDescending(p => p.Value).Take(24).Select(p => $"{p.Key}={p.Value}")));
        }
        lock (seen) return seen.Values.Where(x => x.HasService || x.Kinds.Count != 0 || x.InvalidFields > 0).ToArray();
    }

    public static async Task<int> ListAsync(bool legacyOnly = false, bool invite = false)
    {
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var token = deadline.Token;
            var phones = await ScanAsync(token, diagnostics: true, legacyOnly: legacyOnly, invite: invite);
            foreach (var phone in phones)
                Console.WriteLine($"{phone.Id} FE35={phone.HasService} kinds={string.Join(',',phone.Kinds.Order().Select(k => k.ToString("X2")))} keys={phone.Keys.Count} invalid={phone.InvalidFields} reports={phone.Reports} type={phone.AddressType} connectable={phone.Connectable} ready={phone.CanConnect} name={phone.Name ?? "—"}");
            if (!phones.Any(x => x.CanConnect)) Console.WriteLine("没有可验证的接收端，请检查手机华为分享的可见性。");
            return phones.Any(x => x.CanConnect) ? 0 : 3;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex.Message); return 1; }
    }
}
