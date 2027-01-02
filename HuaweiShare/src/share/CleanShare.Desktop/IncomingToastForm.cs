using System.Diagnostics;
using CleanShare.LiveProbe;

namespace CleanShare.Desktop;

// The receive surface never activates itself or accepts via an implicit default button.
internal sealed class IncomingToastForm : SharePopup
{
    private enum Phase { Pending, Receiving, Completed, Error }
    private Phase phase;
    private readonly System.Windows.Forms.Timer countdown = new() { Interval = 500 };
    private readonly System.Windows.Forms.Timer autoClose = new() { Interval = 6000 };
    private readonly Stopwatch elapsed = new();
    private TaskCompletionSource<bool>? approval;
    private Action? cancel;
    private IncomingApprovalRequest? request;
    private CompletedBatchResult? result;
    private string status = "";
    private int percent;
    private ShareRow? identity;
    private ReceiveIndicator? progress;
    private Label? label;
    private int cardVersion;

    protected override bool ShowWithoutActivation => true;
    private bool CanInteract => Visible && !InMotion;

    internal IncomingToastForm(PopupTheme colors, bool preview = false) : base(colors, preview)
    {
        countdown.Tick += (_, _) =>
        {
            if (approval == null) return;
            if (Remaining <= 0) { DismissPending(animate: true); return; }
            if (identity != null) { identity.Hint = SenderDetail(); identity.Invalidate(); }
        };
        autoClose.Tick += (_, _) =>
        {
            if (autoClose.Enabled && !Bounds.Contains(Cursor.Position)) CloseCard();
        };
    }

    private void ShowCard(bool replace = true)
    {
        autoClose.Stop();
        cardVersion++;
        Present(replace: replace);
        if (phase is Phase.Completed or Phase.Error) autoClose.Start();
    }

    private void CloseCard()
    {
        autoClose.Stop();
        DismissAnimated();
    }

    private int Remaining => Math.Max(0, 30 - (int)elapsed.Elapsed.TotalSeconds);
    private string SenderDetail()
    {
        if (phase == Phase.Completed) return "附近分享 · 已接收";
        return phase == Phase.Pending ? $"附近设备 · {Remaining} 秒后拒绝" : "附近设备 · 接收中";
    }

    internal Task<bool> ShowPendingApprovalAsync(IncomingApprovalRequest offer, Action onCancel)
    {
        Begin(offer, onCancel);
        phase = Phase.Pending;
        var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        approval = pending;
        elapsed.Restart();
        ShowCard();
        countdown.Start();
        return pending.Task;
    }

    private void Begin(IncomingApprovalRequest offer, Action onCancel)
    {
        EndPending(false);
        request = offer;
        result = null;
        cancel = onCancel;
        status = "";
        percent = 0;
    }

    private void EndPending(bool accepted)
    {
        countdown.Stop();
        elapsed.Stop();
        approval?.TrySetResult(accepted);
        approval = null;
    }

    internal void DismissPending(bool animate = false)
    {
        EndPending(false);
        autoClose.Stop();
        cancel = null;
        if (animate) DismissAnimated(); else Hide();
    }

    internal void ShowTransferringState()
    {
        EndPending(true);
        phase = Phase.Receiving;
        status = "正在准备接收…";
        ShowCard();
    }

    internal void UpdateProgress(TransferProgress update)
    {
        if (phase != Phase.Receiving || update.SessionId != request?.SessionId || cancel == null) return;
        percent = Math.Clamp(update.Percent, 0, 99);
        status = update.Percent >= 100 ? "正在保存…" :
            $"{percent}% · {PopupTheme.FormatSpeed(update.BytesPerSecond)}\n" +
            $"{PopupTheme.FormatBytes(update.BytesTransferred)} / {PopupTheme.FormatBytes(update.TotalBytes)}";
        progress?.Report(percent);
        if (label != null) label.Text = status;
    }

    internal void ShowCompleted(CompletedBatchResult completed)
    {
        bool sameFiles = phase == Phase.Receiving && request?.SessionId == completed.SessionId &&
            completed.Kind == IncomingOfferKind.Files;
        EndPending(false);
        cancel = null;
        request = null;
        result = completed;
        phase = Phase.Completed;
        status = "";
        ShowCard(replace: !sameFiles);
    }

    internal void ShowError(string message)
    {
        EndPending(false);
        cancel = null;
        request = null;
        result = null;
        phase = Phase.Error;
        status = message;
        ShowCard();
    }

