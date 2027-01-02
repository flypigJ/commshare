# 华为分享 · 附近分享

需要 [.NET 10 桌面运行时（Windows x64）](https://dotnet.microsoft.com/download/dotnet/10.0)。包内不附带 .NET 运行时或 WinUI。若提示缺少运行时，请自行安装 **.NET Desktop Runtime 10.0** 的 Windows x64 版本，再打开程序。

运行 `HuaweiShare.exe` 打开托盘面板。单文件版会在当前用户目录校验和展开组件。若要开启右键菜单或开机启动，请先把程序放到固定位置。

## 发送与接收

1. 在电脑和手机上打开蓝牙与 WLAN，解锁手机并打开华为分享。按需临时调整手机的可见范围，传输完成后恢复。
2. 打开发送面板，选择附近的手机，添加文件或文件夹。可以拖入文件，或按 Ctrl+V 粘贴文本。
3. 核对接收方，点击“发送”，在手机上确认。每次收件都需要在电脑上手动确认。30 秒内未回应，程序会拒绝请求。
4. 默认接收位置为 `%USERPROFILE%\Downloads\HuaweiShareLocal`。在右上角点齿轮可更改接收目录，点时钟可查看传输记录。

通信共享、投屏或热点可能已占用 Wi-Fi 直连通道。请等通道空闲后再试。

本机设置和历史保存在 `%LOCALAPPDATA%\HuaweiShareLocal`。请勿公开设置或历史文件。

## 项目信息

这是 [HiSuite](https://github.com/flypigJ/HiSuite) 的附近分享程序，仅支持附近传输。程序不附带华为 SDK、服务或安装包。

项目自有代码使用 GNU GPL 第 3 版（GPL-3.0-only）。第三方组件和图标的权利归原权利人所有。
