[CmdletBinding()]
param([Parameter(Mandatory)][string]$Directory)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$payload = (Get-Item -LiteralPath $Directory).FullName
$apps = 'HuaweiShare', 'CleanShare.LiveProbe'
# Only the Windows API projections ship alongside the project assemblies.
$required = @(
    'CleanShare.dll', 'Microsoft.Windows.SDK.NET.dll', 'WinRT.Runtime.dll',
    'shell-menu/CleanShareMenu.dll', 'shell-menu/CleanShareMenuHost.exe',
    'shell-menu/AppxManifest.xml', 'shell-menu/Share.ico', 'shell-menu/ShareDark.ico', 'shell-menu/ShareLogo.png',
    'register-cleanshare-menu.ps1', 'Receive.cmd', 'LICENSE', 'README.md', 'THIRD-PARTY-NOTICES.md',
    'dotnet-LICENSE.txt', 'dotnet-ThirdPartyNotices.txt'
    foreach ($app in $apps) { "$app.exe", "$app.dll", "$app.deps.json", "$app.runtimeconfig.json" }
)
foreach ($file in $required) {
    if (!(Test-Path -LiteralPath (Join-Path $payload $file) -PathType Leaf)) { throw "Missing $file" }
}

$prefix = $payload.TrimEnd('\') + '\'
foreach ($file in Get-ChildItem -LiteralPath $payload -Recurse -Force) {
    if ($file.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'No links in package.' }
    if ($file.PSIsContainer) { continue }
    if (!$file.FullName.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) { throw "Not under package: $($file.FullName)" }
    $path = $file.FullName.Substring($prefix.Length).Replace('\', '/')
    if ($path -notin $required) { throw "Unexpected file in package $path" }
    if ($file.Extension -in '.json','.xml','.ps1','.cmd','.md','.txt') {
        $content = [IO.File]::ReadAllText($file.FullName)
        if ($content.IndexOf($root, [StringComparison]::OrdinalIgnoreCase) -ge 0) { throw "Workspace path in $path" }
    }
}

foreach ($app in $apps) {
    $options = (Get-Content -LiteralPath (Join-Path $payload "$app.runtimeconfig.json") -Raw | ConvertFrom-Json).runtimeOptions
    $expected = @('Microsoft.NETCore.App')
    if ($app -eq 'HuaweiShare') { $expected += 'Microsoft.WindowsDesktop.App' }
    $frameworks = @($options.frameworks ?? $options.framework)
    if ($options.tfm -ne 'net10.0' -or $options.includedFrameworks -or
        $frameworks.Count -ne $expected.Count -or (Compare-Object $expected $frameworks.name) -or
        ($frameworks | Where-Object { $_.version -notmatch '^10\.0\.\d+$' })) {
        throw "$app must use the installed .NET 10 frameworks: $($expected -join ', ')"
    }
    $deps = Get-Content -LiteralPath (Join-Path $payload "$app.deps.json") -Raw | ConvertFrom-Json
    if ($deps.runtimeTarget.name -ne '.NETCoreApp,Version=v10.0/win-x64') { throw "Expected win-x64 app: $app" }
}
