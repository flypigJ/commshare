using System.Globalization;
using System.Net;
using System.Net.Sockets;
using CommShare.Desktop;
using HwCommShare.Independent;
using Windows.Devices.Radios;
using System.Text.Json;
using HwCommShare.Independent.Protocol;

// Inspect the launch request without actually opening UAC.
using (var script = File.OpenRead(typeof(SharingPreparation).Assembly.Location))
{
    const string key = "COMMSHARE_PREPARE_SHA256";
    var savedHash = Environment.GetEnvironmentVariable(key);
    try
    {
        var ticket = Guid.NewGuid();
        var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(script));
        script.Position = 0;
        Environment.SetEnvironmentVariable(key, digest);
        var request = SharingPreparation.Request(ticket, script);
        var parameters = request.ArgumentList.ToArray();
        if (request.FileName != Path.Combine(AppContext.BaseDirectory, "CommShare.exe") ||
            request.Verb != "runas" || !request.UseShellExecute ||
            parameters is not [SharingPreparation.Argument, _, _, _, _] ||
            parameters[1] != ticket.ToString("N") || parameters[2] != Environment.ProcessId.ToString() ||
            parameters[4] != digest)
            throw new Exception("Elevation must target the packaged CommShare executable.");
        if (SharingPreparation.Run(parameters) != 4 ||
            SharingPreparation.Run([.. parameters, "unexpected"]) != 4 ||
            SharingPreparation.Run([SharingPreparation.Argument, "invalid", "0", "", digest]) != 4)
            throw new Exception("Invalid preparation request was accepted.");
        Environment.SetEnvironmentVariable(key, new string('0', 64));
        script.Position = 0;
        try { SharingPreparation.Request(ticket, script); throw new Exception("Modified preparation script accepted."); }
        catch (InvalidDataException) { }
        Console.WriteLine("Passed: CommShare UAC target, fixed arguments, caller and package hash checks (no elevation).");
    }
    finally { Environment.SetEnvironmentVariable(key, savedHash); }
}

var negotiation = new { MSG_TYPE = 90, AUTHTYPE = 1, REPLY = -20021, bindLevel = 0, CRYPTOSUPPORT = false,
    LOCALDEVICEID = "synthetic-peer", IDENTICALACCOUNT = false };
bool AllowsPin(object message) => DeviceManagerProtocol.CanRequestPinConfirmation(JsonSerializer.SerializeToElement(message), out _);
if (!AllowsPin(negotiation) || !AllowsPin(negotiation with { REPLY = -20022 }) ||
    AllowsPin(negotiation with { MSG_TYPE = 200 }) || AllowsPin(negotiation with { REPLY = -1 }) ||
    AllowsPin(negotiation with { IDENTICALACCOUNT = true }) || AllowsPin(negotiation with { CRYPTOSUPPORT = true }))
    throw new Exception("Only a supported MSG90 may start a fresh phone consent request.");
string? Failure(object value) => TrustStatus.Failure(JsonSerializer.SerializeToElement(value));
if (Failure(new { authentication = new { outcome = "PhoneRejectedReauthentication" } }) != "trust" ||
    Failure(new { failureStage = "local-binding" }) != "local-binding" ||
    Failure(new { authentication = new { outcome = "AuthenticationValidationFailed", lastStage = "HiChainServerProof",
        errorType = "CryptographicException" } }) != "proof-failed" ||
    Failure(new { authentication = new { outcome = "PeerIdentityMismatch" } }) != "identity-mismatch" ||
    Failure(new { authentication = new { outcome = "AuthenticationDeadline" } }) != null ||
    Failure(new { failureStage = "direct-rejected", phoneResult = -426114923,
        authentication = new { outcome = "IndependentSoftBusAuthenticationCompleted" } }) != null)
    throw new Exception("Incorrect distinction between trust and transport failures.");

