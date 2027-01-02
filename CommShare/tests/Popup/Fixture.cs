using System.Text.Json;
using HwCommShare.Independent;

// Compile the popup with its own temporary files and an in-process session.
// No phone address, live credentials, or elevated engine is used. Only --check-tray creates a temporary tray icon.
namespace HwCommShare.Independent
{
    internal static class ProductStorage
    {
        public static string Pairing { get; } = Directory.CreateTempSubdirectory("CommShare-Popup-").FullName;
        public static string Root => Pairing;
        public static string TargetFile => Path.Combine(Pairing, "phone.txt");
        public static string TargetNameFile => Path.Combine(Pairing, "phone-name.txt");
        public static string PreparedSession => Pairing;
        public static JsonElement? ReadJson(string file) => File.Exists(file)
            ? JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(file)) : null;
        public static void WriteJson<T>(string file, T data) => File.WriteAllText(file, JsonSerializer.Serialize(data));
    }
}

namespace CommShare.Desktop
{
    internal static class LoginConnection
    {
        internal static bool Enabled { get; private set; }
        internal static bool TrySet(bool enabled) { Enabled = enabled; return true; }
    }

    internal static class NpcapSetup
    {
        internal static bool Installed { get; set; } = true;
        internal static int Prompts { get; private set; }
        internal static TaskCompletionSource<bool>? Confirmation { get; set; }
        internal static async Task<bool> InstallAsync(IWin32Window owner, Action<string> status, CancellationToken token)
        {
            Prompts++;
            if (Confirmation != null && !await Confirmation.Task.WaitAsync(token)) return false;
            status(DriverText.Current.Downloading);
            Installed = true;
            return true;
        }
    }

    internal sealed class SharingGrant : IDisposable
    {
        private static Guid currentId;
        private static int packets;
        private static long sent, received;
        internal static bool DelayConnection { get; set; }
        internal static void Progress(string stage) => ProductStorage.WriteJson(
            Path.Combine(ProductStorage.PreparedSession, $"{currentId:N}.progress.json"), new { stage });
        internal static void Finish() => ProductStorage.WriteJson(
            Path.Combine(ProductStorage.PreparedSession, "current.json"), new { id = currentId.ToString("N"), phase = "stopped" });
        internal static void Fail(string stage, int? phoneResult, string action = "sharing", string? validationIssue = null)
        {
            ProductStorage.WriteJson(Path.Combine(ProductStorage.PreparedSession, $"{currentId:N}.report.json"),
                new { failureStage = validationIssue is null ? stage : null, phoneResult,
                    authentication = new { outcome = stage, validationIssue } });
            ProductStorage.WriteJson(Path.Combine(ProductStorage.PreparedSession, "current.json"),
                new { id = currentId.ToString("N"), phase = "failed", action });
        }
        internal static void AdvanceCounters(Traffic data = Traffic.Upload | Traffic.Download)
        {
            // Packets flow both ways even in a one-way transfer (TCP ACKs).
            packets++;
            if ((data & Traffic.Upload) != 0) sent += 256;
            if ((data & Traffic.Download) != 0) received += 2048;
            WriteStatus("phone");
        }
        internal bool Ready { get; private set; }
        internal bool Preparing => false;
        internal int Requests { get; private set; }
        internal Func<Task<bool>> Authorize { get; init; } = () => Task.FromResult(true);
        internal async Task PrepareAsync()
        {
            Requests++;
            Ready = await Authorize();
        }
        internal void Start(Guid id)
        {
            if (!Ready || !NpcapSetup.Installed) throw new Exception("Shared without approval or driver.");
            currentId = id;
            sent = received = packets = 0;
            string directory = ProductStorage.PreparedSession;
            ProductStorage.WriteJson(Path.Combine(directory, "current.json"), new { id = id.ToString("N"), phase = "running" });
            if (DelayConnection) Progress("bluetooth");
            else WriteStatus("auto");
        }
        internal void Stop() { }
        internal void SetRoutePreference(string mode)
        {
            if (currentId != Guid.Empty) WriteStatus(mode);
        }
        internal static void WriteStatus(string mode, string? selectionReason = null)
        {
            string active = mode == "wifi" || selectionReason == "wifi-online" ? "wifi" : "phone";
            string reason = mode == "wifi" ? "manual-wifi" : mode == "phone" ? "manual-phone" : "phone-preferred";
            ProductStorage.WriteJson(Path.Combine(ProductStorage.PreparedSession, $"{currentId:N}.status.json"),
                new
                {
                    phase = "ready",
                    timeUtc = DateTimeOffset.UtcNow,
                    activeNetwork = active,
                    routePreference = mode,
                    selectionReason = selectionReason ?? reason,
                    nat = new { Outbound = packets, Inbound = 2 * packets, OutboundPayloadBytes = sent, InboundPayloadBytes = received },
                    wifiConnected = true,
                    wifiDirectRssi = -54
                });
        }
        public void Dispose() { }
    }
}
