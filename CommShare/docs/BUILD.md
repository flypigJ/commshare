# 从源码构建 CommShare

[返回首页](../README.md) · [English](BUILD.en.md)

## 构建单文件版

在 Windows x64 上安装 [PowerShell 7.4 或更高版本](https://github.com/PowerShell/PowerShell/releases) 和 [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)。下载 [Wintun 0.14.1](https://www.wintun.net/builds/wintun-0.14.1.zip)，解压到仓库外。下例假设解压目录为 `C:\deps`。

在 CommShare 目录打开 PowerShell 7，运行以下命令。

```powershell
$wintun = 'C:\deps\wintun\bin\amd64\wintun.dll'
.\tools\Publish-SingleFile.ps1 -WintunDll $wintun
```

输出文件为 `out\single-file\CommShare-Local.exe`。脚本会核对 DLL 的 SHA-256，只接受官方压缩包里的 AMD64 版本。再次构建时，用 `-OutputDirectory .\out\build-2` 指定新目录，避免覆盖上一次的结果。

单文件版和目录版均依赖系统安装的 [.NET 10 桌面运行时（Windows x64）](https://dotnet.microsoft.com/download/dotnet/10.0)。运行应用和单文件自测前，请确认已安装该运行时。包内不含 `dotnet.exe`、.NET 运行时或 WinUI。

[Publish-SingleFile.ps1](../tools/Publish-SingleFile.ps1) 先调用 [Publish.ps1](../tools/Publish.ps1) 发布应用及其依赖，再用 Windows 自带的 .NET Framework 编译器把文件和校验清单嵌入[启动程序](../src/Launcher/Program.cs)。内容相同的文件只打包一次。启动器使用 Windows 自带的 LZMS 解压，校验每个文件的长度和 SHA-256，仅恢复缺失或损坏的组件。普通双击时若托盘实例已运行，启动器会直接请求它显示面板。

调试时可以直接生成目录版。保留整个 `out\CommShare-win-x64` 目录，从里面启动 `CommShare.exe`。

```powershell
.\tools\Publish.ps1 -WintunDll $wintun
```

## 可选的 Win+A 磁贴

普通构建只含托盘。带磁贴的构建还需要 OpenMagicHub 工程中的 Shell 适配器和原版 Windhawk 1.7.3 离线工具链。用 `-ShellRoot` 指向包含 `scripts/prepare-shell-runtime.ps1`、`scripts/build-shell-engine-host.ps1` 和 `src/hardware/Shell` 的工程根目录。准备工具链时在 `analysis/implementation/shell/downloads` 放入官方离线包、对应的源代码压缩包和 LICENSE，按适配器脚本的文件名和校验值核对。该外部适配器不随本仓库提供。

```powershell
.\tools\Build-QuickSettings.ps1 -ShellRoot .. -OutputDirectory .\out\QuickSettings
.\tools\Publish-SingleFile.ps1 -WintunDll $wintun -QuickSettingsDirectory .\out\QuickSettings -OutputDirectory .\out\with-tile
.\tests\SingleFile.ps1 -Exe .\out\with-tile\CommShare-Local.exe
```

构建磁贴需要支持 XZ 的 Windows `tar.exe`。构建脚本将校验过的 Windhawk 源码完整重打包为 `Source/windhawk-v1.7.3-source.tar.xz`。清单同时记录上游 ZIP 和随包源码的 SHA-256。

打包过程校验组件清单，不启动系统扩展。用户启动时，原有的授权流程会检查系统版本和两个系统文件的摘要。桌面端只接受同一 Windows 用户、同一会话的系统 ShellHost 请求，执行操作时还会检查前台快速设置窗口。未知版本、符号不匹配或其他 Windhawk 实例占用时使用托盘。

运行 `./tests/QuickSettings/Check.ps1 -ManifestTool <Windows SDK 的 mt.exe 路径>` 可生成模拟会话并检查切换、统计、图标、重排和恢复。测试会在独立 XAML 窗口里生成截图，不启动系统扩展或更改网络。

## 测试

```powershell
.\tests\SingleFile.ps1 -Exe .\out\single-file\CommShare-Local.exe
dotnet run --project tests/RawIp/CommShare.Checks.csproj -c Release
dotnet run --project tests/Connection/ConnectionChecks.csproj -c Release
dotnet run --project tests/Popup/PopupChecks.csproj -c Release -- --check-startup
dotnet run --project tests/Popup/PopupChecks.csproj -c Release -- --check-wake
dotnet run --project tests/Popup/PopupChecks.csproj -c Release -- --check-session
dotnet run --project tests/Popup/PopupChecks.csproj -c Release -- --check-dismiss
dotnet run --project tests/Popup/PopupChecks.csproj -c Release -- --check-tray
dotnet run --project tests/Popup/PopupChecks.csproj -c Release -- --check-indicator .\out\indicator-preview
dotnet run --project tests/Popup/PopupChecks.csproj -c Release -- --check-menu .\out\menu-preview
```

在已解锁的 Windows 桌面上运行 `--check-tray`，它会创建临时托盘图标，用模拟配对数据检查右键菜单和面板是否抢焦点。

第一条命令在临时目录检查打包结果、缓存修复和重复启动。若当前用户无权读取 Windows 防火墙规则，可给脚本加 `-SkipFirewallTest`，跳过依赖该权限的引擎自检。接着分别检查网络转发与选路、连接状态与重连逻辑。`--check-startup` 模拟授权通过、取消和失败，检查面板与托盘的启动时机。`--check-wake` 向隐藏窗口发送模拟开合盖消息，使用模拟网络和共享引擎。验证手机流量是否可用仍需[连接真机](../README.md#第一次连接)。

`--check-session` 用模拟会话验证托盘状态、流量统计和连接失败提示。`--check-dismiss` 检查点击窗口外部后收起面板并保持共享。`--check-indicator` 在独立窗口里模拟任务栏变色与定位延迟，检查图标和点击目标。`--check-menu` 检查托盘菜单和流量显示。后两项会保存截图。

## 源码目录

| 目录 | 用途 |
| --- | --- |
| [Desktop](../src/Desktop/) | 托盘菜单、通信共享面板、自动连接 |
| [Pairing](../src/Pairing/) 和 [Identity](../src/Identity/) | 蓝牙配对和本地设备身份 |
| [Engine](../src/Engine/) | 建立和结束共享会话 |
| [RawIp](../src/RawIp/) | IPv4 转发和网络选择 |

仓库不附带 Npcap、Wintun 或华为 SDK 二进制文件。发布包中包含 Wintun，用户另行安装 [Npcap](https://npcap.com/#download)。再分发前请查阅[第三方许可](../notices/)和[图标来源](../notices/Signal-icons.txt)。