var interruption = new Dictionary<string, object?>
{
    ["failureStage"] = "data-channel", ["failureReason"] = nameof(EndOfStreamException),
    ["internetSharingExitedCleanly"] = true, ["ownedGoStopped"] = true
};
SharingEnd End(bool stop = false, bool ready = true) => SharingCompletion.Classify(interruption, ready, stop);
if (End() != SharingEnd.BluetoothLost || End(stop: true) != SharingEnd.Normal ||
    End(ready: false) != SharingEnd.Failed)
    throw new Exception("A ready RFCOMM stream closed without a stop request must not pass as a normal stop.");
interruption["phoneResult"] = 1;
if (End() != SharingEnd.Failed) throw new Exception("Phone rejection must suppress automatic reconnect.");
interruption.Remove("phoneResult");
foreach (string field in new[] { "ownedGoStopped", "internetSharingExitedCleanly" })
{
    interruption[field] = false;
    if (End() != SharingEnd.Failed) throw new Exception("Do not reconnect while cleanup is incomplete.");
    interruption[field] = true;
}
interruption["failureReason"] = "integrity";
if (End() != SharingEnd.Failed) throw new Exception("Do not retry an integrity failure.");
interruption["failureReason"] = nameof(OperationCanceledException);
if (End() != SharingEnd.Normal) throw new Exception("Bounded session expiry must not reconnect.");
Console.WriteLine("Passed: interruption, cleanup, phone refusal and explicit stop are distinct.");

string fixture = Directory.CreateTempSubdirectory("CommShare-renew-").FullName;
try
{
    var identity = new IndependentIdentityStore(fixture).GetOrCreateIdentity();
    void Bind(string directory, string group)
    {
        var store = new IndependentBindingStore(directory);
        var seed = store.GetOrCreatePendingSeed(identity.DeviceId);
        store.Commit(new(1, IndependentBindingStore.EcSpekeProtocol, group, "group", "owner",
            identity.DeviceId, seed, new byte[32], [1], new byte[32], 0, "peer", DateTimeOffset.UtcNow));
        System.Security.Cryptography.CryptographicOperations.ZeroMemory(seed);
    }
    Bind(fixture, "original");
    var live = new IndependentBindingStore(fixture);
    byte[] before = File.ReadAllBytes(live.BindingPath);
    using (var failed = new PairingAttempt(fixture))
    {
        Bind(failed.DirectoryPath, "unconfirmed");
        if (failed.Publish(JsonSerializer.SerializeToElement(new { bindingSignatureVerified = false, bindingCompleted = true, finishSent = true })))
            throw new Exception("Unverified replacement accepted.");
    }
    if (!before.AsSpan().SequenceEqual(File.ReadAllBytes(live.BindingPath))) throw new Exception("Failed attempt changed binding.");
    using (var replacement = new PairingAttempt(fixture))
    {
        Bind(replacement.DirectoryPath, "renewed");
        if (!replacement.Publish(JsonSerializer.SerializeToElement(new { bindingSignatureVerified = true, bindingCompleted = true, finishSent = true })))
            throw new Exception("Verified replacement rejected.");
    }
    var saved = live.Read();
    if (saved.GroupId != "renewed" || saved.OwnDeviceId != identity.DeviceId) throw new Exception("Renewal not committed.");
    System.Security.Cryptography.CryptographicOperations.ZeroMemory(saved.OwnEd25519Seed);
}
finally
{
    foreach (var file in Directory.EnumerateFiles(fixture)) File.Delete(file);
    Directory.Delete(fixture);
}
Console.WriteLine("Passed: unilateral trust, consent checks, classification and staged DPAPI replacement.");

byte[] response = new byte[38];
response[16] = 18;
response[20] = 2;
response[22] = 1;
var accepted = new MobileHandshake();
accepted.Observe(response);
accepted.InitialClosed();
var takeover = accepted.WaitAsync(CancellationToken.None);
if (accepted.Result != 0 || takeover.IsCompleted || !accepted.AdmitSignal() || await takeover != null ||
    accepted.AdmitSignal()) throw new Exception("Signal must be able to take over exactly once after initial EOF.");

