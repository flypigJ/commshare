using System.Diagnostics;
using System.Text;
using NearbyShare;

namespace CleanShare.Desktop;

internal sealed partial class ShareSendForm
{
    private void Home()
    {
        Heading("华为分享", null,
            new("\uE81C", "传输记录", () => Go(View.History)), new("\uE713", "设置", OpenSettings));
        PeerHeader(true);
        string content = pendingTextPayload == null ? Summary(selectedPaths) : "剪贴板文本";
        string itemIcon = pendingTextPayload != null ? ShareIcons.Text : selectedPaths.Count == 1 ?
            ShareIcons.Document(selectedPaths[0], Directory.Exists(selectedPaths[0])) : ShareIcons.Folder;
        Row(itemIcon, content, ContentDetail(),
            () => Go(View.Contents), HasContent ? RowEnd.More : RowEnd.Plus);
        string notice = localNotice;
        bool waiting = receiverStatus == ShareHotspot.BusyMessage;
        if (waiting && (notice.Length == 0 || notice == ShareHotspot.BusyMessage))
            notice = "请先暂停通信共享、投屏或移动热点。";
        ReceiverStatus(notice.Length != 0 ? notice : receiverStatus);
        if (!HasContent) FooterButton("选择文件", PickFiles);
        else if (LocalPeer == null)
            FooterButton(scanning ? "正在搜索附近设备…" : "选择附近设备", ChoosePeer, !scanning);
        else if (waiting) FooterButton("等待 Wi-Fi 直连空闲", () => { }, enabled: false);
        else FooterButton(scanning ? "正在更新设备…" : "发送", async () => await StartSendAsync(), !scanning);
    }

    private void PeerHeader(bool enabled)
    {
        var peer = LocalPeer;
        string title = peer?.Name ?? (scanning ? "正在搜索附近设备" : devices.Count == 0 ? "选择附近设备" : $"发现 {devices.Count} 台设备");
        string description = peer switch
        {
            not null => "可通过附近分享连接",
            _ when receiverStatus == ShareHotspot.BusyMessage => "正在等待 Wi-Fi 直连",
            _ when !enabled || localNotice.Length > 0 && devices.Count == 0 => receiverStatus,
            _ => "点击选择接收方"
        };
        Identity("phone.png", title, description, enabled ? ChoosePeer : null, peer != null && !scanning);
    }

    private void ChoosePeer()
    {
        Go(View.Recipients);
        if (!IsPreview && !scanning && devices.Count == 0) _ = ScanDevicesAsync();
    }

    private string ContentDetail()
    {
        if (pendingTextPayload != null) return $"纯文本 · {PopupTheme.FormatBytes(Encoding.UTF8.GetByteCount(pendingTextPayload))}";
        if (!HasContent) return "文件、文件夹或剪贴板文本";
        if (selectedPaths.Any(Directory.Exists)) return "含文件夹及子目录";
        try { return $"{selectedPaths.Count} 个文件 · {PopupTheme.FormatBytes(selectedPaths.Sum(p => new FileInfo(p).Length))}"; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return "文件不可用，请重新选择"; }
    }

