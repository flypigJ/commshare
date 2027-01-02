<h1 align="center">
  <img src="src/Desktop/Assets/Firmware/communicationshare.png" width="60" alt=""><br>
  CommShare
</h1>

<p align="center">
  在 Windows 上使用华为手机的移动数据，无需开启个人热点。
</p>

<p align="center">
  <a href="https://github.com/flypigJ/HiSuite/releases/latest/download/HiSuite-Setup.exe"><img src="../docs/images/download.svg" alt="下载 HiSuite-Setup.exe（Windows x64）" width="202" height="44"></a><br>
  <a href="../README.md">HiSuite 首页</a>
  · <a href="docs/BUILD.md">从源码构建</a>
  · <a href="README.en.md">English</a>
</p>

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="../docs/images/panel-dark.png">
    <img src="../docs/images/panel-light.png" width="268" hspace="8" vspace="4" alt="通信共享托盘面板">
  </picture>
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="../docs/images/quick-settings-dark.png">
    <img src="../docs/images/quick-settings-light.png" width="246" hspace="8" vspace="4" alt="可选的 Win+A 移动数据设置">
  </picture>
</p>

## 第一次连接

手机需支持通信共享，运行鸿蒙 5 或更高版本。电脑需支持蓝牙和 Wi-Fi 直连，运行 x64 版 Windows 10（2004 及以上）或 Windows 11。

通信共享使用 [.NET 10 桌面运行时（Windows x64）](https://dotnet.microsoft.com/download/dotnet/10.0)。缺少时，HiSuite 安装器会提示 **下载并安装**。使用单文件版时，也可以从微软下载页手动安装。首次共享时可能还需要安装 Npcap。

六位码配对、手动共享和**无网时连接已配对手机**都无需在电脑上安装华为电脑管家或 HMS Core。

1. 解锁手机，打开蓝牙、WLAN、移动数据和**通信共享**，停留在蓝牙设置页。
2. 打开电脑的蓝牙和 Wi-Fi，从开始菜单打开 **通信共享**，确认管理员授权。
3. 在电脑上选中手机，点 **开始配对**。在手机上确认后，把手机显示的六位码输入电脑，点 **确认配对**。
4. 点 **开始共享**。若提示缺少 Npcap，选 **下载并安装**，安装完成后会继续连接。

> 搜到多台手机时，每页最多显示两台，可用左右箭头翻页。同名手机可通过名称下方的蓝牙地址末四位区分。
>
> 下载 [Npcap](https://npcap.com/#download) 需要联网，建议在有 Wi-Fi 的地方完成首次连接。

## 切换网络

手机名称下方显示电脑当前使用的网络，勾号表示你选择的模式。看到 **电脑使用 Wi-Fi** 时，手机已连接，正在待命。使用手机流量时，两端的 Wi-Fi 都要保持开启。

| 面板选项 | 什么时候用 |
| --- | --- |
| **自动切换**（默认） | 优先用 Wi-Fi。Wi-Fi 无法上网时尝试切到手机，恢复后自动切回。 |
| **Wi-Fi** | 继续用已连接的 Wi-Fi。 |
| **移动数据** | 立即通过手机上网。切换成功后显示 **电脑使用移动数据**。 |

右键单击托盘图标，开启 **记住上次网络选择**，下次连接时就会沿用上次手动选择的模式。自动切网不会覆盖选择。此选项默认关闭，关闭后下次连接恢复 **自动切换**。

信号格显示手机蜂窝信号和 Wi-Fi 直连强度中较弱的一项。只有一项有读数时显示该项。使用移动数据时，横杠表示暂时没有读数，五格全灰表示手机上报了 0 格。

要断开连接，右键单击托盘图标，选择 **打开通信共享**，再点 **停止共享**。换手机时，点 **更换手机**，确认 **清除配对** 后再与新手机配对。

## 电脑重启后自动连接

配对后，右键单击托盘图标。**无网时连接已配对手机** 和 **同账号自动连接** 只能选一个，也可以都关闭。

- **只在断网时连接**。开启 **无网时连接已配对手机**。开盖、唤醒或断网时，CommShare 会先等 Windows 重连 Wi-Fi，仍无法上网时再尝试连接手机。
- **登录 Windows 时连接**。关闭上述两项后，开启 **登录后自动连接**。登录 Windows 并确认管理员授权后，CommShare 会尝试连接上次配对的手机。
- **按已选条件启动**。启用无网或同账号模式时，登录开关显示为 **登录后自动启动**。打开它，CommShare 会在登录时启动，满足所选条件后再连接。

手动点 **停止共享** 或 **取消连接** 会暂停本次运行中的自动连接。点 **开始共享** 可恢复。

## 同账号自动连接

两端需已登录同一华为账号。当前版本通过 Windows 上安装的 HMS Core `6.9.0.300` 账号组件核验本机登录状态，连接时还要验证已配对手机的身份。CommShare 不代你登录或向华为云注册设备。

若托盘菜单显示 **账号未核验 · HMS 9** 或 **核验超时 · 手动连接**，同账号自动连接会暂停。仍可用六位码配对和手动共享。重新打开托盘菜单可再次核验。

## 在 Win+A 控制中心内管理 CommShare

HiSuite 1.3 安装包包含可选磁贴。自行从源码构建时，默认只含托盘。[带磁贴的构建](docs/BUILD.md#可选的-wina-磁贴)在兼容系统上启动时会准备 **移动数据** 磁贴。按 <kbd>Win</kbd> + <kbd>A</kbd> 打开快速设置。若显示 **待配对**，点左侧图标打开 CommShare，完成配对和驱动安装。

- 点左侧图标优先使用手机流量。再点一次会切回可用的 Wi-Fi，手机转为待命。若 Wi-Fi 不可用，共享会停止。
- 点右侧箭头查看手机和本次流量，或切换上网方式。要断开连接，点 **停止共享**。

<details>
<summary>哪些系统支持磁贴？如何只用托盘？</summary>

磁贴依赖 Windhawk 1.7.3 和外部 Shell 适配器。目前仅在系统文件匹配的 Windows 11 x64 版本 `26300.10253`、`26320.10022`、`26320.10137` 和 `26320.10270` 上尝试启用。首次加载可能需要下载微软的调试符号。

系统版本不匹配、其他 Windhawk 实例正在运行或扩展加载失败时，仍可使用托盘。退出 CommShare 会卸载磁贴。若只想用托盘，启动前将环境变量 `COMMSHARE_NO_TILE` 设为 `1`。

</details>

## 更新

从 1.3 开始，两个应用启动时都会检查 HiSuite 正式版。也可以右键单击托盘图标，选择 **检查更新**。发现新版后点 **查看发布页**，下载 `HiSuite-Setup.exe`。先退出两个应用，再运行安装包。因仓库已改名，CommShare 1.2 及更早版本首次升级需要手动下载。

升级时保留 `%LOCALAPPDATA%\CommShareLocal` 下的设置和配对数据。反馈问题时，请勿上传这些文件。

---

[反馈问题](https://github.com/flypigJ/HiSuite/issues) · [从源码构建](docs/BUILD.md) · [第三方声明](notices/) · [图标来源](notices/Signal-icons.txt)

CommShare 是 HiSuite 中独立开发的实验性项目，与华为公司无隶属关系。