foreach (byte reason in new byte[] { 1, 2, 3 })
{
    response[24] = reason;
    var rejected = new MobileHandshake();
    rejected.Observe(response);
    if (await rejected.WaitAsync(CancellationToken.None) != "mobile-rejected" || rejected.Result != reason ||
        rejected.AdmitSignal() || Failure(new { failureStage = "mobile-rejected", phoneResult = reason }) != null)
        throw new Exception("Preserve the phone's rejection reason and the current pairing.");
}

foreach (int offset in new[] { 12, 16, 20 })
{
    var invalid = new MobileHandshake();
    response[offset]++;
    invalid.Observe(response);
    response[offset]--;
    if (!invalid.Pending || invalid.Result != null) throw new Exception("Malformed reply interpreted as a rejection.");
}
var closed = new MobileHandshake();
closed.InitialClosed();
if (await closed.WaitAsync(CancellationToken.None, grace: TimeSpan.Zero) != "mobile-timeout" || closed.AdmitSignal())
    throw new Exception("Missing signal after EOF must end negotiation.");
var silent = new MobileHandshake();
if (await silent.WaitAsync(CancellationToken.None, limit: TimeSpan.FromMilliseconds(10)) != "mobile-timeout")
    throw new Exception("Silent phone must not leave the startup pending.");
using (var stop = new CancellationTokenSource())
{
    var cancelled = new MobileHandshake();
    cancelled.InitialClosed();
    var waiting = cancelled.WaitAsync(stop.Token);
    stop.Cancel();
    try { await waiting; throw new Exception("Stop must cancel negotiation without a retryable timeout."); }
    catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
}

int switches = 0;
Task<bool> PowerOn(int index, CancellationToken _) => Task.FromResult(++switches == 1 && index == 1);
if (await WifiRadio.EnableAsync([RadioState.Off, RadioState.On], PowerOn, default) != WifiReadiness.Unchanged ||
    await WifiRadio.EnableAsync([RadioState.Disabled], PowerOn, default) != WifiReadiness.Blocked ||
    await WifiRadio.EnableAsync([RadioState.Unknown], PowerOn, default) != WifiReadiness.Unchanged ||
    await WifiRadio.EnableAsync([RadioState.Disabled, RadioState.Off], PowerOn, default) != WifiReadiness.Enabled ||
    await WifiRadio.EnableAsync([RadioState.Off], PowerOn, default) != WifiReadiness.Blocked || switches != 2)
    throw new Exception("Only a switchable, powered-off Wi-Fi radio may be enabled.");
Console.WriteLine("Passed: Wi-Fi already on, policy-disabled, unknown, off and access refused.");
if (!WifiAvailability.AllOff([RadioState.Off, RadioState.Disabled]) ||
    WifiAvailability.AllOff([RadioState.Off, RadioState.On]) ||
    WifiAvailability.AllOff([RadioState.Unknown]) || WifiAvailability.AllOff([]))
    throw new Exception("Only confirmed disabled Wi-Fi radios should block sharing.");

int polls = 0;
if (!await WifiAvailability.WaitForDirectReleaseAsync(() => ++polls < 2, CancellationToken.None) || polls != 2 ||
    await WifiAvailability.WaitForDirectReleaseAsync(() => true, CancellationToken.None) ||
    Failure(new { failureStage = "direct-busy" }) != null)
    throw new Exception("Wait for transient Wi-Fi Direct occupancy, preserve active groups and pairing.");

