using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace HwCommShare.Independent;

internal static class Program
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private static async Task<int> Main(string[] args)
    {
        using var cancellation = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancellation.Cancel(); };
        var report = new Dictionary<string, object?> { ["timeUtc"] = DateTimeOffset.UtcNow };
        string? output = null;
        int result = 0;
        try
        {
            if (args.Length == 0 || args[0] is "--help" or "help")
            {
                Console.WriteLine("Commands: identity, transport-probe, identity-exchange, pair, authenticate, probe-session, negotiate-capability, initialize-ril, activate-network, setup-data-call, probe-p2p-interface, self-test\nOptions: --state DIR --target-file FILE --output FILE --pin-file FILE --capture-ril DIR --capture-control DIR");
                return 0;
            }
            string command = args[0];
            if (command is not ("identity" or "self-test" or "transport-probe" or "identity-exchange" or "pair" or "authenticate" or "probe-session" or "negotiate-capability" or "initialize-ril" or "activate-network" or "setup-data-call" or "probe-p2p-interface"))
                throw new ArgumentException("Unknown command.");
            var options = ParseOptions(args[1..]);
            options.TryGetValue("output", out output);
            options.TryGetValue("capture-ril", out string? captureRilDirectory);
            options.TryGetValue("capture-control", out string? captureControlDirectory);
            if (captureControlDirectory is not null)
            {
                if (command is not ("initialize-ril" or "activate-network" or "setup-data-call" or "probe-p2p-interface")) throw new ArgumentException("Control capture requires initialize-ril.");
                captureControlDirectory = Path.GetFullPath(captureControlDirectory);
                Directory.CreateDirectory(captureControlDirectory);
            }
            if (captureRilDirectory is not null)
            {
                if (command is not ("negotiate-capability" or "initialize-ril" or "activate-network" or "setup-data-call")) throw new ArgumentException("RIL capture requires a capability or RIL command.");
                captureRilDirectory = Path.GetFullPath(captureRilDirectory);
                Directory.CreateDirectory(captureRilDirectory);
            }
            report["command"] = command;
            if (command == "self-test")
            {
                IndependentIdentitySelfTest.Run();
                IndependentBindingSelfTest.Run();
                DeviceIdentityExchange.SelfTest();
                await PinInputSelfTest.RunAsync();
                SessionProbe.SelfTest();
                report["passed"] = true;
            }
            else
            {
                if (!options.TryGetValue("state", out string? state))
                    throw new ArgumentException("An explicit --state directory is required.");
                var identity = new IndependentIdentityStore(state).GetOrCreateIdentity();
                report["identitySha256"] = Hash(Encoding.UTF8.GetBytes(identity.DeviceId));
                report["identityCreatedUtc"] = identity.CreatedUtc;
                report["authenticated"] = false;
                if (command != "identity")
                {
                    if (!options.TryGetValue("target-file", out string? targetFile))
                        throw new ArgumentException("--target-file must contain the verified phone Bluetooth address.");
                    string target = File.ReadAllText(targetFile).Trim();
                    string compact = target.Replace(":", "", StringComparison.Ordinal);
                    if (target.Length != 17 || compact.Length != 12 ||
                        !ulong.TryParse(compact, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong address))
                        throw new ArgumentException("Invalid target Bluetooth address.");
                    report["targetSha256"] = Hash(Encoding.UTF8.GetBytes(compact.ToUpperInvariant()));
                    bool useChannelCache = options.GetValueOrDefault("use-channel-cache") == "true";
                    uint cachedChannel = useChannelCache ? RfcommChannelCache.TryRead(state, address) : 0;
                    var watch = Stopwatch.StartNew();
                    using var transport = await WindowsRfcommTransport.ConnectAsync(address, SoftBusFrames.ServiceId,
                        TimeSpan.FromSeconds(15), cancellation.Token, preferredChannel: cachedChannel);
                    report["rfcommConnected"] = true;
                    report["connectMilliseconds"] = watch.ElapsedMilliseconds;
                    report["usedPreferredChannel"] = transport.UsedPreferredChannel;
                    if (transport.RemoteChannel is uint ch) report["remoteChannel"] = ch;
                    if (command == "identity-exchange")
                    {
                        report["exchange"] = await DeviceIdentityExchange.RunAsync(transport, identity, cancellation.Token);
                        result = 3; // Identity exchange is an unauthenticated protocol stage.
                    }
                    if (command is "authenticate" or "probe-session" or "negotiate-capability" or "initialize-ril" or "activate-network" or "setup-data-call" or "probe-p2p-interface")
                    {
                        var binding = new IndependentBindingStore(state).Read();
                        try
                        {
                            bool sessionRequested = command is "probe-session" or "negotiate-capability" or "initialize-ril" or "activate-network" or "setup-data-call";
                            var authentication = await IndependentAuthentication.RunAsync(transport, identity, binding,
                                cancellation.Token, sessionRequested, command is "negotiate-capability" or "initialize-ril" or "activate-network" or "setup-data-call", captureRilDirectory, command is "initialize-ril" or "activate-network" or "setup-data-call", captureControlDirectory, command is "activate-network" or "setup-data-call", command == "setup-data-call", probeP2pInterface: command == "probe-p2p-interface");
                            if (transport.UsedPreferredChannel && RfcommChannelCache.CanRetryWithSdp(authentication))
                            {
                                RfcommChannelCache.Clear(state);
                                transport.Dispose();
                                using var sdpTransport = await WindowsRfcommTransport.ConnectAsync(address, SoftBusFrames.ServiceId,
                                    TimeSpan.FromSeconds(15), cancellation.Token, preferredChannel: 0);
                                report["cachedChannelFallback"] = true;
                                if (sdpTransport.RemoteChannel is uint sdpCh) report["remoteChannel"] = sdpCh;
                                authentication = await IndependentAuthentication.RunAsync(sdpTransport, identity, binding,
                                    cancellation.Token, sessionRequested, command is "negotiate-capability" or "initialize-ril" or "activate-network" or "setup-data-call", captureRilDirectory, command is "initialize-ril" or "activate-network" or "setup-data-call", captureControlDirectory, command is "activate-network" or "setup-data-call", command == "setup-data-call", probeP2pInterface: command == "probe-p2p-interface");
                                if (useChannelCache && authentication["authenticated"] is true && sdpTransport.RemoteChannel is uint refreshed)
                                    RfcommChannelCache.Write(state, address, refreshed);
                            }
                            else if (useChannelCache && authentication["authenticated"] is true && transport.RemoteChannel is uint verifiedCh)
                            {
                                RfcommChannelCache.Write(state, address, verifiedCh);
                            }
                            // One fresh authenticated connection after the exact observed service-registration race.
                            // Never retry credential failures, established sessions or partially sent business commands.
                            if (sessionRequested && authentication.GetValueOrDefault("sessionProbe") is SessionProbeResult probe &&
                                SessionProbe.CanRetryServiceStartup(probe))
                            {
                                report["serviceStartupFirstAttempt"] = authentication;
                                transport.Dispose();
                                await Task.Delay(TimeSpan.FromSeconds(1), cancellation.Token);
                                using var retryTransport = await WindowsRfcommTransport.ConnectAsync(address, SoftBusFrames.ServiceId,
                                    TimeSpan.FromSeconds(15), cancellation.Token);
                                report["serviceStartupRetries"] = 1;
                                authentication = await IndependentAuthentication.RunAsync(retryTransport, identity, binding,
                                    cancellation.Token, sessionRequested, command is "negotiate-capability" or "initialize-ril" or "activate-network" or "setup-data-call", captureRilDirectory, command is "initialize-ril" or "activate-network" or "setup-data-call", captureControlDirectory, command is "activate-network" or "setup-data-call", command == "setup-data-call", probeP2pInterface: command == "probe-p2p-interface");
                            }
                            report["authentication"] = authentication;
                            report["authenticated"] = authentication["authenticated"];
                            result = authentication["authenticated"] is true && (!sessionRequested || authentication.GetValueOrDefault("sessionProbeSucceeded") is true) && (command != "probe-p2p-interface" || authentication.GetValueOrDefault("p2pProbeSucceeded") is true) ? 0 : 3;
                        }
                        finally { CryptographicOperations.ZeroMemory(binding.OwnEd25519Seed); }
                    }
                    if (command == "pair")
                    {
                        if (!options.TryGetValue("pin-file", out var pinFile))
                            throw new ArgumentException("Pairing requires a single-use --pin-file path.");
                        report["pairing"] = await DeviceManagerPairing.RunAsync(transport, identity, state, pinFile,
                            output is null ? null : output + ".progress.json", cancellation.Token);
                        result = 3;
                    }
                }
            }
        }
        catch (Exception exception)
        {
            report["errorType"] = exception.GetType().Name;
            if (exception is SocketException socket) report["socketError"] = socket.ErrorCode;
            report["completed"] = false;
            result = exception is OperationCanceledException ? 130 : 2;
        }
        report["loadedNativeModuleNames"] = Process.GetCurrentProcess().Modules.Cast<ProcessModule>()
            .Select(module => module.ModuleName).OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToArray();
        report["exitCode"] = result;
        string json = JsonSerializer.Serialize(report, JsonOptions);
        if (output is not null)
        {
            string path = Path.GetFullPath(output);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, json);
        }
        Console.WriteLine(json);
        return result;
    }

    private static Dictionary<string, string> ParseOptions(string[] args)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 0; i < args.Length; i += 2)
        {
            if (i + 1 >= args.Length || args[i] is not ("--state" or "--target-file" or "--output" or "--pin-file" or "--capture-ril" or "--capture-control" or "--use-channel-cache") ||
                !result.TryAdd(args[i][2..], args[i + 1])) throw new ArgumentException("Invalid or duplicate option.");
        }
        return result;
    }

    internal static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
}
