<h1 align="center">
  <img src="src/share/CleanShare.ShareMenu/assets/ShareLogo.png" width="60" alt=""><br>
  HuaweiShare
</h1>

<p align="center">
  Send files, folders and text between a nearby Huawei phone and your Windows PC.
</p>

<p align="center">
  <a href="https://github.com/flypigJ/HiSuite/releases/latest/download/HiSuite-Setup.exe"><img src="../docs/images/download.svg" alt="Download HiSuite-Setup.exe for Windows x64" width="202" height="44"></a><br>
  <a href="https://github.com/flypigJ/HiSuite/releases/latest">Release notes</a>
  · <a href="../README.en.md">HiSuite home</a>
  · <a href="#build-and-test">Build from source</a>
  · <a href="README.md">简体中文</a>
</p>

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="../docs/images/send-dark.png">
    <img src="../docs/images/send-light.png" width="268" hspace="8" vspace="4" alt="Send two files to the selected phone">
  </picture>
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="../docs/images/receive-dark.png">
    <img src="../docs/images/receive-light.png" width="268" hspace="8" vspace="4" alt="Confirm an incoming request within 30 seconds">
  </picture>
</p>

<p align="center">
  <sub>Send and receive panels with sample files and devices.</sub>
</p>

## Send your first file

Use a PC with Bluetooth and Wi-Fi Direct running Windows 10 x64 (version 2004 or later) or Windows 11 x64, and a phone that supports Huawei Share. Huawei PC Manager is optional. This edition supports nearby transfers only.

HuaweiShare uses the [.NET 10 Desktop Runtime for Windows x64](https://dotnet.microsoft.com/download/dotnet/10.0). If it is missing, choose **下载并安装** (Download and install) in HiSuite and complete the Microsoft setup wizard. For a standalone build, you can also install the runtime from Microsoft’s download page.

1. Enable Bluetooth and Wi-Fi on both devices. Unlock the phone, turn on **Huawei Share** and make it visible to nearby devices.
2. Open **华为分享** (HuaweiShare) from Start. Drag files into the panel or click **选择分享内容** (Choose content) to pick files or a folder. Pasting plain text with <kbd>Ctrl</kbd> + <kbd>V</kbd> replaces the file selection.
3. Click **选择附近设备** (Choose nearby device) and select your phone. Check the last four characters of the ID if several devices share a name. Click **发送** (Send) and accept the transfer on your phone.
4. Restore your phone’s previous visibility setting after the transfer.

> For File Explorer integration, keep the app in a permanent folder and enable **资源管理器右键分享** in Settings. Right-click files and choose **Send with Huawei Share**. On Windows 11, try **Show more options** first.

## Receive files

Select photos or files on the phone, tap **Share → Huawei Share** and select the PC. Each transfer requires your approval. Check the sender and contents, then click **接收** (Accept) or **拒绝** (Decline). The app declines unanswered requests after 30 seconds.

- **Files and folders** go to `%USERPROFILE%\Downloads\HuaweiShareLocal` by default. Change the destination in Settings. Folder structure is preserved by default.
- **Text** can be copied with **复制文本** (Copy text).
- **Transfer history** is available via the clock icon. The app keeps the last 100 entries. Clearing the list leaves your files intact.

<details>
<summary>Device missing or waiting for Wi-Fi Direct?</summary>

Unlock the PC, check phone visibility and make sure Bluetooth and Wi-Fi are on. Click **重新搜索** (Search again) in the device list. Enable **后台接收附近分享** (Receive in the background) to let the phone discover your PC.

If the panel says **等待 Wi-Fi 直连空闲**, pause CommShare, wireless projection or your mobile hotspot. New requests are paused while the PC is locked, asleep or sending files.

</details>

## Build and test

Install the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0), [PowerShell 7.4 or later](https://github.com/PowerShell/PowerShell/releases) and [w64devkit](https://github.com/skeeto/w64devkit/releases). Add the `bin` folder containing both `g++.exe` and `windres.exe` to PATH. From the repository’s `HuaweiShare` directory, run the following commands.

```powershell
dotnet run --project .\src\share\CleanShare.Tests\CleanShare.Tests.csproj -c Release
dotnet run --project .\src\share\CleanShare.LiveProbe\CleanShare.LiveProbe.csproj -c Release -- --self-test
.\scripts\publish-huawei-share-single.ps1
```

The first two commands use simulated data and loopback connections. The last produces `dist\HuaweiShare-Local\HuaweiShare.exe` and the portable folder `dist\HuaweiShare-Local-win-x64`. Use `-Name` for a fresh output on subsequent builds. Packaging does not register the menu or enable startup.

---

[Report an issue](https://github.com/flypigJ/HiSuite/issues) · [Desktop](src/share/CleanShare.Desktop/) · [Windows integration](src/share/CleanShare.LiveProbe/) · [Protocol library](src/share/CleanShare/) · [Third-party notices](src/share/CleanShare.LiveProbe/THIRD-PARTY-NOTICES.md) · [Library notices](src/share/CleanShare/THIRD-PARTY-NOTICES.md)

HuaweiShare is part of HiSuite, an independent experimental project with no affiliation with Huawei.
