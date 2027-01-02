using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;

namespace CommShare.Desktop;

internal static class UpdateChecks
{
    private const string Releases = "https://github.com/flypigJ/HiSuite/releases/";
    private const string Page = Releases + "tag/";
    private const string Asset = "https://release-assets.githubusercontent.com/github-production-release-asset/test";
    private static readonly Version Installed = new(1, 2, 0, 0);
    private static readonly Version Current = new(1, 3, 0, 0);

    private sealed class Reply(string? page, string? asset, Version installed) : HttpMessageHandler
    {
        internal int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            string url = ++Requests == 1 ? Releases + "latest" :
                Releases + "download/" + page![Page.Length..] + "/HiSuite-Setup.exe";
            if (request.Method != HttpMethod.Head || request.RequestUri?.AbsoluteUri != url || Requests > 2 ||
                request.Headers.UserAgent.ToString() != "HiSuite/" + installed ||
                request.Headers.Authorization != null || request.Content != null)
                throw new Exception("Unexpected update request: " + request.RequestUri);
            if (page == null) throw new HttpRequestException("Offline");
            string? destination = Requests == 1 ? page : asset;
            var response = new HttpResponseMessage(destination == null ? HttpStatusCode.NotFound : HttpStatusCode.Found);
            if (destination != null) response.Headers.Location = new Uri(destination, UriKind.RelativeOrAbsolute);
            return Task.FromResult(response);
        }
    }

    private static async Task<ReleaseUpdate?> Read(string? page, int count, string? asset = Asset,
        CancellationToken token = default, Version? installed = null)
    {
        installed ??= Installed;
        var handler = new Reply(page, asset, installed);
        var update = await ReleaseUpdate.CheckAsync(installed, token, handler);
        if (handler.Requests != count) throw new Exception($"Expected {count} requests for {page}, got {handler.Requests}.");
        return update;
    }

    internal static ReleaseUpdate Sample() => Read(Page + "v1.3", 2).GetAwaiter().GetResult()
        ?? throw new Exception("Missing update notification input.");

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern nint SendMessage(nint hwnd, uint message, nint wParam, nint lParam);

    internal static void CheckDialog(string? directory = null)
    {
        if (directory != null) Directory.CreateDirectory(directory);
        using var menu = new TrayMenu();
        using var icon = SignalArtwork.TrayIcon(SystemInformation.SmallIconSize);
        _ = menu.Handle;
        foreach (bool cancel in new[] { true, false })
        {
            var completion = new TaskCompletionSource<ReleaseUpdate?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var download = new TaskDialogButton("查看发布页");
            var page = UpdateDialog.CheckingPage(Installed, completion.Task, download, icon);
            if (page.Caption != "HiSuite") throw new Exception("Expected a suite-wide update dialog.");
            using var timer = new System.Windows.Forms.Timer { Interval = directory == null ? 250 : 500 };
            TaskDialog? dialog = null;
            Exception? failure = null;
            int attempts = 0;
            page.Created += (_, _) => { dialog = page.BoundDialog; timer.Start(); };
            timer.Tick += (_, _) =>
            {
                if (++attempts > 12) { dialog!.Close(); return; }
                if (!cancel && !completion.Task.IsCompleted) { completion.SetResult(Sample()); return; }
                if (!cancel && page.BoundDialog != null) return;
                try
                {
                    const uint wmGetIcon = 0x7F;
                    if (SendMessage(dialog!.Handle, wmGetIcon, 0, 0) != icon.Handle)
                        throw new Exception("Native update window lost its caption icon.");
                    if (directory != null)
                        PopupChecks.CaptureDialog(dialog, Path.Combine(directory, cancel ? "checking.png" : "available.png"));
                    if (cancel) dialog!.Close();
                    else download.PerformClick();
                }
                catch (Exception ex) { failure = ex; dialog!.Close(); }
            };
            // Exercise the native page change and button without launching a browser.
            var result = TaskDialog.ShowDialog(page);
            timer.Stop();
            if (failure != null) throw failure;
            if ((result == download) == cancel) throw new Exception("Unexpected native update action.");
            completion.TrySetResult(Sample());
            Application.DoEvents();
        }
        Console.WriteLine("Passed: native cancellation and navigation to the download action.");
    }

    internal static async Task RunAsync(bool live)
    {
        if (live)
        {
            var latest = await ReleaseUpdate.CheckAsync(new Version(0, 0), CancellationToken.None)
                ?? throw new Exception("No downloadable public release returned by GitHub.");
            Console.WriteLine($"GitHub latest: {latest.Version} {latest.Page}");
            if (!latest.Available || await ReleaseUpdate.CheckAsync(latest.Version, CancellationToken.None) is not { Available: false })
                throw new Exception("A current version should stay silent.");
            return;
        }

        var next = await Read(Page + "v1.4", 2, installed: Current);
        if (next is not { Available: true } || next.Version != new Version(1, 4) ||
            await Read(Page + "v1.4", 1, installed: new Version(1, 4, 0, 0)) is not { Available: false })
            throw new Exception("1.3 should offer the 1.4 installer exactly once.");
        foreach (string tag in new[] { "v1.3", "v1.2.1", "V1.10", "1.3", "v1.2.0.1", "v2.0" })
        {
            var update = await Read(Page + tag, 2);
            if (update is not { Available: true } || update.Page != Page + tag || update.Version != Version.Parse(tag.TrimStart('v', 'V')))
                throw new Exception("Wrong version or destination for " + tag);
        }
        foreach (string tag in new[] { "v1.0", "v1.2", "v1.3", "v1.3.0", "1.3.0.0" })
            if (await Read(Page + tag, 1, installed: Current) is not { Available: false })
                throw new Exception("Unexpected prompt for " + tag);
        foreach (string tag in new[] { "v1.9-beta", "v1.2/../other",
            "v2.0?x=1", "v2.0 ", "v2.0\"/>", "v", "", "2.3.4.5.6", "v99999999999.0" })
            if (await Read(Page + tag, 1) != null) throw new Exception("Unexpected prompt for " + tag);
        foreach (string? address in new[] { null, "https://example.invalid/v2.0", "https://github.com/other/repo/releases/tag/v2.0",
            "https://github.com/login", "/invalid", Page + "v3.1#foo" })
            if (await Read(address, 1) != null) throw new Exception("Unexpected redirect accepted.");
        foreach (string? address in new[] { null, "https://example.invalid/", "https://release-assets.githubusercontent.com.example.invalid/",
            "http://release-assets.githubusercontent.com/test", "https://raw.githubusercontent.com/test",
            "https://test@release-assets.githubusercontent.com/test", "https://release-assets.githubusercontent.com:8443/test",
            "/invalid" })
            if (await Read(Page + "v1.3", 2, address) != null) throw new Exception("Unavailable download accepted.");
        if (await Read(Page + "v1.3", 0, token: new CancellationToken(true)) != null)
            throw new Exception("Cancelled check prompted an update.");
        var download = new TaskDialogButton("查看发布页");
        var available = UpdateDialog.ResultPage("v1.2", Sample(), download);
        var current = UpdateDialog.ResultPage("v1.3", await Read(Page + "v1.3", 1, installed: Current), new TaskDialogButton("查看发布页"));
        var failed = UpdateDialog.ResultPage("v1.3", null, new TaskDialogButton("查看发布页"));
        if (available.Caption != "HiSuite" || current.Caption != "HiSuite" || failed.Caption != "HiSuite" ||
            available.Buttons[0] != download || available.Buttons.Count != 2 || available.Heading?.Contains("HiSuite v1.3") != true ||
            available.Text?.Contains("HiSuite-Setup.exe") != true ||
            current.Heading != "已是最新版本" || failed.Heading != "暂时无法检查更新" ||
            current.Buttons.Count != 1 || failed.Buttons.Count != 1)
            throw new Exception("Unexpected manual update result.");
        Console.WriteLine("Passed: HiSuite 1.2 to 1.3 to 1.4, current version, installer presence, trusted URLs, offline and cancelled checks.");
    }
}