if (args is ["--bound-phone"])
{
    string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CommShareLocal/pairing/phone.txt");
    var address = ulong.Parse(File.ReadAllText(path).Trim().Replace(":", ""), NumberStyles.HexNumber);
    using var phone = await Windows.Devices.Bluetooth.BluetoothDevice.FromBluetoothAddressAsync(address);
    bool windowsPaired = phone?.DeviceInformation.Pairing.IsPaired == true;
    int serviceCount = 0;
    Console.WriteLine($"Resolved={phone?.BluetoothAddress == address} WindowsPaired={windowsPaired}");
    if (phone is not null)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var ag = Windows.Devices.Bluetooth.Rfcomm.RfcommServiceId.FromUuid(new Guid("0000111f-0000-1000-8000-00805f9b34fb"));
        try
        {
            var services = await phone.GetRfcommServicesForIdAsync(ag).AsTask(limit.Token);
            serviceCount = services.Services.Count;
            Console.WriteLine($"HandsFree={services.Error} ServiceCount={serviceCount}");
            foreach (var service in services.Services) service.Dispose();
        }
        catch (Exception e) { Console.WriteLine($"HandsFree={e.GetType().Name}"); }
    }
    using var signal = new PhoneSignal(address);
    SignalReading last = default;
    for (int i = 0; i < 7; i++)
    {
        await Task.Delay(4000);
        last = signal.Snapshot();
        Console.WriteLine($"t={(i + 1) * 4}s Cell={last.Cellular} Radio={last.Radio ?? "-"} Combined={last.Bars} HfpStage={signal.CellularStatus}");
    }
    if (windowsPaired && serviceCount == 1 && (last.Cellular is null || signal.CellularStatus != "reading"))
        throw new Exception($"Bound phone HFP signal did not stay healthy past 28s: Cell={last.Cellular} HfpStage={signal.CellularStatus}");
    return;
}

if (PhoneSignal.ParseRadio("""0,0,"operator, inc",13""") != "5G" ||
    PhoneSignal.ParseRadio("""0,0,"5G-A",7""") != "4G" || PhoneSignal.ParseRadio("""0,0,"5A" """) != null ||
    PhoneSignal.ParseRadio("""0,0,"example",99""") != null) throw new Exception("Incorrect radio badge.");
if (PhoneSignal.ParseRegistration("""2,1,"000001","000000001",11""") != "5G" ||
    PhoneSignal.ParseRegistration("2,5,,,13,0,0") != "5G" ||
    PhoneSignal.ParseRegistration("2,5,,,7") != "4G" ||
    PhoneSignal.ParseRegistration("2,3,,,11") != null || PhoneSignal.ParseRegistration("0,1") != null ||
    PhoneSignal.ParseRegistration("2,1,,,42") != null)
    throw new Exception("Radio generation requires a registered phone and a recognized access technology.");

byte[] testKey = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
var reply = WifiDirectNegotiation.CreateControl(testKey, 2, 4, 1, "{}"u8) with { Sequence = long.MinValue + 3 };
if (!WifiDirectNegotiation.Decrypt(reply, testKey, 2).AsSpan().SequenceEqual("{}"u8))
    throw new Exception("Signed server sequence failed.");
try { WifiDirectNegotiation.Decrypt(reply with { Sequence = long.MinValue + 2 }, testKey, 2); throw new Exception("Wrong role accepted."); }
catch (InvalidDataException) { }
reply.Payload[^1] ^= 1;
try { WifiDirectNegotiation.Decrypt(reply, testKey, 2); throw new Exception("Corrupt payload accepted."); }
catch (System.Security.Cryptography.CryptographicException) { }

int index = PhoneSignal.SignalIndex("""("service",(0,1)),("call",(0,1)),("signal",(0-5)),("roam",(0,1))""");
if (index != 2 || PhoneSignal.SignalValue("1,0,4,1", index) != 4 || PhoneSignal.SignalValue("1,0,6,1", index) != null ||
    PhoneSignal.SignalIndex("""("battery",(0-5))""") != -1 ||
    !PhoneSignal.SupportsThreeWayCalling("1903") || !PhoneSignal.SupportsThreeWayCalling(" 1 ") ||
    PhoneSignal.SupportsThreeWayCalling("32") || PhoneSignal.SupportsThreeWayCalling("") ||
    new SignalReading(5,-84).Bars != 2 || new SignalReading(2,-45).Bars != 2 ||
    new SignalReading(0,-45).Bars != 0 || new SignalReading(null,-50).Bars != 5 || new SignalReading(5,null).Bars != 5 ||
    new SignalReading(0,null).Bars != 0 || new SignalReading(null,null).Bars != null || new SignalReading(null,0).Bars != null)
    throw new Exception("Signal semantics failed.");

