namespace CleanShare.Desktop;

internal sealed partial class ShareSendForm
{

    internal void OpenSettings() => Go(View.Settings);

    private void Settings()
    {
        Heading("设置", Back);
        Identity("computer.png", settings.DisplayName, receiverStatus.Replace(settings.DisplayName + " · ", ""), () =>
        { deviceDraft = settings.DisplayName; Go(View.Computer); }, receiverStatus.Contains("可接收", StringComparison.Ordinal));
        Row(ShareIcons.Folder, "接收目录", settings.ReceiveDirectory, ChangeDirectory, RowEnd.More);
        StartCard();
        Toggle(ShareIcons.Nearby, "后台接收附近分享", settings.ReceivingEnabled,
            value => settings.ReceivingEnabled = value, restart: true, detail: "每次接收都需手动确认");
        Toggle("\uE838", "保留文件夹结构", settings.PreserveSubdirectories,
            value => settings.PreserveSubdirectories = value, restart: true);
        StartCard();
        Toggle("\uE8A7", "资源管理器右键分享", isExplorerMenuInstalled(), onToggleExplorerMenu);
        Toggle("\uE7E8", "开机自动启动", settings.StartWithWindows, value =>
        {
            ShareSettings.ApplyStartupRegistration(value, DesktopEntry.Path);
            settings.StartWithWindows = value;
        });
        if (!Environment.IsPrivilegedProcess)
            Row("\uE701", "Intel 增强广播", "需管理员授权", async () => await onRequestIntelBoost(), RowEnd.More).Enabled = settings.ReceivingEnabled;
    }

    private readonly Dictionary<string, SwitchSlide> switchSlides = new();

    private void Toggle(string icon, string title, bool current, Action<bool> change, bool restart = false, string detail = "")
    {
        ShareRow? row = null;
        row = Row(icon, title, detail, async () =>
        {
            if (updating) return;
            updating = true;
            try
            {
                change(!current);
                if (!IsPreview) settings.Save();
                if (MotionEnabled && row is { Visible: true, IsDisposed: false })
                {
                    var slide = new SwitchSlide(row.SwitchPosition, !current);
                    switchSlides[title] = slide;
                    row.AnimateSwitch(slide);
                }
                if (restart) await onSettingsChanged();
                note = "";
            }
            catch
            {
                switchSlides.Remove(title);
                try { change(current); if (!IsPreview) settings.Save(); } catch { }
                note = "设置未能生效，请检查权限后重试。";
            }
            finally { updating = false; Render(true); }
        }, RowEnd.Toggle, current);
        row.Enabled = !updating;
        if (switchSlides.TryGetValue(title, out var active))
        {
            if (active.On == current && active.Position != (current ? 1f : 0f) && MotionEnabled)
                row.AnimateSwitch(active);
            else switchSlides.Remove(title);
        }
    }

    private void Computer()
    {
        Heading("本机名称", Back);
        var input = Field("附近设备看到的名称", deviceDraft ?? settings.DisplayName, 32);
        input.TextChanged += (_, _) => deviceDraft = input.Text;
        Note("名称最多 15 个 UTF-8 字节，约 5 个汉字。");
        FooterButton("保存", async () =>
        {
            string name = ShareSettings.ClampUtf8(input.Text, 15);
            if (name != input.Text.Trim())
            {
                note = "请缩短名称并移除特殊控制字符。";
                Render();
                return;
            }
            await SaveReceiverAsync(() => settings.DisplayName = name);
        });
    }

    private async void ChangeDirectory()
    {
        using var picker = new FolderBrowserDialog { SelectedPath = settings.ReceiveDirectory };
        if (Dialog(() => picker.ShowDialog(this)) == DialogResult.OK)
            await SaveReceiverAsync(() => settings.ReceiveDirectory = picker.SelectedPath);
    }

    private async Task SaveReceiverAsync(Action change)
    {
        if (updating) return;
        string originalName = settings.DisplayName, originalDir = settings.ReceiveDirectory;
        updating = true;
        var transition = PageChange.None;
        try
        {
            change();
            settings.Save();
            await onSettingsChanged();
            if (view == View.Computer) transition = PageChange.Back;
            view = View.Settings;
            note = "";
        }
        catch
        {
            settings.DisplayName = originalName;
            settings.ReceiveDirectory = originalDir;
            try { settings.Save(); } catch { }
            note = "保存失败，请检查接收目录和权限。";
        }
        finally { updating = false; Render(change: transition); }
    }
}
