# 附近分享收发组件

此项目为桌面程序提供 Windows 蓝牙发现、Wi-Fi 直连、传输审批及进度报告。正常使用请从 [HuaweiShare](../CleanShare.Desktop/README.md) 打开面板。每次收件都需要手动确认。

在本目录使用 PowerShell 和 .NET 10 SDK 运行离线自检。

```powershell
dotnet run --project .\CleanShare.LiveProbe.csproj -c Release -- --self-test
```

自检使用合成数据和本地回环。实际收发需要兼容的蓝牙和 WLAN 驱动，并需取得对端同意。参见[第三方声明](THIRD-PARTY-NOTICES.md)。
