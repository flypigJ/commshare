using System.Diagnostics;
using NearbyShare;
using CleanShare.LiveProbe;
using Microsoft.Win32;
using ReleaseUpdate = CommShare.Desktop.ReleaseUpdate;
using UpdateDialog = CommShare.Desktop.UpdateDialog;

namespace CleanShare.Desktop;

internal sealed class ShareTrayContext : ApplicationContext
{
    private readonly ShareSettings settings;
    private readonly TransferHistory history;
    private readonly System.Windows.Forms.Timer channelTimer = new() { Interval = 4000 };
    private string? currentApproval;
    private Task<bool>? pendingConsent;
    private bool receiverPaused, receiverReady, receiverLinkActive;
    private readonly NotifyIcon trayIcon;
    private readonly TrayMenu menu;
    private string receiverStatus = "正在准备附近接收…";
    private readonly ReceiverEngineClient engine;
    private readonly ReceiverSession receiverSession = new();
    private readonly SingleInstanceBridge commandBridge;
    private readonly SynchronizationContext uiContext;

    private IncomingToastForm? toastForm;
    private ShareSendForm? sendForm;
    private Icon? currentIcon;
    private bool exiting;
    private static readonly Version Installed = typeof(ShareTrayContext).Assembly.GetName().Version!;
    private readonly CancellationTokenSource shutdown = new();
    private Task<ReleaseUpdate?>? launchCheck;

    public ShareTrayContext(string[] initialSharePaths, bool openSendWindowOnStart)
    {
        uiContext = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        settings = ShareSettings.Load();
        settings.StartWithWindows = ShareSettings.IsStartupRegistered();
        history = new TransferHistory(Path.Combine(Path.GetDirectoryName(ShareSettings.DefaultPath)!, "transfers.bin"));
        channelTimer.Tick += (_, _) => UpdateChannelAvailability();
        System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged += OnAddressChanged;

        menu = new TrayMenu();
        menu.OpenPanel.Click += (_, _) => ShowSendWindow();
        menu.Nearby.Click += (_, _) => ShowSendWindow(SharePage.Nearby);
        menu.History.Click += (_, _) => ShowSendWindow(SharePage.History);
        menu.Settings.Click += (_, _) => { EnsureSendForm().OpenSettings(); ShowSendWindow(); };
        menu.CheckUpdates.Click += (_, _) => CheckManually();
        menu.Paste.Click += (_, _) => { EnsureSendForm().Paste(); ShowSendWindow(); };
        menu.DirectoryItem.Click += (_, _) =>
        {
            try
            {
                Directory.CreateDirectory(settings.ReceiveDirectory);
                Process.Start(new ProcessStartInfo(settings.ReceiveDirectory) { UseShellExecute = true });
            }
            catch { EnsureToast().ShowError("无法打开接收目录，请检查文件夹权限。"); }
        };
        menu.Opening += (_, _) =>
        {
            menu.Receiving.Checked = settings.ReceivingEnabled;
            menu.Startup.Checked = settings.StartWithWindows;
            menu.Receiving.Enabled = !receiverPaused && !receiverLinkActive && currentApproval == null;
        };
        menu.Receiving.Click += async (_, _) => await ApplyTraySettingAsync(() => settings.ReceivingEnabled = menu.Receiving.Checked, true);
        menu.Startup.Click += async (_, _) => await ApplyTraySettingAsync(() =>
        {
            ShareSettings.ApplyStartupRegistration(menu.Startup.Checked, DesktopEntry.Path);
            settings.StartWithWindows = menu.Startup.Checked;
        });
        menu.Quit.Click += async (_, _) => await ExitAsync();

        currentIcon = ShareIcons.Launcher(SystemInformation.SmallIconSize.Width);
        trayIcon = new NotifyIcon
        {
            Icon = currentIcon,
            Text = $"华为分享 v{Installed.ToString(2)}",
            ContextMenuStrip = menu,
            Visible = true
        };
        trayIcon.MouseClick += (_, e) =>
        {
            if (e.Button != MouseButtons.Left) return;
            if (sendForm is { Visible: true }) sendForm.DismissAnimated();
            else ShowSendWindow(icon: Cursor.Position);
        };
        engine = new ReceiverEngineClient(settings, new ReceiverCallbacks
        {
            OnStateChanged = (state, msg) => PostUi(() =>
            {
                receiverReady = state is "ready" or "busy";
                receiverLinkActive = state == "linking";
                channelTimer.Enabled = state == "busy";
                if (state == "ready")
                {
                    UpdateChannelAvailability();
                    return;
                }
                receiverStatus = state switch
                {
                    "starting" => "正在准备附近接收…",
                    "stopped" => settings.DisplayName + (settings.ReceivingEnabled ? " · 附近接收已暂停" : " · 附近接收已关闭"),
                    _ => msg
                };
                if (state == "stopped" && currentApproval != null)
                {
                    currentApproval = null;
                    toastForm?.DismissPending();
                }
                UpdateTrayIcon(active: false, transferring: false);
                sendForm?.UpdateReceiverSubtitle(receiverStatus);
            }),
            OnIncomingApprovalAsync = HandleIncomingApprovalAsync,
            OnProgress = p => PostUi(() =>
            {
                UpdateTrayIcon(active: true, transferring: true);
                EnsureToast().UpdateProgress(p);
            }),
            OnCompleted = res => PostUi(() =>
            {
                UpdateTrayIcon(active: true, transferring: false);
                currentApproval = null;
                string name = res.Kind == IncomingOfferKind.Text ? "文本" : res.Files.Count switch
                {
                    0 => "文件",
                    1 => Path.GetFileName(res.Files[0].SavedFileName),
                    _ => $"{Path.GetFileName(res.Files[0].SavedFileName)} 等 {res.Files.Count} 项"
                };
                history.Add(new(DateTimeOffset.Now, name, res.SenderOrPeerName, true, TransferResult.Completed, res.OutputDirectory));
                sendForm?.HistoryChanged();
                EnsureToast().ShowCompleted(res);
            }),
            OnFailed = (session, msg) => PostUi(() =>
            {
                if (currentApproval == session) currentApproval = null;
                history.Add(new(DateTimeOffset.Now, "接收文件", "附近设备", true,
                    msg.Contains("取消") ? TransferResult.Cancelled : TransferResult.Failed));
                sendForm?.HistoryChanged();
                UpdateTrayIcon(active: true, transferring: false);
                EnsureToast().ShowError(msg);
            })
        });

        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        SystemEvents.SessionSwitch += OnSessionSwitch;

        commandBridge = new SingleInstanceBridge();
        commandBridge.StartListening(cmd => PostUi(() =>
        {
            if (cmd.Action == "share" && cmd.Paths.Length > 0)
            {
                var form = EnsureSendForm();
                form.AddPaths(cmd.Paths);
                ShowSendWindow();
            }
            else if (cmd.Action == "show")
            {
                ShowSendWindow();
            }
        }));

        SystemEvents.UserPreferenceChanged += OnSystemThemeChanged;

        if (initialSharePaths.Length > 0)
        {
            var form = EnsureSendForm();
            form.AddPaths(initialSharePaths);
            ShowSendWindow();
        }
        else if (openSendWindowOnStart)
        {
            ShowSendWindow();
        }

        _ = InitializeAsync();
        _ = CheckOnLaunchAsync(shutdown.Token);
    }

