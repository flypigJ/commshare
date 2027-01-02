#requires -Version 7.4
param(
    [string]$ShellRoot = (Join-Path $PSScriptRoot '../..'),
    [string]$OutputDirectory = (Join-Path $PSScriptRoot '../out/QuickSettings'),
    [string]$ToolchainDirectory
)
# Use the existing signed Windhawk distribution and OpenMagicHub lifecycle
# adapter. This script builds a dedicated module, never enables a system mod.
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath $ShellRoot).Path
$out = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $out) { throw 'Choose a fresh tile output directory.' }
if (!$ToolchainDirectory) { $ToolchainDirectory = Join-Path $root 'analysis/implementation/shell/toolchain' }
$toolchain = [IO.Path]::GetFullPath($ToolchainDirectory)
$prepare = Join-Path $root 'scripts/prepare-shell-runtime.ps1'
$buildHost = Join-Path $root 'scripts/build-shell-engine-host.ps1'
if (!(Test-Path -LiteralPath $buildHost) -or !(Test-Path -LiteralPath $prepare)) {
    throw 'Supply the OpenMagicHub shell adapter source tree via -ShellRoot.'
}
& $prepare -ToolchainDirectory $toolchain -ToolchainOnly
$compiler = Join-Path $toolchain 'Compiler/bin/clang++.exe'
$lib = Join-Path $toolchain 'Engine/$R1/64/windhawk.lib'
$src = Join-Path $PSScriptRoot '../src/QuickSettings'
[void][IO.Directory]::CreateDirectory($out)
$identity = Join-Path $out 'ShellBuildIdentity.h'
[IO.File]::WriteAllLines($identity, @('#define WH_MOD_ID L"honor-companion-control-center"','#define WH_MOD_VERSION L"0.1.0"'))
$module = Join-Path $out 'honor-companion-control-center.dll'
$options = @('-std=c++23','-target','x86_64-w64-mingw32','-DUNICODE','-D_UNICODE','-DWINVER=0x0A00',
    '-D_WIN32_WINNT=0x0A00','-DNTDDI_VERSION=0x0A000008','-D__USE_MINGW_ANSI_STDIO=0','-O2','-shared',
    '-DWH_MOD','-include',$identity,'-include','windhawk_api.h',$lib,(Join-Path $src 'CommShare.wh.cpp'),
    '-Wl,--export-all-symbols','-o',$module,'-lole32','-loleaut32','-lruntimeobject','-luser32','-ladvapi32')
& $compiler @options
if ($LASTEXITCODE) { throw 'Quick Settings module compilation failed.' }
@{commShareTileOnly=$true;sha256=(Get-FileHash -LiteralPath $module).Hash} |
    ConvertTo-Json | Set-Content -LiteralPath (Join-Path $out 'build.json')
& $buildHost -ToolchainDirectory $toolchain -OutputDirectory $out
& $prepare -ToolchainDirectory $toolchain -OutputDirectory $out -CommShareTileOnly
$metadata = Join-Path $out 'runtime-manifest.json'
$manifest = Get-Content -LiteralPath $metadata -Raw | ConvertFrom-Json -AsHashtable
$manifest.surface = 'PaginatedGridView'
$manifest.protocol = 2
# PDB identities checked for all four UI methods. Shell file verification is
# deliberately stricter than recognizing a Windows version by name.
$manifest.supportedShellFingerprints = @(
    [ordered]@{build='26300'; revision=10253; controlCenterPdb='B15CD5DCBB24A13A3FF3F3749648DBBF'; files=@(
        @{name='ControlCenter.dll';sha256='4E14BEA4F7ED4F55C6BF99E6821A703CF84FC4C5A5C5080E823547E991C1C87F'},
        @{name='ShellHost.exe';sha256='24CC36EC95054CE4B8CC3570A26D7CD201F8F67657567CCA47863AA08F9C8E12'})},
    [ordered]@{build='26320'; revision=10022; controlCenterPdb='414711975848C341E5A0CF6E4FF8DE0D1'; files=@(
        @{name='ControlCenter.dll';sha256='D04BE19438162A1CA56E9DB84F4842A7679225F8D8FA754525E6BD8472C5BB4E'},
        @{name='ShellHost.exe';sha256='723499D7C310C441755E95C4CE479A397B02BDD68715BC9D1C00E1F4F87D3F5B'})},
    [ordered]@{build='26320'; revision=10137; controlCenterPdb='A61E44F91DDE286870DE6640CE36A1531'; files=@(
        @{name='ControlCenter.dll';sha256='4A36E29B2900F507CB531D19FD5790F1C590D2CF80039BF03842DDC479E29BED'},
        @{name='ShellHost.exe';sha256='D500B39B4F818C4FF3A8C93CFB43E3A4948ACE628504176072BE7039CFB65741'})},
    [ordered]@{build='26320'; revision=10270; controlCenterPdb='AE967B8D6B607219D76C5A2A007ECB2A1'; files=@(
        @{name='ControlCenter.dll';sha256='E13736D46C2BE52DE91F4C95D0C8A2109AF899F399AF5A88B17E31645CCDB3CD'},
        @{name='ShellHost.exe';sha256='D75791C20F003A3061DCE2BBD6150A6E430BA576ACB2F1229721B3BC7CB23DB2'})}
)
$runtime = Join-Path $out 'runtime'
# Windhawk 1.7.3 treats engine Include as an exception to Exclude. The
# module's own Include does not by itself restrict the shared runtime.
$settings = @($manifest.files | Where-Object { $_.path -eq 'Data/Engine/settings.ini' })
if ($settings.Count -ne 1) { throw 'Missing or ambiguous Quick Settings scope.' }
$settingsFile = Join-Path $runtime $settings[0].path
$scope = @('[Settings]','Exclude=*','Include=ShellHost.exe','InjectIntoCriticalProcesses=0',
    'InjectIntoIncompatiblePrograms=0','InjectIntoGames=0')
