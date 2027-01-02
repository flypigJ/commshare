# Build CommShare from source

[Back to CommShare](../README.en.md) · [简体中文](BUILD.md)

## Build the single EXE

On Windows x64, install [PowerShell 7.4 or later](https://github.com/PowerShell/PowerShell/releases) and the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0). Extract [Wintun 0.14.1](https://www.wintun.net/builds/wintun-0.14.1.zip) outside the repository. This example uses `C:\deps`.

Open PowerShell 7 in the CommShare directory and run these commands.

```powershell
$wintun = 'C:\deps\wintun\bin\amd64\wintun.dll'
.\tools\Publish-SingleFile.ps1 -WintunDll $wintun
```

The resulting file is `out\single-file\CommShare-Local.exe`. The script checks the SHA-256 of the DLL and accepts only the AMD64 build from the official archive. For subsequent builds, pass a new directory such as `-OutputDirectory .\out\build-2` to keep the previous output.

Both builds use the machine-wide [.NET 10 Desktop Runtime for Windows x64](https://dotnet.microsoft.com/download/dotnet/10.0). Install it before running the application or the single-file tests. The package excludes `dotnet.exe`, the .NET runtime and WinUI.

[Publish-SingleFile.ps1](../tools/Publish-SingleFile.ps1) calls [Publish.ps1](../tools/Publish.ps1) to publish the application and its dependencies. It then uses the .NET Framework compiler included with Windows to embed each distinct file once in the [launcher](../src/Launcher/Program.cs). The launcher uses Windows LZMS, verifies each file's length and SHA-256, and repairs only missing or damaged files. A regular double-click signals a running tray instance directly.

For debugging, you can build just the folder. Keep everything in `out\CommShare-win-x64` together and run `CommShare.exe` from there.

```powershell
.\tools\Publish.ps1 -WintunDll $wintun
```

## Optional Win+A tile

Building the tile requires Windows `tar.exe` with XZ support. The build repacks the complete verified Windhawk source tree in `Source/windhawk-v1.7.3-source.tar.xz`. The manifest records SHA-256 hashes for both the upstream ZIP and the bundled archive.

The default build includes the tray. To add a tile, supply the external OpenMagicHub shell adapter and the original Windhawk 1.7.3 offline toolchain. Point `-ShellRoot` to the project containing `scripts/prepare-shell-runtime.ps1`, `scripts/build-shell-engine-host.ps1` and `src/hardware/Shell`. Place the official offline installer, corresponding source zip and LICENSE in that project's `analysis/implementation/shell/downloads` directory using the names and checksums in the preparation script. The adapter is an external build dependency.

```powershell
.\tools\Build-QuickSettings.ps1 -ShellRoot .. -OutputDirectory .\out\QuickSettings
.\tools\Publish-SingleFile.ps1 -WintunDll $wintun -QuickSettingsDirectory .\out\QuickSettings -OutputDirectory .\out\with-tile
.\tests\SingleFile.ps1 -Exe .\out\with-tile\CommShare-Local.exe
```

Packaging verifies the manifest and leaves the extension disabled. At launch the existing approval flow checks the build and both shell binaries. The desktop accepts requests from the Windows ShellHost in the same account and session and only accepts actions from the foreground Quick Settings panel. Other builds, missing symbols and conflicting Windhawk instances leave the tray available.

Run `./tests/QuickSettings/Check.ps1 -ManifestTool <path-to-Windows-SDK-mt.exe>` to verify routing, counters, artwork, reordering and restoration. This renders an isolated XAML fixture and does not activate the extension or change networks.

## Run the tests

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

Run `--check-tray` on an unlocked Windows desktop. It creates a temporary tray icon and uses simulated pairing data to check that opening the panel cannot steal focus from the context menu.

The first command checks the package, cache repair and second launch in a temporary directory. The next two cover packet forwarding, route selection, connection state and reconnection. `--check-startup` simulates approval, cancellation and failure to check when the desktop UI starts. `--check-wake` simulates lid events in a hidden window with a test network and sharing engine. To verify internet access over mobile data, [connect a phone](../README.en.md#connect-your-phone).

`--check-session` tests tray status, byte counts and connection failure hints with simulated sessions. `--check-dismiss` verifies that clicking outside the panel hides it and keeps sharing active. `--check-indicator` simulates background changes and delayed layout queries in an isolated window and verifies the native click target. `--check-menu` checks the tray menu and data usage. The last two checks save screenshots.

If Windows denies access to the firewall rules, use `-SkipFirewallTest` with `SingleFile.ps1` to skip the engine self-test that requires that permission.

## Source layout

| Directory | Contents |
| --- | --- |
| [Desktop](../src/Desktop/) | Tray menu, sharing panel and automatic connections |
| [Pairing](../src/Pairing/) and [Identity](../src/Identity/) | Bluetooth pairing and local device identity |
| [Engine](../src/Engine/) | Sharing session setup and teardown |
| [RawIp](../src/RawIp/) | IPv4 forwarding and network selection |

The repository excludes Npcap, Wintun and Huawei SDK binaries. Release builds include Wintun. Users install [Npcap](https://npcap.com/#download) separately. Review the [third-party notices](../notices/) and [icon sources](../notices/Signal-icons.txt) before redistributing a build.
