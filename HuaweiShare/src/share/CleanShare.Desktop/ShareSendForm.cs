using CleanShare.LiveProbe;

namespace CleanShare.Desktop;

internal sealed record DiscoveredDeviceView(string Id, string Name, bool CanConnect);

internal sealed partial class ShareSendForm : SharePopup
{
    private enum View { Home, Contents, Recipients, History, Settings, Computer, Confirm }
    private readonly ShareSettings settings;
    private readonly Func<Task> onSettingsChanged;
    private readonly Func<Task> onRequestIntelBoost;
    private readonly Action<bool> onToggleExplorerMenu;
    private readonly Func<bool> isExplorerMenuInstalled;
    private readonly Func<CancellationToken, Task>? pauseReceiverForSend;
    private readonly Func<Task>? resumeReceiverAfterSend;

    private readonly List<string> selectedPaths = [];
    private string? pendingTextPayload;
    private readonly List<DiscoveredDeviceView> devices = [];
    private readonly Dictionary<string, (PhoneCandidate Candidate, DateTimeOffset SeenUtc)> cachedCandidates = new(StringComparer.OrdinalIgnoreCase);
    private string? selectedDeviceId;

    private readonly TransferHistory history;
    private readonly CancellationTokenSource lifetime = new();
    private View view, returnView;
    private bool scanning, sending, updating;
    private string receiverStatus = "";
    private string localNotice = "";
    private string note = "";
    private string progressText = "";
    private int percent;
    private CancellationTokenSource? activeSendCts;
    private ProgressLine? progress;
    private Label? progressLabel;
    private string? deviceDraft;
    private (string Title, string Detail, string Button, Func<Task> Accept)? confirmation;
    private bool Locked => sending || updating;
    internal bool CanOpenPage => !Locked && !Interacting;
    private bool HasContent => selectedPaths.Count != 0 || pendingTextPayload != null;
    private DiscoveredDeviceView? LocalPeer => devices.FirstOrDefault(d => d.Id == selectedDeviceId && d.CanConnect);

    public ShareSendForm(
        ShareSettings settings,
        Func<Task> onSettingsChanged,
        Func<Task> onRequestIntelBoost,
        Action<bool> onToggleExplorerMenu,
        Func<bool> isExplorerMenuInstalled,
        PopupTheme? overrideTheme = null,
        Func<CancellationToken, Task>? pauseReceiverForSend = null,
        Func<Task>? resumeReceiverAfterSend = null,
        TransferHistory? transfers = null,
        bool preview = false) : base(overrideTheme ?? PopupTheme.Current, preview, dismiss: true)
    {
        this.settings = settings;
        this.onSettingsChanged = onSettingsChanged;
        this.onRequestIntelBoost = onRequestIntelBoost;
        this.onToggleExplorerMenu = onToggleExplorerMenu;
        this.isExplorerMenuInstalled = isExplorerMenuInstalled;
        this.pauseReceiverForSend = pauseReceiverForSend;
        this.resumeReceiverAfterSend = resumeReceiverAfterSend;
        history = transfers ?? new TransferHistory();
        receiverStatus = settings.DisplayName;
        AllowDrop = true;
        DragEnter += (_, e) =>
        {
            if (!Locked && e.Data?.GetDataPresent(DataFormats.FileDrop) == true) e.Effect = DragDropEffects.Copy;
        };
        DragDrop += (_, e) =>
        {
            if (e.Data?.GetData(DataFormats.FileDrop) is string[] paths) AddPaths(paths);
        };
        Render();
    }

    internal static string? KeepSelection(string? current, IEnumerable<DiscoveredDeviceView> found) =>
        current != null && found.Count(d => d.Id == current && d.CanConnect) == 1 ? current : null;

    private static string Summary(IReadOnlyList<string> paths) => paths.Count switch
    {
        0 => "选择分享内容", 1 => Path.GetFileName(paths[0]), _ => $"{Path.GetFileName(paths[0])} 等 {paths.Count} 项"
    };

    protected override bool IsRouteView => view == View.Home && !Locked;

    private void Go(View target, bool back = false)
    {
        if (Locked && target != View.Home) return;
        var change = (view, target) switch
        {
            _ when view == target => PageChange.None,
            _ when back || target == View.Home => PageChange.Back,
            _ => PageChange.Forward
        };
        note = "";
        view = target;
        confirmation = null;
        Render(change: change);
    }

    private void Back()
    {
        if (view == View.Home || Locked) { DismissAnimated(); return; }
        Go(view switch
        {
            View.Computer => View.Settings,
            View.Confirm => returnView,
            _ => View.Home
        }, back: true);
    }

