<h1 align="center">
  <img src="tools/installer/Assets/MultiDevice.png" width="60" alt=""><br>
  HiSuite
</h1>

<p align="center">
  <strong>Introducing HiSuite, with more ways to connect your Huawei devices.</strong>
</p>

<table align="center">
  <tr>
    <td width="50%" align="center" valign="top">
      <img src="HuaweiShare/src/share/CleanShare.ShareMenu/assets/ShareLogo.png" width="36" alt=""><br>
      <strong>HuaweiShare</strong><br>
      Share files, folders and text between your PC and a nearby Huawei phone.
    </td>
    <td width="50%" align="center" valign="top">
      <img src="CommShare/src/Desktop/Assets/Firmware/communicationshare.png" width="36" alt=""><br>
      <strong>CommShare</strong><br>
      Use your phone’s mobile data without a hotspot. Switch back to Wi-Fi when it’s available.
    </td>
  </tr>
  <tr>
    <td width="50%" align="center" valign="top">
      <picture>
        <source media="(prefers-color-scheme: dark)" srcset="docs/images/send-dark.png">
        <img src="docs/images/send-light.png" width="268" alt="HuaweiShare ready to send two files to a nearby phone">
      </picture><br>
      <a href="HuaweiShare/README.en.md">Send and receive files</a>
    </td>
    <td width="50%" align="center" valign="top">
      <picture>
        <source media="(prefers-color-scheme: dark)" srcset="docs/images/panel-dark.png">
        <img src="docs/images/panel-light.png" width="268" alt="CommShare using the phone’s mobile data">
      </picture><br>
      <a href="CommShare/README.en.md">Connect to mobile data</a>
    </td>
  </tr>
</table>

<p align="center"><sub>One installer, two independent tray apps. Screens show a sample device.</sub></p>

<p align="center">
  <a href="https://github.com/flypigJ/HiSuite/releases/latest/download/HiSuite-Setup.exe"><img src="docs/images/download.svg" alt="Download HiSuite-Setup.exe for Windows x64" width="202" height="44"></a><br>
  <sub>Windows x64 · <a href="https://github.com/flypigJ/HiSuite/releases/latest">Release notes</a>
  · <a href="https://github.com/flypigJ/HiSuite/archive/refs/heads/hisuite.zip">HiSuite source</a>
  · <a href="#build-from-source">Build instructions</a>
  · <a href="README.md">简体中文</a></sub>
</p>

<p align="center">
  This independent project is still experimental. Please <a href="https://github.com/flypigJ/HiSuite/issues/new">report an issue</a> or <a href="https://github.com/flypigJ/HiSuite/compare">open a pull request</a> if you run into compatibility problems.
</p>

## Before you start

Use an x64 PC with Bluetooth and Wi-Fi Direct running Windows 10 (version 2004 or later) or Windows 11. Enable Bluetooth and Wi-Fi on both devices. CommShare also requires a phone that supports communication sharing and runs HarmonyOS 5 or later.

**Both apps work without Huawei PC Manager or HMS Core. Confirm each incoming transfer on the PC.**

## Install or upgrade