static async Task<string> RunAtQuery(string command, string wireResponse, string prefix = "+CIND:")
{
    using var input = new MemoryStream(System.Text.Encoding.ASCII.GetBytes(wireResponse));
    using var output = new MemoryStream();
    return await PhoneSignal.QueryAsync(input, output, command, CancellationToken.None, prefix);
}
if (await RunAtQuery("AT+BRSF=0", "\r\n+BRSF: 1903\r\n\r\nOK\r\n", "+BRSF:") != "1903" ||
    await RunAtQuery("AT+CIND?", "\r\n+CIEV: 4,3\r\n\r\n+CIND: 0,0,1,5,0,4,0\r\n\r\nOK\r\n") != "0,0,1,5,0,4,0" ||
    await RunAtQuery("AT+CHLD=?", "\r\nERROR\r\n", "+CHLD:") != "" ||
    await RunAtQuery("AT+COPS=3,0", "\r\nERROR\r\n", "+COPS:") != "" ||
    await RunAtQuery("AT+COPS?", "\r\nERROR\r\n", "+COPS:") != "" ||
    await RunAtQuery("AT+C5GREG?", "\r\n+CME ERROR: 4\r\n", "+C5GREG:") != "" ||
    await RunAtQuery("AT+CEREG?", "\r\nERROR\r\n", "+CEREG:") != "")
    throw new Exception("HFP AT query parsing or optional error tolerance failed.");
using (var wire = new PhoneReplies("OK\r\n+COPS: 0,0,\"operator\"\r\nOK\r\nERROR\r\n+CEREG: 2,1,,,7\r\nOK\r\n" +
    "+COPS: 0,0,\"operator\"\r\nOK\r\n+CEREG: 2,1,,,13\r\nOK\r\n+COPS: 0,0,\"operator\",7\r\nOK\r\n"))
using (var requests = new MemoryStream())
{
    var technology = new PhoneSignal.RadioQuery([]);
    if (await technology.ReadAsync(wire, requests, CancellationToken.None) != "4G" ||
        await technology.ReadAsync(wire, requests, CancellationToken.None) != "5G" ||
        await technology.ReadAsync(wire, requests, CancellationToken.None) != "4G" ||
        System.Text.Encoding.ASCII.GetString(requests.ToArray()) !=
            "AT+COPS=3,0\rAT+COPS?\rAT+C5GREG?\rAT+CEREG?\rAT+COPS?\rAT+CEREG?\rAT+COPS?\r")
        throw new Exception("Radio fallback must skip unsupported queries and prefer an explicit COPS reading.");
}
using (var wire = new PhoneReplies("ERROR\r\n+COPS: 0,0,\"operator\"\r\nOK\r\nERROR\r\nERROR\r\n"))
using (var requests = new MemoryStream())
{
    var technology = new PhoneSignal.RadioQuery([]);
    if (await technology.ReadAsync(wire, requests, CancellationToken.None) != null)
        throw new Exception("A name-only HFP response is not a measured technology.");
}
try { await RunAtQuery("AT+CIND?", "\r\nERROR\r\n"); throw new Exception("Required AT+CIND? error was ignored."); }
catch (InvalidDataException) { }
using (var probeSignal = new PhoneSignal(0))
{
    var t0 = DateTimeOffset.UtcNow;
    if (!probeSignal.RecordCellular(4, t0.AddSeconds(-15)) ||
        probeSignal.RecordCellular(null, t0) || probeSignal.Snapshot().Bars != 4 ||
        !probeSignal.RecordCellular(0, t0) || probeSignal.Snapshot(-49).Bars != 0)
        throw new Exception("A missing poll must not erase a fresh reading or mask a reported zero.");
    probeSignal.RecordCellular(3, t0.AddSeconds(-30));
    probeSignal.RecordCellular(null, t0);
    if (probeSignal.Snapshot().Bars != null || probeSignal.Snapshot(-62).Bars != 4)
        throw new Exception("An invalid poll extended a stale reading or suppressed Wi-Fi Direct.");
    if (!probeSignal.RecordCellular(5, t0) ||
        probeSignal.RecordCellular(5, t0.AddSeconds(15)) ||
        !probeSignal.RecordCellular(5, t0.AddSeconds(41)))
        throw new Exception("Cellular freshness change notification failed.");
}