[IO.File]::WriteAllLines($settingsFile, $scope, [Text.UTF8Encoding]::new($false))
$settings[0].bytes = (Get-Item -LiteralPath $settingsFile).Length
$settings[0].sha256 = (Get-FileHash -LiteralPath $settingsFile).Hash
$source = Join-Path $runtime 'Source/CommShare'
[void][IO.Directory]::CreateDirectory($source)
foreach ($name in 'CommShare.wh.cpp','TileView.h','TileGrid.h','TrayLink.h','NOTICE.md') {
    Copy-Item -LiteralPath (Join-Path $src $name) -Destination $source
}
Copy-Item -LiteralPath $PSCommandPath -Destination $source
# The upstream ZIP contains large, highly similar libraries for several
# architectures. Keep all of them, compressed together in a standard tar.xz.
$archive = 'Source/windhawk-v1.7.3-source'
$original = Join-Path $runtime ($archive + '.zip')
$packed = Join-Path $runtime ($archive + '.tar.xz')
$tar = Join-Path ([Environment]::SystemDirectory) 'tar.exe'
if ((Get-FileHash -LiteralPath $original).Hash -ne $manifest.sourceArchiveSha256) {
    throw 'Windhawk source did not match the verified download.'
}
& $tar -cJf $packed "@$original"
if ($LASTEXITCODE) { throw 'Packing the Windhawk sources failed.' }
$manifest.upstreamSourceSha256 = $manifest.sourceArchiveSha256
$manifest.sourceArchiveSha256 = (Get-FileHash -LiteralPath $packed).Hash
$notices = Join-Path $runtime 'THIRD-PARTY-NOTICES.md'
$noticeText = [IO.File]::ReadAllText($notices)
$noticeText = $noticeText.Replace("$archive.zip", "$archive.tar.xz").Replace(
    "The archive's SHA-256 is", "The upstream ZIP's SHA-256 before lossless repacking is")
[IO.File]::WriteAllText($notices, $noticeText)
foreach ($entry in $manifest.files) {
    if ($entry.path -eq "$archive.zip") { $entry.path = "$archive.tar.xz" }
    if ($entry.path -in "$archive.tar.xz",'THIRD-PARTY-NOTICES.md') {
        $file = Get-Item -LiteralPath (Join-Path $runtime $entry.path)
        $entry.bytes = $file.Length
        $entry.sha256 = (Get-FileHash -LiteralPath $file.FullName).Hash
    }
}
# Do not ship the companion suite's unrelated UI implementations or assets.
$manifest.files = @($manifest.files | Where-Object {
    $_.path -notlike 'Data/Engine/Mods/64/Assets/*' -and (
    $_.path -notlike 'Source/HonorCompanionShell/*' -or
    $_.path -match '/(EngineHost\.cpp|Manage-Shell\.ps1|THIRD-PARTY-NOTICES\.md|build-shell-engine-host\.ps1|prepare-shell-runtime\.ps1)$')
})
foreach ($file in Get-ChildItem -LiteralPath $source -File) {
    $manifest.files += [ordered]@{path='Source/CommShare/'+$file.Name;bytes=$file.Length;sha256=(Get-FileHash $file.FullName).Hash}
}
$manifest | ConvertTo-Json -Depth 9 | Set-Content -LiteralPath $metadata -Encoding UTF8
$check = & (Join-Path $out 'Manage-Shell.ps1') -Action Inspect | ConvertFrom-Json
Write-Output "Built a disabled native tile for $($manifest.supportedShellFingerprints.Count) builds. Local compatibility $($check.adaptation.status)."
