<h1 align="center">
  <img src="src/Desktop/Assets/Firmware/communicationshare.png" width="60" alt=""><br>
  CommShare
</h1>

<p align="center">
  Use your Huawei phone’s mobile data on Windows without turning on its hotspot.
</p>

<p align="center">
  <a href="https://github.com/flypigJ/HiSuite/releases/latest/download/HiSuite-Setup.exe"><img src="../docs/images/download.svg" alt="Download HiSuite-Setup.exe for Windows x64" width="202" height="44"></a><br>
  <a href="../README.en.md">HiSuite home</a>
  · <a href="docs/BUILD.en.md">Build from source</a>
  · <a href="README.md">简体中文</a>
</p>

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="../docs/images/panel-dark.png">
    <img src="../docs/images/panel-light.png" width="268" hspace="8" vspace="4" alt="CommShare tray panel">
  </picture>
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="../docs/images/quick-settings-dark.png">
    <img src="../docs/images/quick-settings-light.png" width="246" hspace="8" vspace="4" alt="Optional Mobile data controls in Win+A">
  </picture>
</p>

## Connect your phone

Your phone needs HarmonyOS 5 or later and support for communication sharing. Your PC must support Bluetooth and Wi-Fi Direct and run an x64 edition of Windows 10 (version 2004 or later) or Windows 11.

CommShare uses the [.NET 10 Desktop Runtime for Windows x64](https://dotnet.microsoft.com/download/dotnet/10.0). If it is missing, choose **下载并安装** (Download and install) in HiSuite or install it manually from Microsoft’s download page. You may also need Npcap the first time you connect.

Six-digit pairing, manual sharing and **Connect when offline** work without Huawei PC Manager or HMS Core on the PC.

1. Unlock your phone. Turn on Bluetooth, Wi-Fi, mobile data and **通信共享** (Communication sharing). Leave Bluetooth settings open.
2. Turn on Bluetooth and Wi-Fi on your PC. Open **通信共享** (CommShare) from Start and approve the administrator prompt.
3. Select your phone on the PC and click **开始配对** (Start pairing). Confirm on your phone. Enter the six-digit code on your PC and click **确认配对** (Confirm pairing).
4. Click **开始共享** (Start sharing). If prompted to install Npcap, select **Download and install**. CommShare resumes the connection after setup.

> CommShare shows up to two phones per page. Use the arrows to see more. For phones with identical names, check the last four digits of the Bluetooth address below each name.
>
> Downloading [Npcap](https://npcap.com/#download) requires internet access. Use Wi-Fi for your first connection if possible.

## Switch networks

The line below the phone name shows the active network. The check mark shows your selection. When you see **电脑使用 Wi-Fi**, your phone is connected and on standby. Keep Wi-Fi on for both devices while using mobile data.

| Panel option | When to use it |
| --- | --- |
| **自动切换** (Automatic, default) | Prefer Wi-Fi. If Wi-Fi loses internet access, CommShare tries your phone and switches back when Wi-Fi recovers. |
| **Wi-Fi** | Keep using the current Wi-Fi network. |
| **移动数据** (Mobile data) | Use your phone now. Look for **电脑使用移动数据** under its name to confirm the switch. |

Right-click the tray icon and enable **记住上次网络选择** (Remember last network choice) to reuse your last manual selection when reconnecting. Automatic network changes leave it intact. This option is off by default. Turning it off restores **Automatic** on the next connection.

The signal bars show the weaker of the phone’s cellular signal and the Wi-Fi Direct link. If only one reading is available, CommShare uses it. On mobile data, a dash means neither reading is available. Five dim bars mean the phone reported zero signal.

To disconnect, right-click the tray icon, select **打开通信共享** (Open CommShare), then click **停止共享** (Stop sharing). To switch phones, select **更换手机** (Change phone) and confirm **清除配对** (Clear pairing) before pairing the new phone.

## Connect automatically after restarting your PC

After pairing, right-click the tray icon. Choose either **无网时连接已配对手机** (Connect when offline) or **同账号自动连接** (Same account), or leave both off.

- **Connect only when offline.** Enable **无网时连接已配对手机**. When you open the lid, wake the PC or lose connectivity, CommShare gives Windows time to reconnect to Wi-Fi before trying your phone.
- **Connect at sign-in.** Turn both modes off and enable **登录后自动连接** (Connect at sign-in). Sign in to Windows and approve the administrator prompt. CommShare will try the last paired phone.
- **Start at sign-in and wait.** With either mode enabled, the sign-in option reads **登录后自动启动** (Start at sign-in). Turn it on to launch CommShare at sign-in and connect when the conditions for your chosen mode are met.

**停止共享** (Stop sharing) and **取消连接** (Cancel connection) pause automatic connections for this run. Click **开始共享** (Start sharing) to resume.

## Optional same-account connections

Both devices must already be signed in to the same Huawei ID. This version checks your local sign-in through the account components of HMS Core `6.9.0.300` on Windows and verifies the paired phone’s identity when connecting. CommShare does not sign you in or register the PC with Huawei’s cloud.

If the tray menu shows **账号未核验 · HMS 9** (Account unverified) or **核验超时 · 手动连接** (Verification timed out), same-account connections pause. You can still pair with a six-digit code and connect manually. Reopen the tray menu to retry verification.

## Manage CommShare in Quick Settings (Win+A)

The HiSuite 1.3 installer includes the optional tile. Local builds default to the tray only. [Builds with the optional tile](docs/BUILD.en.md#optional-wina-tile) prepare the **移动数据** (Mobile data) tile at startup on compatible systems. Press <kbd>Win</kbd> + <kbd>A</kbd> to open Quick Settings. If the tile shows **待配对** (Pairing needed), click the left icon to open CommShare for pairing and driver setup.

- Click the left icon to use mobile data. Click again to switch back to available Wi-Fi and keep your phone on standby. If Wi-Fi is unavailable, sharing stops.
- Click the arrow on the right to check data usage or switch networks. Select **停止共享** (Stop sharing) to disconnect.

<details>
<summary>Which systems support the tile? Can I use the tray alone?</summary>

The tile requires Windhawk 1.7.3 and an external shell adapter. CommShare checks the system files against Windows 11 x64 builds `26300.10253`, `26320.10022`, `26320.10137` and `26320.10270`. It only attempts to load the tile on a match. The first launch may download Microsoft debug symbols.

Use the tray if the files do not match, another Windhawk instance is running or the extension fails to load. Exiting CommShare removes the tile. To use the tray alone, set the environment variable `COMMSHARE_NO_TILE` to `1` before starting CommShare.

</details>

## Updates

From 1.3 onward, both apps check for stable HiSuite releases at startup. Right-click the tray icon and choose **检查更新** (Check for updates). When an update is available, click **查看发布页** (View release) and download `HiSuite-Setup.exe`. Quit both apps before running the installer. CommShare 1.2 and earlier need a one-time manual upgrade after the repository rename.

Keep your settings and pairing data in `%LOCALAPPDATA%\CommShareLocal` when upgrading. Leave these files out of issue reports.

---

[Report an issue](https://github.com/flypigJ/HiSuite/issues) · [Build from source](docs/BUILD.en.md) · [Third-party notices](notices/) · [Icon credits](notices/Signal-icons.txt)

CommShare is part of HiSuite, an independent, experimental project with no affiliation to Huawei.