var measured = new SignalReading(4, -72, "5G");
var frames = Enumerable.Range(0, 8)
    .Select(i => SignalFrame.ForSession(false, false, "phone", measured, i, true)).ToArray();
if (!frames.Select(x => x.Bars).SequenceEqual(new int?[] {0,1,2,3,4,5,5,0}) ||
    frames.Any(x => x.ShowOnTaskbar || x.Radio is not null || !x.Connecting) ||
    SignalFrame.ForSession(false, false, null, measured, 4, false).Bars.HasValue ||
    SignalFrame.ForSession(true, true, "phone", measured, 1, true) != default ||
    SignalFrame.ForSession(true, false, "phone", measured, 5, true) is not
        { Bars: 3, Radio: "5G", ShowOnTaskbar: true, Connecting: false, Connected: true } ||
    new[] {"wifi","mixed","other",null}.Any(n => SignalFrame.ForSession(true, false, n, measured, 0, true).ShowOnTaskbar))
    throw new Exception("Animation, cancellation or actual network selection failed.");
Console.WriteLine("Passed: connecting animation and verified route indicator.");

var activityTracker = new MobileTraffic();
var stamp = DateTimeOffset.UtcNow;
Traffic Sample(int second, int up, int down, int delay = 0) =>
    activityTracker.Observe(System.Text.Json.JsonSerializer.SerializeToElement(new
    {
        timeUtc = stamp.AddSeconds(second), nat = new { Outbound = up, Inbound = down }
    }), stamp.AddSeconds(second + delay));
if (Sample(0, 5, 10) != Traffic.None || Sample(1, 6, 10) != Traffic.Upload ||
    Sample(1, 6, 10) != Traffic.Upload || Sample(2, 6, 11) != Traffic.Download ||
    Sample(3, 7, 12) != (Traffic.Upload | Traffic.Download) || Sample(4, 7, 12) != Traffic.None ||
    Sample(5, 0, 20) != Traffic.None || Sample(6, 2, 22, 3) != Traffic.None ||
    Sample(10, 50, 52) != Traffic.None || activityTracker.Observe(null, stamp) != Traffic.None ||
    Sample(11, 51, 53) != Traffic.None)
    throw new Exception("Traffic markers used duplicate, reset, stale or missing counters.");
Traffic Bytes(int milliseconds, int up, int down)
{
    var time = stamp.AddMilliseconds(milliseconds);
    var status = JsonSerializer.SerializeToElement(new { timeUtc = time,
        nat = new { Outbound = milliseconds, Inbound = milliseconds, OutboundPayloadBytes = up, InboundPayloadBytes = down } });
    return activityTracker.Observe(status, time);
}
activityTracker.Reset();
if (Bytes(0, 0, 0) != Traffic.None || Bytes(320, 0, 128) != Traffic.None ||
    activityTracker.RefreshIn(stamp.AddMilliseconds(320)) != 680 || activityTracker.RefreshIn(stamp.AddMilliseconds(999)) != 16 ||
    Bytes(999, 0, 128) != Traffic.None || Bytes(1000, 0, 128) != Traffic.Download ||
    Bytes(1320, 256, 128) != Traffic.Download || Bytes(2000, 256, 128) != Traffic.Upload ||
    Bytes(2320, 257, 128) != Traffic.Upload || Bytes(2640, 257, 129) != Traffic.Upload ||
    Bytes(3000, 257, 129) != (Traffic.Upload | Traffic.Download) || Bytes(4000, 257, 129) != Traffic.None ||
    Bytes(4320, 512, 129) != Traffic.None || activityTracker.Observe(null, stamp.AddMilliseconds(4500)) != Traffic.None ||
    Bytes(5000, 513, 130) != Traffic.None)
    throw new Exception("Activity must aggregate independent payload directions once a second and clear on route loss.");
