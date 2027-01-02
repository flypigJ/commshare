namespace CommShare.Desktop;

internal sealed class TrayApplication : ApplicationContext
{
    private readonly SharingWindow popup;
    private readonly ShellIndicator network = new();
    private readonly TileChannel? tile;
    private readonly AutoConnectCoordinator autoConnect;
    private readonly Icon appIcon = SignalArtwork.TrayIcon(SystemInformation.SmallIconSize);
    private readonly NotifyIcon tray;
    private readonly TrayMenu menu = new();
    private long dismissedAt;
    private Rectangle dismissClick;
    private Point? menuOrigin;
    private int popupRequest;

    private readonly bool connectAtLogin;
    private readonly RegisteredWaitHandle activation;
    private readonly CancellationTokenSource shutdown = new();
    private readonly Version installed = typeof(TrayApplication).Assembly.GetName().Version!;
    private Task<ReleaseUpdate?>? launchCheck;

    internal TrayApplication(bool atLogin, WaitHandle activate, SharingGrant grant)
    {
        connectAtLogin = atLogin;
        tray = new NotifyIcon { Icon = appIcon, Text = TrayTitle(default), Visible = true };
        var wifi = new WifiRadio();
        popup = new SharingWindow(grant, wifi.EnsureAsync) { Icon = appIcon };
        autoConnect = new AutoConnectCoordinator(
            popup.Settings.ConnectionMode,
            canUseSavedPhone: () => popup.CanUseSavedPhone,
            grantReady: () => popup.IsGrantReady,
            hasActiveSession: () => popup.IsSessionActive,
            startAutoSharing: popup.StartAutoSharing,
            ensureWifi: wifi.EnsureAsync,
            invokeUi: action =>
            {
                if (!popup.IsDisposed && popup.IsHandleCreated)
                {
                    try { popup.BeginInvoke(action); }
                    catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException) { }
                }
            });
        popup.SessionReady += autoConnect.NotifyConnected;
        popup.NetworkChanged += notice => NetworkNotifications.Show(notice, tray, RequestPopup,
            HwCommShare.Independent.ProductStorage.Root);
        popup.SessionEnded += autoConnect.NotifySessionEnd;
        popup.ManualStopRequested += autoConnect.NotifyManualStop;
        popup.ManualStartRequested += autoConnect.NotifyManualStart;
        popup.PairingCompleted += autoConnect.NotifyPairingCompleted;
        popup.LidChanged += autoConnect.NotifyLidChanged;
        popup.CheckNetworkBeforeRetry = autoConnect.Mode == AutoConnectMode.Offline;
        menu.OpenPanel.Click += async (_, _) => await ShowPopupAsync(menuOrigin);
        menu.Offline.Click += async (_, _) => await ToggleOfflineAsync();
        menu.Login.Click += (_, _) =>
        {
            bool enable = !menu.Login.Checked;
            if ((enable && !popup.Settings.TryEnableLoginConnection()) || !LoginConnection.TrySet(enable))
                tray.ShowBalloonTip(3000, "通信共享", "无法更改登录启动设置", ToolTipIcon.Warning);
        };
        menu.RememberRoute.Click += (_, _) =>
        {
            if (!popup.TrySetRememberRoute(!menu.RememberRoute.Checked))
                tray.ShowBalloonTip(3000, "通信共享", "无法保存网络选择设置", ToolTipIcon.Warning);
        };
        menu.CheckUpdates.Click += (_, _) => CheckManually();
        menu.Quit.Click += (_, _) => Exit();
        tray.ContextMenuStrip = menu;
        _ = menu.Handle;
        _ = popup.Handle;
        activation = ThreadPool.RegisterWaitForSingleObject(activate, (_, _) => RequestPopup(),
            null, Timeout.Infinite, executeOnlyOnce: false);
        menu.Opening += (_, _) =>
        {
            // A pending icon lookup must never activate the panel over a newer right-click.
            ++popupRequest;
            menuOrigin = Cursor.Position;
            menu.SetState(autoConnect.Mode, popup.CanUseSavedPhone, LoginConnection.Enabled,
                popup.Settings.RememberedRoute != null, popup.Settings.ConnectAtLogin);
            menu.SetUsage(popup.Usage, popup.IsSessionActive);
            menu.ApplyTheme(PopupTheme.Current);
        };
        tray.MouseClick += async (_, args) =>
        {
            if (args.Button != MouseButtons.Left) return;
            if (popup.Visible) popup.Hide();
            else if (!dismissClick.Contains(Cursor.Position) ||
                Environment.TickCount64 - dismissedAt > SystemInformation.DoubleClickTime)
                await ShowPopupAsync(Cursor.Position);
        };
        popup.Dismissed += () =>
        {
            // Ignore the same click on the tray icon, but allow an immediate
            // reopen after a click somewhere else on the desktop.
            dismissedAt = Environment.TickCount64;
            var size = SystemInformation.DoubleClickSize;
            dismissClick = Rectangle.Inflate(new Rectangle(Cursor.Position, new Size(1, 1)),
                size.Width / 2, size.Height / 2);
        };
        popup.UsageChanged += () =>
        {
            if (menu.Visible) menu.SetUsage(popup.Usage, popup.IsSessionActive);
        };
        popup.TrayStatusChanged += status =>
        {
            network.UpdateSignal(status);
            string text = TrayTitle(status);
            if (tray.Text != text) tray.Text = text;
        };
        if (File.Exists(Path.Combine(AppContext.BaseDirectory, "QuickSettings", "runtime-manifest.json")))
        {
            tile = new TileChannel(() => popup.Tile, OnTileCommand);
            _ = tile.RunAsync();
        }
        popup.ReadyToExit += ExitThread;
        Microsoft.Win32.SystemEvents.UserPreferenceChanged += ThemeChanged;
        Application.Idle += PrepareOnLaunch;
    }

    private async void OnTileCommand(TileCommand command)
    {
        if (popup.IsDisposed || popup.OwnsDialog) return;
        if (command == TileCommand.Open) { await ShowPopupAsync(); return; }
        if (command == TileCommand.Enable && !NpcapSetup.Installed) await ShowPopupAsync();
        await popup.ApplyTileCommandAsync(command);
    }

    private async Task ToggleOfflineAsync()
    {
        var mode = autoConnect.Mode == AutoConnectMode.Offline ? AutoConnectMode.Off : AutoConnectMode.Offline;
        if (!popup.Settings.TrySetMode(mode))
        {
            tray.ShowBalloonTip(3000, "通信共享", "无法保存自动连接设置", ToolTipIcon.Warning);
            return;
        }
        popup.CheckNetworkBeforeRetry = mode == AutoConnectMode.Offline;
        autoConnect.SetMode(mode);
        if (mode == AutoConnectMode.Offline && popup.CanUseSavedPhone && !popup.IsGrantReady)
        {
            await popup.PrepareSharingAsync();
            if (popup.IsGrantReady) autoConnect.NotifyGrantReady();
        }
    }

    private async void PrepareOnLaunch(object? sender, EventArgs args)
    {
        Application.Idle -= PrepareOnLaunch;
        _ = CheckOnLaunchAsync(shutdown.Token);
        if (!connectAtLogin && popupRequest == 0) await ShowPopupAsync();
        if (popup.IsDisposed) return;
        if (connectAtLogin && popup.IsGrantReady && popup.CanUseSavedPhone && popup.Settings.ConnectAtLogin)
            await popup.ConnectSavedPhoneAsync(atLogin: true);
        autoConnect.Start();
    }

    private string TrayTitle(SignalFrame status) => $"{status.TrayText} · v{installed.ToString(2)}";

    private Task<ReleaseUpdate?> FetchUpdateAsync(CancellationToken token) =>
        Task.Run(() => ReleaseUpdate.CheckAsync(installed, token));

    private async Task CheckOnLaunchAsync(CancellationToken token)
    {
        var check = launchCheck = FetchUpdateAsync(token);
        var update = await check;
        if (launchCheck == null || token.IsCancellationRequested || popup.IsDisposed) return;
        launchCheck = null;
        if (update is { Available: true })
            NetworkNotifications.ShowUpdate(update, HwCommShare.Independent.ProductStorage.Root);
    }

    private void CheckManually()
    {
        // Take over an in-flight startup check, so it cannot also show a notification.
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
        var check = launchCheck ?? FetchUpdateAsync(cancel.Token);
        launchCheck = null;
        menu.CheckUpdates.Enabled = false;
        try { UpdateDialog.Show(installed, check, appIcon); }
        finally
        {
            cancel.Cancel();
            if (!menu.IsDisposed) menu.CheckUpdates.Enabled = true;
        }
    }

    private void ThemeChanged(object sender, Microsoft.Win32.UserPreferenceChangedEventArgs args)
    {
        if (!popup.IsDisposed && menu.IsHandleCreated && !menu.IsDisposed)
            menu.BeginInvoke(ApplyTheme);
    }

    private PopupTheme? theme;

    private void ApplyTheme()
    {
        if (popup.IsDisposed || menu.IsDisposed) return;
        var colors = PopupTheme.Current;
        if (colors == theme) return;
        theme = colors;
        menu.ApplyTheme(colors);
        popup.ApplyTheme(colors);
    }

    private void RequestPopup()
    {
        try { popup.BeginInvoke(async () => { if (!popup.IsDisposed && !popup.OwnsDialog && !menu.Visible) await ShowPopupAsync(); }); }
        catch (InvalidOperationException) { } // The tray was closed during activation.
    }

    private async Task ShowPopupAsync(Point? click = null)
    {
        int request = ++popupRequest;
        var tooltip = tray.Text;
        var fallback = click ?? Cursor.Position;
        var icon = Rectangle.Empty;
        try
        {
            icon = await Task.Run(() => ShellLayout.FindAppIcon(tooltip, click))
                .WaitAsync(TimeSpan.FromMilliseconds(click.HasValue ? 50 : 200));
        }
        catch (Exception ex) when (ex is TimeoutException or System.Runtime.InteropServices.COMException
            or InvalidOperationException or UnauthorizedAccessException or ArgumentException or InvalidCastException
            or System.Runtime.InteropServices.InvalidComObjectException or NotSupportedException) { }
        if (popup.IsDisposed || popup.OwnsDialog || request != popupRequest) return;
        if (icon.IsEmpty) icon = new Rectangle(fallback, new Size(1, 1));
        ApplyTheme();
        popup.FitTo(Screen.FromRectangle(icon).WorkingArea, icon);
        popup.ShowAnimated();
    }

    private void Exit()
    {
        popup.Quit();
    }

    protected override void ExitThreadCore()
    {
        activation.Unregister(null);
        Application.Idle -= PrepareOnLaunch;
        shutdown.Cancel();
        shutdown.Dispose();
        Microsoft.Win32.SystemEvents.UserPreferenceChanged -= ThemeChanged;
        tray.Visible = false;
        menu.Dispose();
        tray.Dispose();
        autoConnect.Dispose();
        tile?.Dispose();
        network.Dispose();
        popup.Dispose();
        SignalArtwork.Release();
        appIcon.Dispose();
        base.ExitThreadCore();
    }

}