    private void Contents()
    {
        Heading("分享内容", Back);
        Row(ShareIcons.Document(""), "选择文件", "支持多选或拖入", PickFiles, RowEnd.Plus);
        Row(ShareIcons.Folder, "选择文件夹", "", PickFolder, RowEnd.Plus);
        Row(ShareIcons.Text, "粘贴文本", selectedPaths.Count > 0 ? "替换已选文件" : "", Paste, RowEnd.Plus);
        if (HasContent)
        {
            StartCard();
            if (pendingTextPayload != null)
                Row(ShareIcons.Text, TextPreview(pendingTextPayload), ContentDetail(), ClearContent, RowEnd.Remove);
            foreach (string path in selectedPaths)
            {
                bool dir = Directory.Exists(path);
                string detail;
                try { detail = dir ? "文件夹" : PopupTheme.FormatBytes(new FileInfo(path).Length); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { detail = "文件不可用"; }
                Row(ShareIcons.Document(path, dir), Path.GetFileName(path), detail, () =>
                {
                    selectedPaths.Remove(path);
                    Render(true);
                }, RowEnd.Remove);
            }
            FooterButton("清空", ClearContent, destructive: true);
        }
        else Note("也可以把文件拖到面板上，或按 Ctrl+V 粘贴。");
    }

    private static string TextPreview(string value)
    {
        string oneLine = value[..Math.Min(100, value.Length)].Replace('\r', ' ').Replace('\n', ' ').Trim();
        return oneLine.Length == 0 ? "文本" : oneLine;
    }

    private void ClearContent()
    {
        selectedPaths.Clear();
        pendingTextPayload = null;
        Go(View.Home);
    }

    private void PickFiles()
    {
        using var picker = new OpenFileDialog { Multiselect = true, Title = "选择分享文件" };
        if (Dialog(() => picker.ShowDialog(this)) == DialogResult.OK) AddPaths(picker.FileNames);
    }

    private void PickFolder()
    {
        using var picker = new FolderBrowserDialog { Description = "选择分享文件夹" };
        if (Dialog(() => picker.ShowDialog(this)) == DialogResult.OK) AddPaths([picker.SelectedPath]);
    }

    internal void Paste()
    {
        try
        {
            if (Clipboard.ContainsFileDropList())
            {
                AddPaths(Clipboard.GetFileDropList().Cast<string>());
                return;
            }
            if (Clipboard.ContainsText() && Clipboard.GetText() is { } text && !string.IsNullOrWhiteSpace(text))
            { SetTextPayload(text); return; }
            note = "剪贴板中没有可分享的文件或文本。";
        }
        catch (System.Runtime.InteropServices.ExternalException) { note = "剪贴板正被占用，请重试。"; }
        Render();
    }

    private void Recipients()
    {
        Heading("附近设备", Back);
        foreach (var peer in devices)
        {
            string hint = "附近可分享";
            if (devices.Count(d => d.Name == peer.Name) > 1) hint += " · " + peer.Id[^Math.Min(peer.Id.Length, 4)..];
            Row("\uE8EA", peer.Name, hint, () =>
            {
                selectedDeviceId = peer.Id;
                localNotice = "";
                Go(View.Home);
            }, RowEnd.Check, selectedDeviceId == peer.Id).Enabled = !scanning && peer.CanConnect;
        }
        if (devices.Count == 0)
            Note(scanning ? "正在搜索附近设备…" : localNotice.Length > 0 ? localNotice : "请开启手机蓝牙和 WLAN，并将华为分享设为可见。");
        FooterButton(scanning ? "正在搜索…" : "重新搜索", async () => await ScanDevicesAsync(), !scanning);
    }

    private void History()
    {
        var items = history.Visible();
        var tools = new List<Tool>();
        if (items.Length > 0) tools.Add(new("\uE74D", "清空记录", () =>
        {
            Ask("清空记录", "已接收的文件会保留。", "清空", () =>
            {
                history.Clear();
                return Task.CompletedTask;
            });
        }));
        Heading("传输记录", Back, tools.ToArray());
        if (items.Length == 0)
            Identity("\uE81C", "暂无传输记录",
                "附近分享的收发记录将在这里显示");
        foreach (var item in items)
        {
            Color ink = item.Result switch
            {
                TransferResult.Completed => theme.Success,
                TransferResult.Failed => theme.Danger,
                _ => theme.Muted
            };
            string date = item.Time.LocalDateTime.ToString(item.Time.LocalDateTime.Date == DateTime.Today ? "HH:mm" : "MM/dd HH:mm");
            Row(item.Incoming ? ShareIcons.Incoming : ShareIcons.Outgoing, item.Name, $"{date} · {item.Route}",
                item.Directory == null ? null : () => OpenFolder(item.Directory), suffix: item.Status, status: ink);
        }
        Note(history.PersistenceFailed ? "无法读取或保存本机记录，请检查权限和存储空间。" : "保留最近 100 条记录。");
        FooterButton("打开接收目录", () => OpenFolder(settings.ReceiveDirectory));
    }

    private void OpenFolder(string directory)
    {
        try
        {
            if (directory == settings.ReceiveDirectory) Directory.CreateDirectory(directory);
            if (!Directory.Exists(directory)) throw new DirectoryNotFoundException();
            Process.Start(new ProcessStartInfo(directory) { UseShellExecute = true });
        }
        catch { note = "无法打开接收目录，请检查文件夹权限。"; Render(true); }
    }
}