if (LinkUsage.Read(JsonSerializer.SerializeToElement(new { nat = new { Outbound = 22, Inbound = 48 } })) != null ||
    LinkUsage.Read(JsonSerializer.SerializeToElement(new { nat = new { OutboundPayloadBytes = -3, InboundPayloadBytes = 100 } })) != null ||
    new LinkUsage(512, 512).Total != "1 KB" || new LinkUsage(long.MaxValue, long.MaxValue).Total != "16 EB")
    throw new Exception("Invalid, unavailable or large traffic counts handled incorrectly.");
Console.WriteLine("Passed: mobile activity direction, idle, expiry, reset and totals.");

using var listener = new TcpListener(IPAddress.Loopback, 0);
listener.Start();
using var client = new TcpClient();
await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint);
using var remote = await listener.AcceptTcpClientAsync();
// Give the frame reader sole ownership of a real Winsock stream.
Socket local = client.Client;
local.Blocking = false;
var handle = new BluetoothSocketHandle(local.SafeHandle.DangerousGetHandle());
local.SafeHandle.SetHandleAsInvalid();
using var transport = new WindowsRfcommTransport(handle);
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
var read = transport.ReadSessionFrameAsync(TimeSpan.FromMilliseconds(150), timeout.Token);
await Task.Delay(450);
if (read.IsCompleted) throw new Exception("An idle session was closed.");
byte[] packet = SoftBusFrames.Encode(new(14,2,0,[27]));
await remote.GetStream().WriteAsync(packet);
if ((await read).Payload.Single() != 27) throw new Exception("A frame after idle was lost.");
read = transport.ReadSessionFrameAsync(TimeSpan.FromMilliseconds(150), timeout.Token);
await remote.GetStream().WriteAsync(packet.AsMemory(0,1));
try { await read; throw new Exception("An incomplete frame did not time out."); }
catch (TimeoutException) { }
Console.WriteLine("Passed: idle/resume, incomplete-frame timeout, handset indicator selection and two-source bars.");

string cacheDir = Directory.CreateTempSubdirectory("CommShare-rfcomm-").FullName;
try
{
    const ulong addr1 = 0xAABBCCDDEEFFUL, addr2 = 0x112233445566UL;
    RfcommChannelCache.Write(cacheDir, addr1, 7);
    if (RfcommChannelCache.TryRead(cacheDir, addr1) != 7 || RfcommChannelCache.TryRead(cacheDir, addr2) != 0)
        throw new Exception("RFCOMM channel cache lookup or address isolation failed.");
    string cacheText = File.ReadAllText(RfcommChannelCache.CachePath(cacheDir));
    if (cacheText.Contains("AABBCCDDEEFF", StringComparison.OrdinalIgnoreCase))
        throw new Exception("RFCOMM channel cache leaked plaintext MAC address.");
    RfcommChannelCache.Clear(cacheDir);
    if (RfcommChannelCache.TryRead(cacheDir, addr1) != 0)
        throw new Exception("RFCOMM channel cache clear failed.");
    if (!RfcommChannelCache.CanRetryWithSdp(new Dictionary<string, object?> { ["authenticated"] = false, ["outcome"] = "AuthenticationDeadline" }) ||
        RfcommChannelCache.CanRetryWithSdp(new Dictionary<string, object?> { ["authenticated"] = false, ["outcome"] = "PhoneRejectedReauthentication" }))
        throw new Exception("RFCOMM SDP retry classification failed.");
}
finally
{
    foreach (var file in Directory.EnumerateFiles(cacheDir)) File.Delete(file);
    Directory.Delete(cacheDir);
}

