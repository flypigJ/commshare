using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using HwCommShare.Independent;
using HwCommShare.RawIp;

if (args is ["--device-info"])
{
    Console.WriteLine(JsonSerializer.Serialize(WindowsDeviceInfo.Read(), new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    }));
    return 0;
}

if (args is ["--prepared", var grant, var parent] && Guid.TryParseExact(grant, "N", out var ticket) && int.TryParse(parent, out int ownerPid))
    return await PreparedEngine.RunAsync(ticket, ownerPid, RunAsync);

if (args is ["--share-session", var sessionId] && Guid.TryParseExact(sessionId, "N", out Guid session))
    return await ProductShareSession.RunAsync(session, RunAsync);
return await RunAsync(args, CancellationToken.None);

static async Task<int> RunAsync(string[] args, CancellationToken sessionCancellation)
{
if(args.Length==3&&args[0]=="--station-address-helper")return await PrivilegedStationAddressBroker.RunHelperAsync(args[1],int.Parse(args[2],CultureInfo.InvariantCulture));
if(args.Length==2&&args[0]=="--inspect-wlan-permission")
{
    var access=new Dictionary<string,object?>{["timeUtc"]=DateTimeOffset.UtcNow,["permissionRequested"]=false,["networkChanged"]=false};
    foreach(string name in new[]{"wiFiControl","location"})
    {
        try{access[name]=Windows.Security.Authorization.AppCapabilityAccess.AppCapability.Create(name).CheckAccess().ToString();}
        catch(Exception error){access[name]=new{type=error.GetType().Name,hresult=error.HResult};}
    }
    File.WriteAllText(Path.GetFullPath(args[1]),JsonSerializer.Serialize(access,new JsonSerializerOptions{WriteIndented=true}));Console.WriteLine(JsonSerializer.Serialize(access));return 0;
}
if(args.Length==2&&args[0]=="--inspect-wlan-profile")
{
    var observation=new Dictionary<string,object?>{["timeUtc"]=DateTimeOffset.UtcNow,["networkChanged"]=false};
    try
    {
        var nic=System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces().Where(x=>x.NetworkInterfaceType==System.Net.NetworkInformation.NetworkInterfaceType.Wireless80211&&x.OperationalStatus==System.Net.NetworkInformation.OperationalStatus.Up).Select(nic=>new{nic,channel=NativeWlanReadOnly.Channel(nic.Id)}).Single(x=>x.channel.Error==0&&x.channel.Value>0).nic;
        observation["allowedProfile"]=WlanStationLease.InspectAllowedProfile(Guid.Parse(nic.Id));
    }
    catch(Exception error){observation["error"]=new{type=error.GetType().Name,hresult=error.HResult};}
    File.WriteAllText(Path.GetFullPath(args[1]),JsonSerializer.Serialize(observation,new JsonSerializerOptions{WriteIndented=true}));Console.WriteLine(JsonSerializer.Serialize(observation));return observation.ContainsKey("error")?3:0;
}
if(args.Length==3&&args[0]=="--inspect-wlan-current")
{
    var nic=System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces().Where(x=>x.NetworkInterfaceType==System.Net.NetworkInformation.NetworkInterfaceType.Wireless80211&&x.OperationalStatus==System.Net.NetworkInformation.OperationalStatus.Up).Select(nic=>new{nic,channel=NativeWlanReadOnly.Channel(nic.Id)}).Single(x=>x.channel.Error==0&&x.channel.Value>0).nic;
    var current=WlanStationLease.InspectCurrent(Guid.Parse(nic.Id),phase=>File.AppendAllText(args[2],JsonSerializer.Serialize(new{timeUtc=DateTimeOffset.UtcNow,phase})+Environment.NewLine));File.WriteAllText(args[1],JsonSerializer.Serialize(current));Console.WriteLine(JsonSerializer.Serialize(current));return 0;
}
if(args.Length>0&&args[0]=="--probe-peer-go")return await PeerGoProbe.RunAsync(args[1..]);
if(args.SequenceEqual(new[]{"--peer-go-self-test"})){Console.WriteLine(JsonSerializer.Serialize(new{passed=true,checks=PeerGoProbe.SelfTest()+WlanStationLease.SelfTest()+StationAddressLease.SelfTest(),radioActivated=false}));return 0;}

if(args.Length==2&&args[0]=="--inspect-owned-go-source")
{
    var inspection=new Dictionary<string,object?>();OwnedWifiDirectGroup? owned=null;
    try{using var ct=new CancellationTokenSource(TimeSpan.FromSeconds(20));owned=await OwnedWifiDirectGroup.CreateAsync(ct.Token);await owned.StartAsync(ct.Token);await Task.Delay(2000,ct.Token);var live=owned.GetPrivateConfiguration();var assigned=AssignedP2pSource.FromCurrentInterface(Guid.Parse(live.InterfaceId),live.Address);inspection["sourcePolicy"]=OwnedP2pInternetLease.InspectSourcePolicy(assigned);}
    catch(Exception e){inspection["error"]=new{type=e.GetType().Name,method=e.TargetSite?.Name};}
    finally{if(owned is not null){await owned.DisposeAsync();inspection["ownedGoStopped"]=owned.StopConfirmed;}File.WriteAllText(Path.GetFullPath(args[1]),JsonSerializer.Serialize(inspection));}
    Console.WriteLine(JsonSerializer.Serialize(inspection));return inspection.ContainsKey("sourcePolicy")?0:3;
}

if(args.Length==3&&args[0]=="--route-helper")
    return await PrivilegedP2pRouteBroker.RunHelperAsync(args[1],int.Parse(args[2],CultureInfo.InvariantCulture));

if(args.SequenceEqual(new[]{"--self-test"}))
{
    byte[] test=WifiDirectGoCodec.Connect("DIRECT-test","synthetic-password","FA:CF:52:AA:BB:CC","BA:57:34:AA:BB:CC",IPAddress.Parse("192.0.2.1"),5220,32123);
    using var doc=JsonDocument.Parse(test);
    if(doc.RootElement.GetProperty("KEY_MAC").GetString()!="fa:cf:52:aa:bb:cc" || doc.RootElement.GetProperty("KEY_GO_PORT").GetInt32()!=32123)
        throw new Exception("Link probe codec smoke test failed.");
    int comChecks = SharingFirewall.SelfTest();
    Console.WriteLine($"{{\"passed\":true,\"checks\":{2 + comChecks},\"radioActivated\":false,\"liveAuthenticationProven\":false}}");return 0;
}
var options=new Dictionary<string,string>(StringComparer.Ordinal);
for (int i = 0; i < args.Length; i += 2)
{
    if (i + 1 >= args.Length || args[i] is not (
        "--capture-private" or "--connectivity-check" or "--connectivity-host" or "--default-internet" or
        "--exclusive-default-test" or "--fast-link" or "--host-route" or "--internet-sharing" or
        "--internet-status" or "--internet-stop-file" or "--network" or "--output" or
        "--p2p-profile" or "--phone-route" or "--privileged-routes" or "--progress" or
        "--raw-p2p-probe" or "--raw-tcp-probe" or "--seconds" or
        "--start-tick" or "--state" or "--target-file" or "--wintun-dll" or
        "--wintun-dns-probe" or "--wintun-multiflow-probe" or "--wintun-tcp-probe") ||
        !options.TryAdd(args[i][2..], args[i+1]))
        throw new ArgumentException("Expected supported, unique --option value pairs.");
}
if(!options.TryGetValue("state",out string? state)||!options.TryGetValue("target-file",out string? target)||!options.TryGetValue("output",out string? output))throw new ArgumentException("Required: --state EXISTING --target-file VERIFIED_BT --output REPORT");
output=Path.GetFullPath(output);Directory.CreateDirectory(Path.GetDirectoryName(output)!);
var report=new Dictionary<string,object?>{["timeUtc"]=DateTimeOffset.UtcNow,["fullCommunicationSharingReady"]=false};
PrivilegedP2pRouteBroker? routeBroker=null;TcpListener? boundAuth=null,boundBusiness=null;
OwnedWifiDirectGroup? group=null;IndependentBinding? binding=null;bool success=false;bool directSuccess=false;bool combinedSuccess=false;bool networkConfigObserved=false;int tcpUserSessions=0;bool peerRouteAccepted=false,hostRouteApplied=false,requiresAdministrator=false;int? hostRouteError=null;bool connectivityVerified=false,defaultPromoted=false,defaultConnectivityVerified=false;
bool requestNetwork=options.GetValueOrDefault("network","false")=="true";
bool configurePhoneRoute=options.GetValueOrDefault("phone-route","false")=="true";
bool configureHostRoute=options.GetValueOrDefault("host-route","false")=="true";
bool checkConnectivity=options.GetValueOrDefault("connectivity-check","false")=="true";string connectivityHost=options.GetValueOrDefault("connectivity-host","www.baidu.com");
bool rawProbe=options.GetValueOrDefault("raw-p2p-probe","false")=="true",rawProbePassed=false;
bool wintunProbe=options.GetValueOrDefault("wintun-dns-probe","false")=="true",wintunProbePassed=false;
bool rawTcpProbe=options.GetValueOrDefault("raw-tcp-probe","false")=="true";
bool wintunTcpProbe=options.GetValueOrDefault("wintun-tcp-probe","false")=="true",wintunTcpProbePassed=false;
bool wintunMultiFlow=options.GetValueOrDefault("wintun-multiflow-probe","false")=="true",wintunMultiFlowPassed=false;
bool internetSharing=options.GetValueOrDefault("internet-sharing","false")=="true",internetSharingStarted=false,internetSharingCompleted=false;
bool fastLink=options.GetValueOrDefault("fast-link","false")=="true";
bool internetReady = false, internetStopRequested = false;
SharingEnd sharingEnd = SharingEnd.Normal;
if(internetSharing&&((!fastLink&&(!rawProbe||!rawTcpProbe))||!options.ContainsKey("wintun-dll")||!options.ContainsKey("internet-status")||!options.ContainsKey("internet-stop-file")))throw new ArgumentException("Internet sharing requires fast-link or raw transport checks, Wintun and explicit status/stop paths.");
if(wintunMultiFlow&&(!rawProbe||!rawTcpProbe||!options.ContainsKey("wintun-dll")))throw new ArgumentException("Multi-flow trial requires verified raw TCP and an explicit Wintun DLL.");
if(wintunTcpProbe&&(!rawProbe||!rawTcpProbe||!options.ContainsKey("wintun-dll")))throw new ArgumentException("Controlled Wintun TCP probe requires raw TCP verification and a verified Wintun DLL.");
if(rawTcpProbe&&!rawProbe)throw new ArgumentException("Raw TCP probe requires a verified raw P2P probe first.");
if(wintunProbe&&(!rawProbe||!options.ContainsKey("wintun-dll")))throw new ArgumentException("Controlled Wintun probe requires raw-p2p-probe and an explicit verified wintun-dll.");
if((rawProbe||(internetSharing&&fastLink))&&(!requestNetwork||!configurePhoneRoute||configureHostRoute||options.GetValueOrDefault("privileged-routes","false")=="true"||options.GetValueOrDefault("default-internet","false")=="true"))
    throw new ArgumentException("Raw P2P probe requires network=true, phone-route=true, and no privileged, host or default route changes.");
bool defaultInternet=options.GetValueOrDefault("default-internet","false")=="true";bool exclusiveTest=options.GetValueOrDefault("exclusive-default-test","false")=="true";
if(exclusiveTest&&!defaultInternet)throw new ArgumentException("Exclusive test requires validated default promotion.");
if(defaultInternet&&(!checkConnectivity||options.GetValueOrDefault("privileged-routes","false")!="true"))throw new ArgumentException("System IPv4 promotion requires explicit privileged routing and a source-bound connectivity check first.");
if(checkConnectivity&&!configureHostRoute)throw new ArgumentException("Connectivity checks require scoped host routes.");
if(configureHostRoute&&!configurePhoneRoute)throw new ArgumentException("Host validation routes require the normal peer route request first.");
int seconds=int.Parse(options.GetValueOrDefault("seconds","20"),CultureInfo.InvariantCulture);if(seconds<5||seconds>(internetSharing?86400:180))throw new ArgumentException("Runtime must be bounded: diagnostics 5..180 seconds; Internet sharing 5..86400 seconds.");
using var cancel=CancellationTokenSource.CreateLinkedTokenSource(sessionCancellation);
ConsoleCancelEventHandler cancelHandler = (_, e) => { e.Cancel = true; cancel.Cancel(); };
Console.CancelKeyPress += cancelHandler;
Task<WindowsRfcommTransport>? pendingBluetooth = null;
Task<WintunAdapter>? preparedAdapter = null;
Task<NpcapSession>? preparedCapture = null;
bool preparedCaptureConsumed = false;
Task<LocalP2pServiceProfile?>? preparingServices = null;
SharingFirewall? firewall = null;
bool firewallFailed = false;
long startTick = options.TryGetValue("start-tick", out var tickText) ? long.Parse(tickText, CultureInfo.InvariantCulture) : Environment.TickCount64;
var startupStages = new Dictionary<string, long>();
void Progress(string stage)
{
    if (options.TryGetValue("progress", out string? path))
    {
        lock (startupStages)
        {
            startupStages[stage] = Environment.TickCount64 - startTick;
            ProductStorage.WriteJson(path, new { stage, elapsedMs = startupStages });
        }
    }
}
try
{
    if(rawProbe || (internetSharing && fastLink)){report["rawProbeDependency"]="Npcap";NpcapSession.RequireInstalled();}
    if(wintunProbe||wintunTcpProbe||wintunMultiFlow||internetSharing)
    {
        using var currentIdentity=System.Security.Principal.WindowsIdentity.GetCurrent();
        if(!new System.Security.Principal.WindowsPrincipal(currentIdentity).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator))
            throw new System.ComponentModel.Win32Exception(740,"The temporary Wintun adapter requires normal Windows administrator authorization.");
        if(!File.Exists(options["wintun-dll"]))throw new FileNotFoundException("Verified Wintun DLL not found.");
    }
    if(options.GetValueOrDefault("privileged-routes","false")=="true")
    {
        Console.WriteLine("{\"stage\":\"waiting-for-windows-administrator\",\"phoneStarted\":false}");
        routeBroker=await PrivilegedP2pRouteBroker.StartAsync(Environment.ProcessPath!,System.Reflection.Assembly.GetEntryAssembly()!.Location,cancel.Token);
        Console.WriteLine("{\"stage\":\"restricted-route-helper-ready\"}");
    }
    cancel.CancelAfter(TimeSpan.FromSeconds(seconds+50));
    LocalIdentity identity;
    try
    {
        identity = new IndependentIdentityStore(state).ReadIdentity();
        binding = new IndependentBindingStore(state).Read();
        if (identity.DeviceId != binding.OwnDeviceId) throw new InvalidDataException("Binding identity mismatch.");
    }
    catch (Exception error) when (error is CryptographicException or InvalidDataException or FileNotFoundException)
    {
        report["failureStage"] = "local-binding";
        throw;
    }
    string bt=File.ReadAllText(target).Trim();if(bt.Length!=17||!ulong.TryParse(bt.Replace(":",""),NumberStyles.HexNumber,CultureInfo.InvariantCulture,out ulong address))throw new ArgumentException("Invalid existing Bluetooth target.");
    uint cachedChannel = internetSharing ? RfcommChannelCache.TryRead(state, address) : 0;
    async Task<WindowsRfcommTransport> ConnectPhoneAsync(uint preferredChannel)
    {
        Progress("bluetooth");
        try { return await WindowsRfcommTransport.ConnectAsync(address, SoftBusFrames.ServiceId, TimeSpan.FromSeconds(15), cancel.Token, preferredChannel); }
        catch (Exception error) when (internetSharing && (error is TimeoutException or SocketException {
            SocketErrorCode: SocketError.TimedOut or SocketError.HostDown or SocketError.HostUnreachable }))
        {
            Progress("bluetooth-retry");
            await Task.Delay(1500, cancel.Token);
            return await WindowsRfcommTransport.ConnectAsync(address, SoftBusFrames.ServiceId, TimeSpan.FromSeconds(15), cancel.Token, preferredChannel: 0);
        }
    }
    if (internetSharing) pendingBluetooth = ConnectPhoneAsync(cachedChannel);

    Task<WintunAdapter> PrepareAdapterAsync() =>
        Task.Run(async () =>
        {
            string? adapterName = null;
            string namePath = Path.Combine(state, "phone-name.txt");
            try
            {
                if (File.Exists(namePath))
                {
                    string cached = File.ReadAllText(namePath).Trim();
                    if (cached.Length > 0) adapterName = cached;
                }
            }
            catch { }
            if (adapterName is null)
            {
                try
                {
                    using var nameLimit = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
                    using var btDev = await Windows.Devices.Bluetooth.BluetoothDevice.FromBluetoothAddressAsync(address).AsTask(nameLimit.Token);
                    if (!string.IsNullOrWhiteSpace(btDev?.Name))
                    {
                        adapterName = btDev.Name.Trim();
                        try { File.WriteAllText(namePath, adapterName); } catch { }
                    }
                }
                catch { }
            }
            var adapter = WintunAdapter.Prepare(options["wintun-dll"], internet: true, adapterName: adapterName);
            lock (startupStages) startupStages["adapter-prepared"] = Environment.TickCount64 - startTick;
            return adapter;
        }, cancel.Token);

    try
    {
        group = await OwnedWifiDirectGroup.CreateAsync(cancel.Token, allowLegacyEndpoint: true,
            waiting: internetSharing ? () => Progress("direct-wait") : null);
    }
    catch (Exception error)
    {
        report["failureStage"] = error is OwnedWifiDirectGroup.BusyException ? "direct-busy" : "direct-setup";
        throw;
    }
    if(options.TryGetValue("capture-private",out var privateDirectory))
    {
        Directory.CreateDirectory(privateDirectory);
        group.PrivateConnectionDiagnostic=value=>File.WriteAllText(Path.Combine(privateDirectory,"wfd-request-"+Guid.NewGuid().ToString("N")+"-private.json"),JsonSerializer.Serialize(value));
    }
    OwnedWifiDirectGroup.PrivateConfiguration? direct = null;
    async Task<LocalP2pServiceProfile?> PrepareDirectAsync()
    {
        await group.StartAsync(cancel.Token);
        direct = await group.WaitForConfigurationAsync(cancel.Token);
        lock (startupStages) startupStages["direct-address"] = Environment.TickCount64 - startTick;
        if (internetSharing && fastLink)
        {
            Guid goId = Guid.Parse(direct.InterfaceId);
            preparedCapture = Task.Run(() =>
            {
                var session = NpcapSession.Open(goId, "arp", skipDeviceEnumeration: true);
                lock (startupStages) startupStages["capture-ready"] = Environment.TickCount64 - startTick;
                return session;
            }, cancel.Token);
        }
        if (internetSharing)
        {
            try { firewall = SharingFirewall.Open(direct.Address, Guid.Parse(direct.InterfaceId)); }
            catch { firewallFailed = true; throw; }
        }
        boundAuth = new TcpListener(direct.Address, firewall?.AuthPort ?? 0);
        boundAuth.Start(1);
        boundBusiness = new TcpListener(direct.Address, firewall?.BusinessPort ?? 0);
        boundBusiness.Start(4);
        lock (startupStages) startupStages["direct-ready"] = Environment.TickCount64 - startTick;
        // Avoid installing two adapters at once. Prepare the tunnel while
        // the phone joins, before any default route can be set.
        if (internetSharing) preparedAdapter = PrepareAdapterAsync();
        return options.GetValueOrDefault("p2p-profile","false") == "true"
            ? LocalP2pServiceProfile.FromBoundListeners(boundAuth, boundBusiness, direct.Mac) : null;
    }
    preparingServices = PrepareDirectAsync();
    if (pendingBluetooth is null || await Task.WhenAny(preparingServices, pendingBluetooth) == preparingServices)
        await preparingServices;
    WindowsRfcommTransport br = await (pendingBluetooth ?? ConnectPhoneAsync(0));
    pendingBluetooth = null;
    using var activeBr = br;
    Progress("authentication");
    async Task<object> RunAuthenticatedContinuation(AuthenticatedSessionContext context, CancellationToken token)
    {
        var p2pServices = preparingServices is not null ? await preparingServices : null;
        var config = direct!;
        var join = new PhoneJoin();
        bool joinTimedOut = false;
        report["goStarted"] = true;
        report["actualChannel"] = config.Channel;
        report["p2pServices"] = p2pServices?.Metadata();
        var events=new ConcurrentQueue<object>();void Record(object value){events.Enqueue(value);while(events.Count>128)events.TryDequeue(out _);}using var life=CancellationTokenSource.CreateLinkedTokenSource(token);life.CancelAfter(TimeSpan.FromSeconds(seconds+30));
        var linkControl = new BrP2pControl(context.Transport, context.Key, context.AuthSequence);
        int queries = 0;
        bool sent=false,disconnected=false;WifiDirectNegotiation.InterfaceInfo? peer=null;
        var listener=boundAuth!;
        int port=((IPEndPoint)listener.LocalEndpoint).Port;
        var businessListener=boundBusiness!;
        int userPackets=0;
        Task<TcpClient>? accept=null;TcpClient? client=null;Task<P2pTcpAuthResult>? auth=null;Task<ConnectionFrame>? read=null;P2pTcpAuthResult? tcpResult=null;
        DateTimeOffset? retry=context.ReferenceRetryAt;
        using var inbox=new BrSessionInbox(context.Transport);
        async Task QueryInterface()
        {
            await linkControl.QueryInterfaceAsync(life.Token);
            Record(new { kind = "P2pInterfaceQuerySent", command = 30, attempt = ++queries });
        }
        try
        {
            Progress("interface-exchange");
            Record(new{kind="ActualGoTcpListenerBound",port,addressBoundToOwnedGo=true});
            await QueryInterface();
            var queryWindow = internetSharing ? new InterfaceQuery(life.Token) : null;
            while(!life.IsCancellationRequested)
            {
                life.Token.ThrowIfCancellationRequested();
                read ??= internetSharing
                    ? context.Transport.ReadSessionFrameAsync(TimeSpan.FromSeconds(12), life.Token)
                    : context.Transport.ReadFrameAsync(TimeSpan.FromSeconds(55), life.Token);
                if(accept is not null && accept.IsCompleted && client is null)
                {
                    client=await accept;Progress("data-channel");client.NoDelay=true;Record(new{kind="PeerTcpConnected"});
                    using var windowsUser=System.Security.Principal.WindowsIdentity.GetCurrent();
                    int uid=int.Parse(windowsUser.User!.Value.Split('-')[^1],CultureInfo.InvariantCulture);
                    var shared=new PairedSharingSession(context,inbox,businessListener,uid,requestNetwork,async(session,network,ct)=>
                    {
                        Record(new{kind="UserApplicationObserved",transport=session.Transport.ToString(),session.Mtu});OwnedP2pRouteLease? routeLease=null;
                        async Task ConfigureNetwork()
                        {
                            var configuration = await network.WaitForConfigurationAsync(ct);
                            if(options.TryGetValue("capture-private",out var privateDirectory))
                            {Directory.CreateDirectory(privateDirectory);File.WriteAllText(Path.Combine(privateDirectory,"network-configuration-private.json"),JsonSerializer.Serialize(configuration));}
                            if(configurePhoneRoute)
                            {
                                if(configuration?.ConfigurationCandidate!=true)throw new InvalidOperationException("No validated active cellular context.");
                                var source=AssignedP2pSource.FromCurrentInterface(Guid.Parse(config.InterfaceId),config.Address);
                                Progress("phone-route");
                                var reply=await network.ConfigurePeerRouteAsync(source,ct);peerRouteAccepted=reply.Accepted;
                                Record(new{kind="PhoneRouteReply",reply.CallbackArgument,reply.Result,reply.Accepted});
                                if(!reply.Accepted)throw new IOException("Phone rejected the actual assigned client source route.");
                                if (internetSharing && fastLink && !rawProbe)
                                {
                                    string probeStage = "fast-link";
                                    NpcapSession? capture = null;
                                    try
                                    {
                                        var dns = IPAddress.Parse(configuration.Dnses.Replace(',', ' ').Split(' ', StringSplitOptions.RemoveEmptyEntries)[0]);
                                        Progress("verify-link");
                                        if (preparedCapture is not null)
                                        {
                                            capture = await preparedCapture;
                                            preparedCaptureConsumed = true;
                                        }
                                        else
                                        {
                                            capture = NpcapSession.Open(source.InterfaceId, "arp", skipDeviceEnumeration: true);
                                        }
                                        var verifiedLink = await RawP2pProbe.VerifyArpFastAsync(
                                            capture, source.InterfaceId, source.Address, ((IPEndPoint)client.Client.RemoteEndPoint!).Address, dns,
                                            () => group.Started && !group.StopConfirmed && group.Status == "Started" && network.Configuration?.ConfigurationCandidate == true,
                                            ct, progress => Record(new { kind = "FastLinkProgress", progress }),
                                            knownOwnMacText: config.Mac);
                                        rawProbePassed = true;
                                        report["fastLinkArpVerified"] = true;
                                        probeStage = "phone-internet";
                                        Progress("adapter");
                                        internetSharingStarted = true;
                                        var ownedCapture = capture;
                                        capture = null;
                                        var internet = await PhoneInternetSession.RunPreparedAsync(
                                            verifiedLink, preparedAdapter!, options["internet-status"], options["internet-stop-file"],
                                            ct, Record, NativeWlanReadOnly.WifiDirectRssi,
                                            () => { internetReady = true; Progress("ready"); _ = Task.Run(() => MemoryTrimmer.TrimWorkingSet(compactLoh: true)); },
                                            preparedCapture: ownedCapture, restrictedWifi: WifiConnectivity.IsRestricted);
                                        report["phoneInternetSession"] = internet;
                                        internetStopRequested = internet.StopRequested;
                                        internetSharingCompleted = internet.OwnedAdapterRemoved && internet.AllReservationsReleased;
                                        cancel.Cancel();
                                    }
                                    catch (Exception error)
                                    {
                                        capture?.Dispose();
                                        report[probeStage == "fast-link" ? "rawP2pProbeError" : "wintunProbeError"] = new { stage = probeStage, type = error.GetType().Name, detail = error.Message };
                                        throw;
                                    }
                                }
                                if(rawProbe)
                                {
                                    string probeStage="raw";
                                    try
                                    {
                                        var dns=IPAddress.Parse(configuration.Dnses.Replace(',',' ').Split(' ',StringSplitOptions.RemoveEmptyEntries)[0]);
                                        int rawFrameNumber=0;
                                        Progress("verify-dns");
                                        var raw=await RawP2pProbe.RunAsync(source.InterfaceId,source.Address,((IPEndPoint)client.Client.RemoteEndPoint!).Address,dns,connectivityHost,
                                            ()=>group.Started&&!group.StopConfirmed&&group.Status=="Started"&&network.Configuration?.ConfigurationCandidate==true,ct,
                                            progress=>Record(new{kind="RawP2pProbeProgress",progress}),
                                            (phase,frame)=>{if(options.TryGetValue("capture-private",out var frameDirectory)&&rawFrameNumber<40){Directory.CreateDirectory(frameDirectory);File.WriteAllBytes(Path.Combine(frameDirectory,$"raw-probe-{++rawFrameNumber:D3}-{phase}-private.bin"),frame);}});
                                        rawProbePassed=raw.RawTransportGatePassed;report["rawP2pProbe"]=raw;Record(new{kind="RawP2pProbeCompleted",raw});
                                        if(!rawProbePassed)throw new IOException("Raw P2P response did not satisfy the transport gate.");
                                        IPAddress? tcpDestination=null;
                                        if(rawTcpProbe)
                                        {
                                            byte[] payload=raw.DnsPayload??throw new IOException("Validated raw DNS answer is unavailable.");
                                            var answer=PhoneConnectivityProbe.ParseDns(payload,System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(payload));
                                            tcpDestination=answer.Addresses[0];
                                            Progress("verify-tcp");
                                            var rawTcp=await RawTcpProbe.RunAsync(raw.Link??throw new IOException("Verified raw link is unavailable."),tcpDestination,ct,Record,
                                                (phase,frame)=>{if(options.TryGetValue("capture-private",out var frameDirectory)&&rawFrameNumber<40)File.WriteAllBytes(Path.Combine(frameDirectory,$"raw-probe-{++rawFrameNumber:D3}-{phase}-private.bin"),frame);});
                                            report["rawTcpProbe"]=rawTcp;
                                            if((wintunTcpProbe||wintunMultiFlow||internetSharing)&&(!rawTcp.SynAckObserved||rawTcp.HostResetObserved))throw new IOException("Raw TCP ownership gate did not pass; do not run the native-stack TCP trial.");
                                        }
                                        if(wintunProbe)
                                        {
                                            probeStage="wintun-udp";
                                            var tunnel=await WintunDnsProbe.RunAsync(raw.Link??throw new IOException("Verified raw link is unavailable."),options["wintun-dll"],connectivityHost,ct,Record);
                                            report["wintunDnsProbe"]=tunnel;wintunProbePassed=tunnel.ControlledUdpPathPassed;
                                            if(!wintunProbePassed)throw new IOException("Controlled Wintun UDP path did not pass.");
                                        }
                                        if(wintunTcpProbe)
                                        {
                                            probeStage="wintun-tcp";
                                            var tcp=await WintunTcpProbe.RunAsync(raw.Link??throw new IOException("Verified raw link is unavailable."),tcpDestination??throw new IOException("Controlled TCP destination is unavailable."),connectivityHost,options["wintun-dll"],ct,Record);
                                            report["wintunTcpProbe"]=tcp;wintunTcpProbePassed=tcp.ControlledTcpPathPassed;
                                            if(!wintunTcpProbePassed)throw new IOException("Controlled Wintun TCP path did not pass.");
                                        }
                                        if(wintunMultiFlow)
                                        {
                                            probeStage="wintun-multiflow";
                                            var multiple=await WintunMultiFlowProbe.RunAsync(raw.Link??throw new IOException("Verified raw link is unavailable."),tcpDestination??throw new IOException("Controlled TCP destination is unavailable."),connectivityHost,options["wintun-dll"],ct,Record);
                                            report["wintunMultiFlowProbe"]=multiple;wintunMultiFlowPassed=multiple.ControlledMultiFlowPathPassed;
                                            if(!wintunMultiFlowPassed)throw new IOException("Controlled multi-flow path did not pass.");
                                        }
                                        if(internetSharing)
                                        {
                                            probeStage="phone-internet";Progress("adapter");internetSharingStarted=true;
                                            var internet=await PhoneInternetSession.RunPreparedAsync(raw.Link??throw new IOException("Verified raw link is unavailable."),preparedAdapter!,options["internet-status"],options["internet-stop-file"],ct,Record,NativeWlanReadOnly.WifiDirectRssi, () => { internetReady = true; Progress("ready"); _ = Task.Run(() => MemoryTrimmer.TrimWorkingSet(compactLoh: true)); }, restrictedWifi: WifiConnectivity.IsRestricted);
                                            report["phoneInternetSession"]=internet;
                                            internetStopRequested = internet.StopRequested;
                                            internetSharingCompleted=internet.OwnedAdapterRemoved&&internet.AllReservationsReleased;
                                            cancel.Cancel();
                                        }
                                    }
                                    catch(Exception error)
                                    {report[probeStage=="raw"?"rawP2pProbeError":"wintunProbeError"]=new{stage=probeStage,type=error.GetType().Name,detail=error.Message};throw;}
                                }
                                if(configureHostRoute)
                                {
                                    string dns=configuration.Dnses.Replace(',',' ').Split(' ',StringSplitOptions.RemoveEmptyEntries)[0];
                                    try
                                    {
                                        if(routeBroker is not null)await routeBroker.ApplyAsync(source,((IPEndPoint)client.Client.RemoteEndPoint!).Address,new[]{IPAddress.Parse(dns)},ct);
                                        else routeLease=OwnedP2pRouteLease.Create(source,((IPEndPoint)client.Client.RemoteEndPoint!).Address,new[]{IPAddress.Parse(dns)});
                                        hostRouteApplied=true;Record(new{kind="ScopedDnsHostRouteApplied",privilegedHelper=routeBroker is not null});
                                        if(checkConnectivity)
                                        {
                                            var answers=await PhoneConnectivityProbe.QueryAsync(source,((IPEndPoint)client.Client.RemoteEndPoint!).Address,IPAddress.Parse(dns),connectivityHost,ct);
                                            Record(new{kind="PhoneDnsProbeSucceeded",answerCount=answers.Addresses.Count});
                                            var destination=answers.Addresses[0];
                                            if(routeBroker is not null)await routeBroker.AddHostRouteAsync(destination,ct);else routeLease!.AddHostRoute(destination);
                                            Record(new{kind="ExplicitHostSourceSelection",decision=OwnedP2pRouteLease.InspectSourceSelection(source,((IPEndPoint)client.Client.RemoteEndPoint!).Address,destination)});
                                            var internet=await PhoneConnectivityProbe.CheckTlsAsync(source,((IPEndPoint)client.Client.RemoteEndPoint!).Address,destination,connectivityHost,ct);
                                            connectivityVerified=internet.CertificateAndHostnameValidated;Record(new{kind="PhoneTlsHttpProbe",internet.CertificateAndHostnameValidated,internet.HttpStatus,internet.Protocol});
                                            if(defaultInternet)
                                            {
                                                var dnsServers=configuration.Dnses.Replace(',',' ').Split(' ',StringSplitOptions.RemoveEmptyEntries).Select(IPAddress.Parse).Distinct().ToArray();
                                                await routeBroker!.PromoteIpv4Async(dnsServers,ct);defaultPromoted=true;Record(new{kind="SystemIpv4Promoted",dnsOnOwnedInterface=true,existingDefaultRoutesRetained=true});
                                                var second=answers.Addresses.FirstOrDefault(x=>!x.Equals(destination));string secondHost=connectivityHost;
                                                if(second is null){secondHost="www.microsoft.com";var alternative=await PhoneConnectivityProbe.QueryAsync(source,((IPEndPoint)client.Client.RemoteEndPoint!).Address,IPAddress.Parse(dns),secondHost,ct);second=alternative.Addresses.First(x=>!x.Equals(destination));}
                                                if(exclusiveTest){await routeBroker!.TestExclusiveDefaultAsync(second,ct);Record(new{kind="CompetingDefaultTemporarilyWithdrawn",safetyRestoreSeconds=20});}
                                                Record(new{kind="SourceSelectionDiagnostic",nativeSource=OwnedP2pInternetLease.InspectNativeSource(source),decision=OwnedP2pRouteLease.InspectSourceSelection(source,((IPEndPoint)client.Client.RemoteEndPoint!).Address,second)});
                                                PhoneConnectivityProbe.TlsResult general;
                                                try{general=await PhoneConnectivityProbe.CheckTlsAsync(source,((IPEndPoint)client.Client.RemoteEndPoint!).Address,second,secondHost,ct,unboundDefault:true);}
                                                catch(Exception original)when(original is SocketException or InvalidOperationException)
                                                {
                                                    try{var bound=await PhoneConnectivityProbe.CheckTlsAsync(source,((IPEndPoint)client.Client.RemoteEndPoint!).Address,second,secondHost,ct);Record(new{kind="DiagnosticBoundSecondEndpointWithoutHostRoute",bound.CertificateAndHostnameValidated,bound.HttpStatus,bound.Protocol});}
                                                    catch(Exception diagnostic){Record(new{kind="DiagnosticBoundSecondEndpointFailed",reason=diagnostic.GetType().Name,nativeError=diagnostic is SocketException se?(int?)se.NativeErrorCode:null});}
                                                    throw;
                                                }
                                                defaultConnectivityVerified=general.CertificateAndHostnameValidated;Record(new{kind="UnboundIpv4DefaultTlsProbe",general.CertificateAndHostnameValidated,general.HttpStatus,general.Protocol,routePrefixLength=general.DefaultRoutePrefixLength});
                                            }
                                        }
                                    }
                                    catch(System.ComponentModel.Win32Exception e){hostRouteError=e.NativeErrorCode;requiresAdministrator=e.NativeErrorCode==5;Record(new{kind="WindowsHostRouteRejected",nativeError=e.NativeErrorCode,requiresAdministrator});throw;}
                                }
                            }
                        }
                        try{await ConfigureNetwork();await Task.Delay(Timeout.InfiniteTimeSpan,ct);}
                        finally{routeLease?.Dispose();if(routeLease is not null)Record(new{kind="ScopedRouteCleanup",state=routeLease.Metadata()});}
                    },bytes=>
                    {
                        Interlocked.Increment(ref userPackets);
                        if(options.TryGetValue("capture-private",out var directory))
                        {Directory.CreateDirectory(directory);using var file=new FileStream(Path.Combine(directory,"user-"+Guid.NewGuid().ToString("N")+"-private.bin"),FileMode.CreateNew);file.Write(bytes.Span);}
                    });
                    auth=P2pTcpAuthenticationServer.RunAsync(client.GetStream(),identity,binding,context.PeerUuid,context.OwnNodeInfo,life.Token,options.GetValueOrDefault("capture-private"),
                        continuation:async(p2p,ct)=>
                        {
                            if(!p2p.PeerAddress.Equals(((IPEndPoint)client.Client.RemoteEndPoint!).Address))throw new InvalidDataException("Authenticated peer IP differs from the accepted socket.");
                            Progress("direct-verified");
                            try { await join.WaitAsync(ct); }
                            catch (TimeoutException)
                            {
                                joinTimedOut = true;
                                Record(new { kind = "PhoneJoinConfirmationTimeout" });
                                throw new IOException("Missing Wi-Fi Direct join confirmation.");
                            }
                            Progress("mobile-request");
                            if(options.TryGetValue("capture-private",out var linkDirectory))File.WriteAllText(Path.Combine(linkDirectory,"physical-link-private.json"),JsonSerializer.Serialize(new{interfaceId=config.InterfaceId,goAddress=config.Address.ToString(),peerAddress=p2p.PeerAddress.ToString(),goMac=config.Mac}));
                            using var budget=CancellationTokenSource.CreateLinkedTokenSource(ct);budget.CancelAfter(TimeSpan.FromSeconds(seconds));
                            return await linkControl.WithLinkAsync(p2p, config.Mac,
                                () => !budget.IsCancellationRequested && group.Started && !group.StopConfirmed && group.Status == "Started",
                                lease => shared.RunAsync(p2p, lease, budget.Token));
                        });
                }
                if(auth?.IsCompleted==true){tcpResult=await auth;break;}
                if (retry.HasValue && DateTimeOffset.UtcNow >= retry.Value)
                {
                    await context.Transport.WriteFrameAsync(context.Control.CreateReferenceRetry(), TimeSpan.FromSeconds(3), life.Token);
                    retry = null;
                }
                var pending = new List<Task> { read };
                if (peer is null && queryWindow is not null)
                {
                    if (queryWindow.ShouldRepeat(read.IsCompleted)) await QueryInterface();
                    pending.Add(queryWindow.NextWake);
                }
                if (accept is not null && client is null) pending.Add(accept);
                if (auth is not null) pending.Add(auth);
                if (retry.HasValue)
                {
                    var remaining = retry.Value - DateTimeOffset.UtcNow;
                    pending.Add(Task.Delay(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero, life.Token));
                }
                if (await Task.WhenAny(pending) != read) continue;
                var frame=await read;read=null;
                if(frame.Module==BrControl.Module)
                {
                    var c=context.Control.Handle(frame);if(c.Response is not null)await context.Transport.WriteFrameAsync(c.Response,TimeSpan.FromSeconds(3),life.Token);
                    if(c.Disposition==BrControlDisposition.ReferenceRetryRequired)retry=DateTimeOffset.UtcNow+BrControl.ReferenceRetryDelay;
                    if(c.Disposition is BrControlDisposition.Invalid or BrControlDisposition.CloseRequested or BrControlDisposition.Unsupported)throw new IOException("BR control stopped the owned link probe.");
                    continue;
                }
                if(frame.Module==13){inbox.Post(frame);Record(new{kind="BrProxyFrameRoutedToSingleConsumer",bytes=frame.Payload.Length,proxyType=frame.Payload.Length>0?frame.Payload[0]&15:-1});continue;}
                if(frame.Module!=14){Record(new{kind="OtherBrModule",module=frame.Module});continue;}
                var head=SoftBusFrames.DecodeAuthentication(frame.Payload);
                if(head.DataType!=WifiDirectNegotiation.ConnectionDataType||head.Module!=15){Record(new{kind="OtherAuthModule",module=head.Module});continue;}
                if (await linkControl.ReceiveAsync(frame, Record, life.Token) is not { } message) continue;
                var (command, result, plain) = message;
                try
                {
                    if(peer is null)
                    {
                        peer=WifiDirectNegotiation.ParseInterfaceResponse(plain);
                        if(!peer.MacPresent||peer.Ipv4Present)throw new InvalidOperationException("Peer P2P interface is missing or already active; do not replace it.");
                        group.AuthorizePeer(peer.Mac);
                        accept=listener.AcceptTcpClientAsync(life.Token).AsTask();
                        await linkControl.SendAsync(WifiDirectGoCodec.Connect(config.Ssid,config.Passphrase,config.Mac,peer.Mac,config.Address,WifiDirectGoCodec.Frequency(config.Channel),port),life.Token);
                        Progress("phone-join");
                        sent=true;Record(new{kind="ActualGoConnectRequestSent",command=8,actualPort=port,actualChannel=config.Channel});
                    }
                    else if (sent && command == 9 && result.HasValue)
                    {
                        if (result.Value != 0)
                        {
                            report["failureStage"] = "phone-join";
                            report["phoneResult"] = result.Value;
                            break;
                        }
                        join.Confirm();
                    }
                }
                finally{CryptographicOperations.ZeroMemory(plain);}
            }
        }
        catch(Exception e)when(e is IOException or InvalidDataException or TimeoutException or SocketException or CryptographicException or JsonException or InvalidOperationException or ArgumentException or OperationCanceledException or NotSupportedException)
        {
            string stage = auth is not null ? "data-channel" : sent ? "phone-join" : "interface-exchange";
            string reason = e switch {
                InvalidDataException { Message: "Session envelope key index mismatch." } => "key-index",
                InvalidDataException { Message: "Invalid BR P2P control envelope." } => "control-envelope",
                InvalidDataException { Message: "Invalid authenticated P2P control header." } => "control-header",
                CryptographicException => "integrity",
                _ => e.GetType().Name
            };
            report["failureStage"] = stage == "interface-exchange" && e is TimeoutException ? "interface-timeout" : stage;
            report["failureReason"] = reason;
            Record(new{kind="ProbeFailure",stage,reason,errorMethod=e.TargetSite?.Name,hresult=e.HResult});
        }
        finally
        {
            if(routeBroker is not null){await routeBroker.DisposeAsync();report["privilegedRouteHelper"]=routeBroker.Metadata();}
            if(sent){try{using var cleanup=new CancellationTokenSource(TimeSpan.FromSeconds(3));await linkControl.SendAsync(WifiDirectGoCodec.Disconnect(config.Mac),cleanup.Token);disconnected=true;Record(new{kind="OwnedGroupDisconnectSent",command=5});}catch(Exception e){Record(new{kind="DisconnectFailed",errorType=e.GetType().Name});}}
            life.Cancel();inbox.Complete();listener.Stop();businessListener.Stop();client?.Dispose();
            if(accept is not null){try{var accepted=await accept;if(!ReferenceEquals(accepted,client))accepted.Dispose();}catch{}}
            if(read is not null){try{await read;}catch{}}
            if(auth is not null && tcpResult is null){try{tcpResult=await auth;}catch{}}
        }
        // Cancellation can complete authentication during cleanup. Summarize only after joining that task.
        if (joinTimedOut) report.TryAdd("failureStage", "phone-join");
        if(tcpResult is not null)
        {
            success=tcpResult.Authenticated&&tcpResult.LinkHandshakeReceived;
            if (tcpResult.ProofFailed) report["failureStage"] = "proof-failed";
            else if (tcpResult.Outcome == "P2pGroupUnavailable") report["failureStage"] = "group-unavailable";
            else if (!success) report.TryAdd("failureStage", "direct-authentication");
            directSuccess=tcpResult.Continuation is PairedSharingResult{InitialTcpDirectVerified:true};
            if(tcpResult.Continuation is PairedSharingResult outcome)
            {
                combinedSuccess=outcome.ControlInitializationObserved;tcpUserSessions=outcome.TcpUserSessionsObserved;
                if (outcome.FailureStage is not null) report["failureStage"] = outcome.FailureStage;
                if (outcome.PhoneResult is int code) report["phoneResult"] = code;
                using var metadata=JsonDocument.Parse(JsonSerializer.Serialize(outcome.Control));
                networkConfigObserved=metadata.RootElement.TryGetProperty("dataCallConfigurationCandidate",out var configReady)&&configReady.GetBoolean();
            }
        }
        combinedSuccess=combinedSuccess&&context.Transport.GetReadStatistics().MaximumOutstandingRequests==1;
        return new{requestNetwork,userPackets,singlePhysicalBrReader=true,physicalReadStatistics=context.Transport.GetReadStatistics(),routedFrames=inbox.PostedFrames,consumedRoutedFrames=inbox.ReceivedFrames,legacyEndpointReady=group.LegacyEndpointReady,peerMacSpecificWinRtRequestAccepted=group.PeerAssociationAccepted,goConnectRequestSent=sent,ownedDisconnectSent=disconnected,tcpAccepted=client is not null,tcpAuthentication=tcpResult,fullCommunicationSharingReady=false,events=events.ToArray()};
    }
    var authReport = await IndependentAuthentication.RunAsync(activeBr, identity, binding, cancel.Token,
        continuation: RunAuthenticatedContinuation, preparingServices: preparingServices);
    if (activeBr.UsedPreferredChannel && RfcommChannelCache.CanRetryWithSdp(authReport))
    {
        RfcommChannelCache.Clear(state);
        activeBr.Dispose();
        Progress("bluetooth-retry");
        using var sdpBr = await ConnectPhoneAsync(0);
        Progress("authentication");
        authReport = await IndependentAuthentication.RunAsync(sdpBr, identity, binding, cancel.Token,
            continuation: RunAuthenticatedContinuation, preparingServices: preparingServices);
        if (internetSharing && authReport.GetValueOrDefault("authenticated") is true && sdpBr.RemoteChannel is uint refreshedCh)
            RfcommChannelCache.Write(state, address, refreshedCh);
    }
    else if (internetSharing && authReport.GetValueOrDefault("authenticated") is true && activeBr.RemoteChannel is uint ch)
    {
        RfcommChannelCache.Write(state, address, ch);
    }
    report["authentication"] = authReport;
}
catch(Exception e){if(e is System.ComponentModel.Win32Exception permission&&permission.NativeErrorCode is 5 or 1223 or 740){requiresAdministrator=true;report["administratorAuthorizationError"]=permission.NativeErrorCode;}report["error"]=new{type=e.GetType().Name,method=e.TargetSite?.Name,hresult=e.HResult,socketError=e is SocketException se?se.SocketErrorCode.ToString():null,nativeError=e is System.ComponentModel.Win32Exception native?(int?)native.NativeErrorCode:null};}
finally
{
    Console.CancelKeyPress -= cancelHandler;
    cancel.Cancel();
    if (preparingServices is not null)
    {
        try { await preparingServices; }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            report["failureStage"] = error is OwnedWifiDirectGroup.BusyException ? "direct-busy" :
                firewallFailed ? "firewall" : "direct-setup";
            report["directSetupError"] = error.GetType().Name;
        }
        catch (OperationCanceledException) { }
    }
    if (preparedCapture is not null && !preparedCaptureConsumed)
    {
        try { (await preparedCapture).Dispose(); } catch { }
    }
    if (pendingBluetooth is not null)
    {
        try { (await pendingBluetooth).Dispose(); } catch (Exception error) { report["bluetoothSetupError"] = error.GetType().Name; }
    }
    if (preparedAdapter is not null)
    {
        try { (await preparedAdapter).Dispose(); } catch (Exception error) { report["adapterSetupError"] = error.GetType().Name; }
    }
    if (startupStages.Count > 0) report["startupElapsedMs"] = startupStages;
    if(routeBroker is not null){await routeBroker.DisposeAsync();report["privilegedRouteHelper"]=routeBroker.Metadata();}
    boundAuth?.Stop();boundBusiness?.Stop();
    try { firewall?.Dispose(); } catch (Exception e) { report["firewallCleanupError"] = e.GetType().Name; }
    if(binding is not null)CryptographicOperations.ZeroMemory(binding.OwnEd25519Seed);
    if(group is not null){try{await group.DisposeAsync();report["ownedGoStopped"]=group.StopConfirmed;report["goEvents"]=group.Events.ToArray();}catch(Exception e){report["goStopError"]=new{type=e.GetType().Name,hresult=e.HResult};}}
    report["p2pAuthenticationAndLinkVerified"]=success;report["tcpDirectSessionOpenVerified"]=directSuccess;report["combinedSignalRilVerified"]=combinedSuccess;report["networkConfigurationObserved"]=networkConfigObserved;report["tcpUserSessionsObserved"]=tcpUserSessions;report["networkRequestsEnabled"]=requestNetwork;report["phoneRouteAccepted"]=peerRouteAccepted;report["hostRouteApplied"]=hostRouteApplied;report["requiresAdministrator"]=requiresAdministrator;report["hostRouteNativeError"]=hostRouteError;report["sourceBoundConnectivityVerified"]=connectivityVerified;report["systemIpv4Promoted"]=defaultPromoted;report["defaultIpv4ConnectivityVerified"]=defaultConnectivityVerified;
    report["rawP2pProbeRequested"]=rawProbe;report["rawP2pTransportGatePassed"]=rawProbePassed;
    report["wintunDnsProbeRequested"]=wintunProbe;report["wintunControlledUdpPathPassed"]=wintunProbePassed;
    report["wintunTcpProbeRequested"]=wintunTcpProbe;report["wintunControlledTcpPathPassed"]=wintunTcpProbePassed;
    report["wintunMultiFlowRequested"]=wintunMultiFlow;report["wintunControlledMultiFlowPathPassed"]=wintunMultiFlowPassed;
    report["internetSharingRequested"]=internetSharing;report["internetSharingStarted"]=internetSharingStarted;report["internetSharingExitedCleanly"]=internetSharingCompleted;
    if (internetSharing)
    {
        sharingEnd = SharingCompletion.Classify(report, internetReady, internetStopRequested ||
            sessionCancellation.IsCancellationRequested || File.Exists(options["internet-stop-file"]));
        if (sharingEnd == SharingEnd.BluetoothLost) report["failureStage"] = "bluetooth-lost";
    }
    File.WriteAllText(output,JsonSerializer.Serialize(report,new JsonSerializerOptions{WriteIndented=true}));
}
Console.WriteLine(JsonSerializer.Serialize(new{output,p2pAuthenticationAndLinkVerified=success,tcpDirectSessionOpenVerified=directSuccess,combinedSignalRilVerified=combinedSuccess,rawP2pTransportGatePassed=rawProbePassed,wintunControlledUdpPathPassed=wintunProbePassed,wintunControlledTcpPathPassed=wintunTcpProbePassed,wintunControlledMultiFlowPathPassed=wintunMultiFlowPassed,internetSharingStarted,internetSharingExitedCleanly=internetSharingCompleted,fullCommunicationSharingReady=false}));
if (internetSharing && (!internetSharingCompleted || sharingEnd != SharingEnd.Normal)) return 3;
if (!requestNetwork) return combinedSuccess ? 0 : 3;
return networkConfigObserved && tcpUserSessions > 0 && (!configurePhoneRoute || peerRouteAccepted) &&
    (!configureHostRoute || hostRouteApplied) && (!checkConnectivity || connectivityVerified) &&
    (!defaultInternet || defaultConnectivityVerified) && (!rawProbe || rawProbePassed) &&
    (!wintunProbe || wintunProbePassed) && (!wintunTcpProbe || wintunTcpProbePassed) &&
    (!wintunMultiFlow || wintunMultiFlowPassed) ? 0 : 3;
}
