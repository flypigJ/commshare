<h1 align="center">
  <img src="src/share/CleanShare.ShareMenu/assets/ShareLogo.png" width="60" alt=""><br>
  HuaweiShare
</h1>

<p align="center">
  在 Windows 电脑和附近的华为手机之间传文件、文件夹和文字。
</p>

<p align="center">
  <a href="https://github.com/flypigJ/HiSuite/releases/latest/download/HiSuite-Setup.exe"><img src="../docs/images/download.svg" alt="下载 HiSuite-Setup.exe（Windows x64）" width="202" height="44"></a><br>
  <a href="https://github.com/flypigJ/HiSuite/releases/latest">版本说明</a>
  · <a href="../README.md">HiSuite 首页</a>
  · <a href="#构建与自检">从源码构建</a>
  · <a href="README.en.md">English</a>
</p>

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="../docs/images/send-dark.png">
    <img src="../docs/images/send-light.png" width="268" hspace="8" vspace="4" alt="已选择附近手机和两个文件">
  </picture>
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="../docs/images/receive-dark.png">
    <img src="../docs/images/receive-light.png" width="268" hspace="8" vspace="4" alt="核对发件设备后选择接收或拒绝">
  </picture>
</p>

<p align="center">
  <sub>发送面板和收件卡片，图中使用示例设备和文件。</sub>
</p>

## 第一次发送

电脑需运行 x64 版 Windows 10（2004 及以上）或 Windows 11，支持蓝牙和 Wi-Fi 直连。手机需支持华为分享。无需安装华为电脑管家。此版本不含远程分享。

华为分享使用 [.NET 10 桌面运行时（Windows x64）](https://dotnet.microsoft.com/download/dotnet/10.0)。如果电脑上还没有，运行 HiSuite 安装器，选择 **下载并安装**，按提示完成微软的安装向导。单独运行华为分享时，也可以从微软下载页手动安装。

1. 打开两端的蓝牙和 WLAN。解锁手机，打开 **华为分享**，按需临时调整可见范围。
2. 从开始菜单打开 **华为分享**。把文件拖入面板，或点 **选择分享内容** 添加文件或文件夹。纯文本可以用 <kbd>Ctrl</kbd> + <kbd>V</kbd> 粘贴，会替换已选文件。
3. 点 **选择附近设备**，选中手机。设备同名时核对列表中的编号末四位。点 **发送**，在手机上确认。
4. 传输完成后，可将手机的可见范围恢复为原来的设置。

> 要从资源管理器直接发送，先将程序放到固定目录，在设置中开启 **资源管理器右键分享**。选中文件后右键选择 **通过华为分享发送**。在 Windows 11 中可到 **显示更多选项** 里找。

## 接收文件

手机上选中照片或文件，点 **分享 → 华为分享**，选择电脑。每次收件都需要手动确认。在电脑的收件卡片上核对设备名称和内容，点 **接收** 或 **拒绝**。等待 30 秒没有回应，程序会拒绝这次请求。

- **文件和文件夹** 默认保存到 `%USERPROFILE%\Downloads\HuaweiShareLocal`。在设置里可以更改接收目录，默认保留文件夹结构。
- **文字** 收到后可以点 **复制文本**。
- **传输记录** 点面板右上角的时钟查看最近 100 条收发记录。清空记录不会删除收到的文件。

<details>
<summary>搜不到设备，或一直在等 Wi-Fi 直连？</summary>

确认电脑已解锁、手机可见，两台设备的蓝牙和 WLAN 都已开启，在 **附近设备** 里点 **重新搜索**。要让手机找到电脑，请在电脑开启 **后台接收附近分享**。

如果面板显示 **等待 Wi-Fi 直连空闲**，先暂停通信共享、无线投屏或移动热点。锁屏、休眠或正在发送时，电脑暂停接收新邀请。

</details>

## 构建与自检

安装 [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)、[PowerShell 7.4 或更高版本](https://github.com/PowerShell/PowerShell/releases) 和 [w64devkit](https://github.com/skeeto/w64devkit/releases)。把含有 `g++.exe` 和 `windres.exe` 的同一个 `bin` 目录加入 PATH。在仓库的 `HuaweiShare` 目录运行以下命令。

```powershell
dotnet run --project .\src\share\CleanShare.Tests\CleanShare.Tests.csproj -c Release
dotnet run --project .\src\share\CleanShare.LiveProbe\CleanShare.LiveProbe.csproj -c Release -- --self-test
.\scripts\publish-huawei-share-single.ps1
```

前面两项使用模拟数据和本机回环。最后一项生成单文件版 `dist\HuaweiShare-Local\HuaweiShare.exe` 和目录版 `dist\HuaweiShare-Local-win-x64`。再次构建可用 `-Name` 指定新名称。打包不会安装菜单或启用开机启动。

---

[反馈问题](https://github.com/flypigJ/HiSuite/issues) · [桌面端](src/share/CleanShare.Desktop/) · [收发组件](src/share/CleanShare.LiveProbe/) · [协议库](src/share/CleanShare/) · [第三方声明](src/share/CleanShare.LiveProbe/THIRD-PARTY-NOTICES.md) · [协议库声明](src/share/CleanShare/THIRD-PARTY-NOTICES.md)

HuaweiShare 是 HiSuite 中独立开发的实验性项目，与华为公司无隶属关系。