await OfflineChecks.RunAsync();
var autoPolicy = new AutoConnectPolicy(AutoConnectMode.Off);
if (autoPolicy.CanAutoConnect(true, true, false, 1000, waking: true))
    throw new Exception("Disabled auto-connect must stay off when waking.");
autoPolicy.SetMode(AutoConnectMode.Offline);
if (!autoPolicy.CanAutoConnect(true, true, false, 1000) ||
    autoPolicy.CanAutoConnect(false, true, false, 1000) ||
    autoPolicy.CanAutoConnect(true, false, false, 1000) ||
    autoPolicy.CanAutoConnect(true, true, true, 1000))
    throw new Exception("Offline auto-connect precondition check failed.");
autoPolicy.RecordManualStop();
if (autoPolicy.CanAutoConnect(true, true, false, 100000, waking: true))
    throw new Exception("Manual stop must suppress auto-connect.");
autoPolicy.RecordManualStart();
if (!autoPolicy.CanAutoConnect(true, true, false, 100000))
    throw new Exception("Manual start must re-enable auto-connect.");
autoPolicy.RecordAttempt(100000);
autoPolicy.RecordSessionEnd("other", needsPairing: false, cancelled: false, nowMs: 100500);
if (autoPolicy.CanAutoConnect(true, true, false, 110000) ||
    autoPolicy.CanAutoConnect(true, true, false, 110000, waking: true) ||
    !autoPolicy.CanAutoConnect(true, true, false, 116000, waking: true) ||
    !autoPolicy.CanAutoConnect(true, true, false, 121000))
    throw new Exception("Transient backoff or wake override timing failed.");
autoPolicy.RecordManualStart();
autoPolicy.RecordAttempt(900000);
autoPolicy.RecordConnected();
if (!autoPolicy.CanAutoConnect(true, true, false, 900001))
    throw new Exception("Successful connection must clear transient suppression.");

string contentionDir = Directory.CreateTempSubdirectory("CommShare-writejson-").FullName;
try
{
    string jsonPath = Path.Combine(contentionDir, "state.json");
    ProductStorage.WriteJson(jsonPath, new { seq = 0 });
    using var readerStop = new CancellationTokenSource();
    var readerTask = Task.Run(() =>
    {
        while (!readerStop.IsCancellationRequested)
        {
            _ = ProductStorage.ReadJson(jsonPath);
            Thread.SpinWait(50);
        }
    });
    try
    {
        for (int i = 1; i <= 40; i++)
            ProductStorage.WriteJson(jsonPath, new { seq = i });
    }
    finally
    {
        readerStop.Cancel();
        await readerTask;
    }
    var finalElem = ProductStorage.ReadJson(jsonPath) ?? throw new Exception("Final state.json unreadable.");
    if (finalElem.GetProperty("seq").GetInt32() != 40)
        throw new Exception("ProductStorage.WriteJson lost final update under reader contention.");
    if (Directory.GetFiles(contentionDir, "*.tmp").Length != 0)
        throw new Exception("ProductStorage.WriteJson left temporary files behind.");
}
finally
{
    Directory.Delete(contentionDir, recursive: true);
}
Console.WriteLine("Passed: RFCOMM cache isolation, auto-connect guard policy, and atomic WriteJson contention.");

// Return only bytes sent in response to the current request.
internal sealed class PhoneReplies(string frames) : MemoryStream(System.Text.Encoding.ASCII.GetBytes(frames))
{
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        => base.ReadAsync(buffer[..1], cancellationToken);
}