1. Download [HiSuite-Setup.exe](https://github.com/flypigJ/HiSuite/releases/latest/download/HiSuite-Setup.exe), run it and approve the administrator prompt. The installer uses WPF built into Windows. No WinUI installation is required.
2. Click **安装** (Install). If the [.NET 10 Desktop Runtime for Windows x64](https://dotnet.microsoft.com/download/dotnet/10.0) is missing, choose **下载并安装** (Download and install) or **取消** (Cancel). After confirmation, HiSuite downloads the installer from Microsoft, verifies it and opens the setup wizard. Finish the wizard to resume installation.
3. By default, you can open **华为分享** or **通信共享** from the Start menu. The install folder is `%ProgramFiles%\HiSuiteLocal`.

To upgrade from CommShare 1.2 or earlier, turn off the old app’s login option and exit it from the tray. Download the latest installer manually for this upgrade. Earlier builds use the old repository URL and cannot follow the redirect. You may need to pair again.

<details>
<summary>Preview the installer and the optional .NET download</summary>

<p align="center">
  <img src="docs/images/setup.png" width="500" alt="HiSuite installer with Start menu shortcuts enabled"><br>
  <img src="docs/images/setup-runtime.png" width="500" alt="Download and install the .NET Desktop Runtime or cancel">
</p>

</details>

From 1.3 onward both apps check GitHub for stable releases. Right-click either tray icon, select **检查更新** (Check for updates) and click **查看发布页** (View release). Finish transfers, quit both apps and run the new installer to update them together.

To uninstall, first turn off any login and File Explorer shortcuts you enabled. Quit both apps and remove **HiSuite** in Windows Settings. Your files and preferences are retained.

## HuaweiShare

### Send from your PC

1. Unlock the phone, turn on **Huawei Share** and make the phone visible to nearby devices.
2. Open **华为分享** (HuaweiShare) from Start and drag in your files. To send a folder, click **选择分享内容 → 选择文件夹** (Choose content → Choose folder). To send text, press <kbd>Ctrl</kbd> + <kbd>V</kbd>. Pasting text replaces the file selection.
3. Click **选择附近设备** (Choose nearby device), select your phone, check the files and click **发送** (Send). Accept the transfer on the phone.

To send directly from File Explorer, enable **资源管理器右键分享** in Settings. Right-click a file and choose **Send with Huawei Share**. On Windows 11, you may need to click **Show more options** first.

### Receive on your PC

Leave **后台接收附近分享** (Receive in the background) enabled. On the phone, select photos or files, tap **Share → Huawei Share** and pick the PC. Check the sender on the PC and click **接收** (Accept) or **拒绝** (Decline). Unanswered requests expire after 30 seconds.

Files go to `%USERPROFILE%\Downloads\HuaweiShareLocal` by default. Click the clock to see recent transfers or the gear to change the destination. Clearing history leaves downloaded files intact.

> Transfers are local. This edition has no remote sharing, cloud relay or cloud device registration. If the app is waiting for Wi-Fi Direct, pause CommShare, wireless projection or your mobile hotspot and try again.

[View the receive prompt and HuaweiShare build instructions](HuaweiShare/README.en.md)

## CommShare

1. Unlock your phone. Turn on mobile data and **通信共享** (Communication sharing), then leave Bluetooth settings open.
2. Open **通信共享** (CommShare) from Start and approve the administrator prompt. Select the phone and click **开始配对** (Start pairing). Confirm on the phone and enter its six-digit code on the PC.
3. Click **开始共享** (Start sharing). If [Npcap](https://npcap.com/#download) is missing, choose **下载并安装** (Download and install). You need internet access for the download.

| Mode | How the PC connects |
| --- | --- |
| **自动切换** (Automatic, default) | Prefer Wi-Fi, switch to mobile data if Wi-Fi loses internet access, then switch back when it recovers. |
| **Wi-Fi** | Keep using Wi-Fi with the phone on standby. |
| **移动数据** (Mobile data) | Use the phone’s data plan. Leave Wi-Fi on for both devices. |

To disconnect, open CommShare from the tray and click **停止共享** (Stop sharing). [Learn about offline connections, signal strength and the Win+A tile](CommShare/README.en.md).

## Build from source

Install the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) and [PowerShell 7.4 or later](https://github.com/PowerShell/PowerShell/releases). From the repository root, compile the apps and tests.

```powershell
dotnet build .\HiSuite.slnx -c Release -m:1
```

To build the combined installer, put [Wintun 0.14.1](https://www.wintun.net/builds/wintun-0.14.1.zip) outside the repository, add [w64devkit](https://github.com/skeeto/w64devkit/releases) to PATH and run [Build-HiSuite.ps1](tools/Build-HiSuite.ps1).

```powershell
.\tools\Build-HiSuite.ps1 -WintunDll 'C:\deps\wintun\bin\amd64\wintun.dll'
```

The result is `dist\HiSuite-Setup.exe`. The default build includes the tray apps. To match the release with its optional Win+A tile, [build the tile](CommShare/docs/BUILD.en.md#optional-wina-tile) and pass its output directory as `-QuickSettingsDirectory`. Use `-OutputDirectory` for a fresh build. You can also build each app separately.

| App | Additional dependency | Output |
| --- | --- | --- |
| [HuaweiShare](HuaweiShare/README.en.md#build-and-test) | w64devkit | `HuaweiShare\dist\HuaweiShare-Local\HuaweiShare.exe` |
| [CommShare](CommShare/docs/BUILD.en.md) | Wintun 0.14.1 (AMD64) | `CommShare\out\single-file\CommShare-Local.exe` |

<details>
<summary>Run offline checks</summary>

After building, run these commands from the same directory. They use simulated state or loopback connections and require no phone or sign-in.

```powershell
dotnet run --project HuaweiShare/src/share/CleanShare.Tests/CleanShare.Tests.csproj -c Release --no-build
dotnet run --project HuaweiShare/src/share/CleanShare.LiveProbe/CleanShare.LiveProbe.csproj -c Release --no-build -- --self-test
dotnet run --project CommShare/tests/Connection/ConnectionChecks.csproj -c Release --no-build
dotnet run --project CommShare/tests/PairedLink/PairedLink.csproj -c Release --no-build
dotnet run --project CommShare/tests/Popup/PopupChecks.csproj -c Release --no-build -- --check-startup
```

</details>

## License

Original HiSuite code is licensed under the [GNU General Public License, version 3 only](LICENSE) (`GPL-3.0-only`). Third-party components, marks and artwork remain the property of their respective owners. See the [HuaweiShare notices](HuaweiShare/src/share/CleanShare.LiveProbe/THIRD-PARTY-NOTICES.md), [CommShare notices](CommShare/notices/) and [icon credits](CommShare/notices/Signal-icons.txt).

## No Anthropic · Maintainers’ statement

The maintainers oppose the use of this project’s code by Anthropic, its affiliates and anyone acting on their behalf. We ask that you refrain from scraping, compiling or supplying code and documentation from this repository to train, fine-tune or evaluate Claude or other models for those parties.

This non-binding statement supports the [No Anthropic](https://github.com/48ytw4q7zg-sudo/all_license_na) initiative. HiSuite has not adopted its custom license. All rights granted by GPLv3 remain unchanged.

---

[Report an issue](https://github.com/flypigJ/HiSuite/issues) · [HuaweiShare](HuaweiShare/README.en.md) · [CommShare](CommShare/README.en.md) · [简体中文](README.md)

HiSuite is an independent community project with no affiliation with Huawei.