    internal void ShowPage(SharePage page)
    {
        if (Locked) return;
        Go(page == SharePage.Nearby ? View.Home : View.History);
    }

    internal void PauseSession()
    {
        Hide();
        confirmation = null;
        if (view is View.Confirm) view = View.Home;
    }

    private void Ask(string title, string detail, string button, Func<Task> accept)
    {
        if (Locked || view == View.Confirm) return;
        returnView = view;
        confirmation = (title, detail, button, accept);
        view = View.Confirm;
        note = "";
        Render(change: PageChange.Forward);
    }

    private void ConfirmView()
    {
        var question = confirmation!.Value;
        Heading(question.Title, Back);
        Note(question.Detail, theme.Text);
        Pair(question.Button, ActionGlyph.Confirm, async () =>
        {
            if (confirmation == null) return;
            confirmation = null;
            view = returnView;
            Render(change: PageChange.Back);
            await ExecuteAsync(question.Accept);
        }, "取消", ActionGlyph.Cancel, Back);
    }

    private async Task ExecuteAsync(Func<Task> run)
    {
        try { await run(); }
        catch (OperationCanceledException) { note = "已取消。"; }
        catch (Exception ex) { note = ex is IOException ? ex.Message : "操作未完成，请稍后重试。"; }
        if (!IsDisposed) Render(keepScroll: true);
    }

    internal void HistoryChanged()
    {
        if (view == View.History) Render(true);
    }

    private void Report(string text, int value)
    {
        progressText = text;
        percent = Math.Clamp(value, 0, 100);
        if (progress is { IsDisposed: false }) { progress.Percent = percent; progress.Invalidate(); }
        if (progressLabel is { IsDisposed: false }) progressLabel.Text = text;
    }

    private void Cancel()
    {
        if (activeSendCts != null) activeSendCts.Cancel();
    }

    protected override void Compose()
    {
        progress = null; progressLabel = null;
        if (sending)
        {
            Heading("发送中");
            PeerHeader(false);
            progress = Progress(percent);
            progressLabel = Note(progressText, minLines: 2);
            FooterButton("取消", Cancel, destructive: true);
            return;
        }
        switch (view)
        {
            case View.Home: Home(); break;
            case View.Contents: Contents(); break;
            case View.Recipients: Recipients(); break;
            case View.History: History(); break;
            case View.Settings: Settings(); break;
            case View.Computer: Computer(); break;
            case View.Confirm: ConfirmView(); break;
        }
        if (note.Length > 0) Note(note, theme.Warning);
    }

    internal void UpdateReceiverSubtitle(string text)
    {
        if (IsDisposed || text == receiverStatus) return;
        if (localNotice == NearbyShare.ShareHotspot.BusyMessage && text != NearbyShare.ShareHotspot.BusyMessage)
            localNotice = "";
        receiverStatus = text;
        if (view == View.Settings || view == View.Home && !Locked) Render(true);
    }

    public void AddPaths(IEnumerable<string> paths)
    {
        if (Locked || view == View.Confirm) return;
        int start = selectedPaths.Count;
        foreach (string raw in paths)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            try
            {
                string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(raw));
                if (Path.GetFileName(full).Length == 0 || (!File.Exists(full) && !Directory.Exists(full)) ||
                    selectedPaths.Contains(full, StringComparer.OrdinalIgnoreCase)) continue;
                selectedPaths.Add(full);
            }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or IOException) { }
        }
        if (selectedPaths.Count == start) return;
        pendingTextPayload = null;
        localNotice = "";
        Go(View.Home);
    }

    public void SetTextPayload(string text)
    {
        if (Locked || view == View.Confirm || string.IsNullOrWhiteSpace(text)) return;
        selectedPaths.Clear();
        pendingTextPayload = text;
        localNotice = "";
        Go(View.Home);
    }

    internal void PopulateSampleForRenderTest(IReadOnlyList<string> samplePaths,
        IReadOnlyList<DiscoveredDeviceView> sampleDevices)
    {
        selectedPaths.Clear();
        selectedPaths.AddRange(samplePaths);
        devices.Clear();
        devices.AddRange(sampleDevices);
        selectedDeviceId = sampleDevices.FirstOrDefault()?.Id;
        Render();
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == Keys.Escape) { Back(); return true; }
        if (view is View.Home or View.Contents && !Locked)
        {
            if (keyData == (Keys.Control | Keys.O)) { PickFiles(); return true; }
            if (keyData == (Keys.Control | Keys.V)) { Paste(); return true; }
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; DismissAnimated(); return; }
        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            activeSendCts?.Cancel();
            lifetime.Cancel();
            lifetime.Dispose();
        }
        base.Dispose(disposing);
    }
}