    private static Task<ReleaseUpdate?> FetchUpdateAsync(CancellationToken token) =>
        Task.Run(() => ReleaseUpdate.CheckAsync(Installed, token));

    private async Task CheckOnLaunchAsync(CancellationToken token)
    {
        var check = launchCheck = FetchUpdateAsync(token);
        var result = await check;
        if (exiting || launchCheck == null) return;
        launchCheck = null;
        // CommShare already sends a system notification when both trays are active.
        if (result is { Available: true }) menu.CheckUpdates.Text = "检查更新 · 有新版本";
    }

    private void CheckManually()
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
        var check = launchCheck ?? FetchUpdateAsync(cancel.Token);
        launchCheck = null;
        menu.CheckUpdates.Enabled = false;
        try
        {
            using var icon = ShareIcons.Launcher(32);
            UpdateDialog.Show(Installed, check, icon);
        }
        finally
        {
            cancel.Cancel();
            if (!menu.IsDisposed) menu.CheckUpdates.Enabled = true;
        }
    }

    private async Task ApplyTraySettingAsync(Action change, bool sync = false)
    {
        bool receiving = settings.ReceivingEnabled;
        bool startup = settings.StartWithWindows;
        try
        {
            change();
            settings.Save();
            if (sync) await SyncReceiverAsync();
        }
        catch
        {
            settings.ReceivingEnabled = receiving;
            settings.StartWithWindows = startup;
            try { settings.Save(); } catch { }
            EnsureToast().ShowError("设置未能应用，请检查接收状态和权限。");
        }
    }

    private async Task InitializeAsync()
    {
        try
        {
            if (exiting) return;
            await SyncReceiverAsync();
        }
        catch
        {
            if (exiting) return;
            receiverStatus = "附近接收不可用，请检查蓝牙和 WLAN。";
            sendForm?.UpdateReceiverSubtitle(receiverStatus);
            UpdateTrayIcon(false, false);
        }
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs args)
    {
        if (args.Mode is PowerModes.Suspend or PowerModes.Resume)
            PostUi(() => SetSession(isSuspended: args.Mode == PowerModes.Suspend));
    }

    private void OnSessionSwitch(object? sender, SessionSwitchEventArgs args)
    {
        if (args.Reason is SessionSwitchReason.SessionLock or SessionSwitchReason.SessionLogoff
            or SessionSwitchReason.ConsoleDisconnect or SessionSwitchReason.RemoteDisconnect)
            PostUi(() => SetSession(isLocked: true));
        else if (args.Reason is SessionSwitchReason.SessionUnlock or SessionSwitchReason.SessionLogon)
            PostUi(() => SetSession(isLocked: false));
    }

    private void SetSession(bool? isLocked = null, bool? isSuspended = null)
    {
        receiverSession.SetSession(isLocked, isSuspended);
        if (receiverSession.Blocked)
        {
            sendForm?.PauseSession();
            if (pendingConsent != null) toastForm?.DismissPending();
        }
    }

    private void OnAddressChanged(object? sender, EventArgs args) => PostUi(UpdateChannelAvailability);

    private void UpdateChannelAvailability()
    {
        if (exiting || !receiverReady || receiverPaused || !settings.ReceivingEnabled)
        {
            channelTimer.Stop();
            return;
        }
        bool busy = ShareHotspot.InUse;
        channelTimer.Enabled = busy;
        receiverStatus = busy ? ShareHotspot.BusyMessage : settings.DisplayName + " · 附近可接收";
        sendForm?.UpdateReceiverSubtitle(receiverStatus);
        UpdateTrayIcon(!busy, false);
    }

    private async Task SyncReceiverAsync()
    {
        if (exiting) return;
        if (receiverPaused) return;
        if (receiverLinkActive || currentApproval != null) throw new InvalidOperationException("请先完成接收。");
        channelTimer.Stop();
        receiverSession.ReceiverChanging();
        if (!settings.ReceivingEnabled)
        {
            await engine.StopAsync();
            receiverStatus = settings.DisplayName + " · 附近接收已关闭";
            UpdateTrayIcon(active: false, transferring: false);
            sendForm?.UpdateReceiverSubtitle(receiverStatus);
            return;
        }
        await engine.StartInProcessAsync(RadioBackendKind.Auto);
    }

    private async Task RequestIntelBoostAsync()
    {
        if (!settings.ReceivingEnabled || receiverPaused || receiverLinkActive || currentApproval != null)
        {
            EnsureToast().ShowError("请先开启附近接收，并等待当前传输完成。");
            return;
        }
        channelTimer.Stop();
        try
        {
            string exe = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "HuaweiShare.exe");
            receiverSession.ReceiverChanging();
            await engine.StartElevatedWorkerAsync(exe, loopbackNoRunAs: false);
            sendForm?.UpdateReceiverSubtitle("正在准备增强广播…");
        }
        catch (Exception ex)
        {
            if (exiting) return;
            await InitializeAsync();
            if (!exiting) EnsureToast().ShowError($"未启用增强广播。{ex.Message}");
        }
    }

    private async Task<bool> HandleIncomingApprovalAsync(IncomingApprovalRequest request, CancellationToken ct)
    {
        int generation = receiverSession.Generation;
        bool CanReceive() => !ct.IsCancellationRequested && !exiting &&
            receiverSession.CanReceive(generation, settings.ReceivingEnabled, receiverPaused);
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        PostUi(async () =>
        {
            try
            {
                if (!CanReceive() || currentApproval != null) { tcs.TrySetResult(false); return; }
                currentApproval = request.SessionId;
                var toast = EnsureToast();
                var decision = toast.ShowPendingApprovalAsync(request, () => engine.CancelActiveTransfer());
                pendingConsent = decision;
                bool accepted = await decision;
                if (pendingConsent == decision) pendingConsent = null;
                if (!CanReceive() || currentApproval != request.SessionId)
                {
                    if (currentApproval == request.SessionId)
                    {
                        currentApproval = null;
                        toast.DismissPending();
                    }
                    tcs.TrySetResult(false);
                    return;
                }
                if (!accepted)
                {
                    currentApproval = null;
                    history.Add(new(DateTimeOffset.Now, request.Kind == IncomingOfferKind.Text ? "文本" : "文件",
                        request.SenderName, true, TransferResult.Declined));
                    sendForm?.HistoryChanged();
                }
                tcs.TrySetResult(accepted);
            }
            catch (Exception ex)
            {
                if (currentApproval == request.SessionId)
                {
                    currentApproval = null;
                    pendingConsent = null;
                }
                tcs.TrySetException(ex);
            }
        });
        using var reg = ct.Register(() =>
        {
            if (tcs.TrySetResult(false))
                PostUi(() =>
                {
                    if (currentApproval != request.SessionId) return;
                    currentApproval = null;
                    toastForm?.DismissPending();
                });
        });
        return await tcs.Task.ConfigureAwait(false);
    }

    private IncomingToastForm EnsureToast()
    {
        if (toastForm == null || toastForm.IsDisposed)
        {
            toastForm = new IncomingToastForm(PopupTheme.Current);
        }
        return toastForm;
    }

    private ShareSendForm EnsureSendForm()
    {
        if (sendForm == null || sendForm.IsDisposed)
        {
            sendForm = new ShareSendForm(
                settings,
                onSettingsChanged: SyncReceiverAsync,
                onRequestIntelBoost: RequestIntelBoostAsync,
                onToggleExplorerMenu: ToggleExplorerMenu,
                isExplorerMenuInstalled: IsExplorerMenuInstalled,
                pauseReceiverForSend: PauseReceiverForSendAsync,
                resumeReceiverAfterSend: ResumeReceiverAfterSendAsync,
                transfers: history);
            sendForm.UpdateReceiverSubtitle(receiverStatus);
        }
        return sendForm;
    }

    private async Task PauseReceiverForSendAsync(CancellationToken ct)
    {
        if (receiverLinkActive || currentApproval != null) throw new InvalidOperationException("请先完成或取消当前接收。");
        ct.ThrowIfCancellationRequested();
        if (ShareHotspot.InUse) { UpdateChannelAvailability(); throw new IOException(ShareHotspot.BusyMessage); }
        channelTimer.Stop();
        receiverPaused = true;
        try
        {
            if (engine.IsRunning)
            {
                receiverSession.ReceiverChanging();
                await engine.StopAsync();
            }
            ct.ThrowIfCancellationRequested();
            if (ShareHotspot.InUse) throw new IOException(ShareHotspot.BusyMessage);
        }
        catch
        {
            await ResumeReceiverAfterSendAsync();
            throw;
        }
    }

    private async Task ResumeReceiverAfterSendAsync()
    {
        receiverPaused = false;
        if (exiting || !settings.ReceivingEnabled) return;
        await SyncReceiverAsync();
    }

    private void ShowSendWindow(SharePage? page = null, Point? icon = null)
    {
        if (receiverSession.Blocked) return;
        var form = EnsureSendForm();
        if (page != null) form.ShowPage(page.Value);
        _ = form.PresentFromTray(icon);
    }

    private bool IsExplorerMenuInstalled()
    {
        string exe = DesktopEntry.Path;
        var st = ExplorerIntegration.Inspect(exe);
        return st.FileContextInstalled && st.DirectoryContextInstalled;
    }

    private void ToggleExplorerMenu(bool enable)
    {
        string exe = DesktopEntry.Path;
        if (enable) ExplorerIntegration.InstallClassicAndSendTo(exe);
        else ExplorerIntegration.RemoveClassicAndSendTo(exe);
        if (IsExplorerMenuInstalled() != enable) throw new IOException("未能更改资源管理器集成。");
    }

    private void OnSystemThemeChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category != UserPreferenceCategory.General) return;
        PostUi(() =>
        {
            var t = PopupTheme.Current;
            menu.ApplyTheme(t);
            toastForm?.ApplyTheme(t);
            sendForm?.ApplyTheme(t);
        });
    }

    private void UpdateTrayIcon(bool active, bool transferring)
    {
        string state = transferring ? "正在接收" : active ? "附近可接收" : receiverStatus;
        string text = $"华为分享 v{Installed.ToString(2)} · {state}";
        trayIcon.Text = text.Length > 60 ? text[..60] : text;
    }

    private void PostUi(Action action) => uiContext.Post(_ => { if (!exiting) action(); }, null);
    private void PostUi(Func<Task> action) => uiContext.Post(async _ => { if (!exiting) await action(); }, null);

    private async Task ExitAsync()
    {
        if (exiting) return;
        exiting = true;
        shutdown.Cancel();
        shutdown.Dispose();
        SystemEvents.UserPreferenceChanged -= OnSystemThemeChanged;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged -= OnAddressChanged;
        channelTimer.Dispose();
        toastForm?.DismissPending();
        commandBridge.Dispose();
        await engine.DisposeAsync();
        trayIcon.Visible = false;
        trayIcon.Dispose();
        menu.Dispose();
        currentIcon?.Dispose();
        toastForm?.Dispose();
        sendForm?.Dispose();
        ExitThread();
    }
}