    protected override void Compose()
    {
        int version = cardVersion;
        Action OnThisCard(Action action) => () =>
        {
            if (version == cardVersion && CanInteract) action();
        };
        identity = null;
        progress = null;
        label = null;
        if (phase == Phase.Error)
        {
            Heading("附近分享");
            Note(status, theme.Warning);
            FooterButton("关闭", OnThisCard(CloseCard));
            return;
        }
        Heading(phase == Phase.Pending ? "收到分享" : "附近分享");
        identity = Identity("phone.png", request?.SenderName ?? result?.SenderOrPeerName ?? "附近设备", SenderDetail(),
            online: phase != Phase.Pending);
        string? text = result?.TextContent ?? request?.TextPreview;
        int count = request?.Files.Count ?? result?.Files.Count ?? 0;
        string first = Path.GetFileName(request?.Files.FirstOrDefault()?.Name ?? result?.Files.FirstOrDefault()?.SavedFileName ?? "文件");
        string title = string.IsNullOrEmpty(text) ? count > 1 ? $"{first} 等 {count} 项" : first :
            text[..Math.Min(80, text.Length)].Replace('\r', ' ').Replace('\n', ' ');
        long bytes = request?.TotalBytes ?? result?.Files.Sum(f => f.ByteLength) ?? 0;
        string? file = result?.Kind == IncomingOfferKind.Files ? SingleDocument(result) : null;
        Row(string.IsNullOrEmpty(text) ? ShareIcons.Document(first) : ShareIcons.Text, title,
            (string.IsNullOrEmpty(text) ? "文件" : "文本") + " · " + PopupTheme.FormatBytes(bytes),
            file == null ? null : OnThisCard(() => OpenShell(file)), suffix: file == null ? "" : "打开文件");
        if (phase == Phase.Pending)
        {
            Note("请核对发送方和分享内容。");
            Pair("接收", ActionGlyph.Accept, OnThisCard(() =>
            {
                if (Remaining <= 0 || approval == null) { DismissPending(animate: true); return; }
                ShowTransferringState();
            }), "拒绝", ActionGlyph.Decline, OnThisCard(() => DismissPending(animate: true)));
        }
        else if (phase == Phase.Receiving)
        {
            var bar = ReceiveStatus(percent, false, status, OnThisCard(() =>
            {
                var stop = cancel;
                if (stop == null) return;
                cancel = null;
                status = "正在取消…";
                stop();
                Render();
            }));
            progress = bar.Ring;
            label = bar.Caption;
            bar.Action.Enabled = cancel != null;
        }
        else if (result is { } saved)
        {
            if (saved.TextContent is { Length: > 0 } value)
            {
                if (status.Length > 0) Note(status);
                string? url = ExtractHttpUrl(value);
                Pair("复制文本", ActionGlyph.Copy, OnThisCard(() =>
                {
                    try { Clipboard.SetText(value); status = "已复制到剪贴板。"; }
                    catch { status = "剪贴板正被占用。"; }
                    Render();
                }), url == null ? "打开目录" : "打开链接", url == null ? ActionGlyph.Folder : ActionGlyph.Continue,
                    OnThisCard(() => OpenShell(url ?? saved.OutputDirectory)));
            }
            else
            {
                ReceiveStatus(100, true, $"已保存 {count} 个文件", OnThisCard(() => OpenShell(saved.OutputDirectory)));
                if (status.Length > 0) Note(status);
            }
        }
    }

    private static string? SingleDocument(CompletedBatchResult saved)
    {
        if (saved.Files.Count != 1) return null;
        string root = Path.GetFullPath(saved.OutputDirectory) + Path.DirectorySeparatorChar;
        string file = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(saved.OutputDirectory)!, saved.Files[0].SavedFileName));
        if (!file.StartsWith(root, StringComparison.OrdinalIgnoreCase) || !File.Exists(file)) return null;
        return Path.GetExtension(file).ToLowerInvariant() is ".txt" or ".png" or ".jpg" or ".jpeg" or ".pdf" or ".webp" ? file : null;
    }

    private static string? ExtractHttpUrl(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var first = text.Split(['\r', '\n', ' '], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        return Uri.TryCreate(first, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && uri.UserInfo == ""
            ? uri.AbsoluteUri : null;
    }

    private void OpenShell(string target)
    {
        try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); }
        catch { status = "无法打开，请检查文件或默认应用。"; Render(); }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            if (!CanInteract) return;
            if (phase == Phase.Pending) DismissPending(animate: true); else CloseCard();
            return;
        }
        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { EndPending(false); countdown.Dispose(); autoClose.Dispose(); }
        base.Dispose(disposing);
    }
}
