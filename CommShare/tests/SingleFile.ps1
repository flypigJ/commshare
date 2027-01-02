#requires -Version 7.4
param([Parameter(Mandatory)][string]$Exe, [switch]$SkipFirewallTest)

# Use the machine-wide x64 Desktop Runtime without an existing app install or pairing.
$ErrorActionPreference = 'Stop'
$source = Get-Item -LiteralPath $Exe
$sandbox = [IO.Directory]::CreateTempSubdirectory('cs-test-')
$download = $sandbox.CreateSubdirectory('下载 Files')
$cache = $sandbox.CreateSubdirectory('cache')
$copy = Join-Path $download.FullName '通信共享 Test.exe'

function Invoke-PackageProcess([string]$Path, [string[]]$Arguments, [int]$ExpectedExit = 0) {
    $start = [Diagnostics.ProcessStartInfo]::new($Path)
    $start.WorkingDirectory = $download.FullName
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.Environment['TEMP'] = $start.Environment['TMP'] = $cache.FullName
    [void]$start.Environment.Remove('DOTNET_ROOT')
    [void]$start.Environment.Remove('DOTNET_ROOT_X64')
    $start.Environment['PATH'] = "$env:SystemRoot\System32;$env:SystemRoot"
    foreach ($arg in $Arguments) { $start.ArgumentList.Add($arg) }
    $child = [Diagnostics.Process]::Start($start)
    try {
        $stdout = $child.StandardOutput.ReadToEndAsync()
        $stderr = $child.StandardError.ReadToEndAsync()
        if (!$child.WaitForExit(45000)) { $child.Kill($true); throw "Timeout checking $Path" }
        if ($child.ExitCode -ne $ExpectedExit) {
            throw "Unexpected exit $($child.ExitCode) from $Path. $($stderr.Result) $($stdout.Result)"
        }
    }
    finally { $child.Dispose() }
}

try {
    $source.CopyTo($copy) | Out-Null
    # Exercise activation with a private event even if the real tray is open.
    $launcher = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes($copy))
    $hostCheck = $launcher.GetType('Program').GetMethod('InstalledHost', [Reflection.BindingFlags]'Static,NonPublic')
    $dotnet = $hostCheck.Invoke($null, $null)
    if (!$dotnet) { throw 'Install the .NET 10 Desktop Runtime for Windows x64 before running package checks.' }
    $runtimeCheck = $launcher.GetType('Program').GetMethod('HasRuntime', [Reflection.BindingFlags]'Static,NonPublic')
    if ($runtimeCheck.Invoke($null, @($cache.FullName, 'Microsoft.WindowsDesktop.App', 'System.Windows.Forms.dll'))) {
        throw 'The launcher accepted an absent desktop runtime.'
    }
    $activate = $launcher.GetType('Program').GetMethod('ActivateExisting', [Reflection.BindingFlags]'Static,NonPublic')
    $testName = 'Local\CommShareLocal.Test.' + [guid]::NewGuid().ToString('N')
    if ($activate.Invoke($null, @($testName))) { throw 'Signaled a missing desktop.' }
    $receiver = [Threading.EventWaitHandle]::new($false, 'AutoReset', $testName)
    try {
        if (!$activate.Invoke($null, @($testName)) -or !$receiver.WaitOne(1000)) {
            throw 'Launcher did not notify the existing desktop.'
        }
    } finally { $receiver.Dispose() }
    Write-Output 'Isolated launcher activation passed.'
    Invoke-PackageProcess $copy '--check-package'
    $roots = @(Get-ChildItem -LiteralPath (Join-Path $cache.FullName 'CommShareLocal/runtime') -Directory)
    if ($roots.Count -ne 1 -or $roots[0].Name -notmatch '^[0-9A-F]{24}$') { throw 'Expected one isolated build cache.' }
    $app = $roots[0].FullName
    $framework = Get-ChildItem -LiteralPath $app -Recurse -File | Where-Object {
        $_.Name -match '^(dotnet\.exe|(?:hostfxr|hostpolicy|coreclr|clrjit|System\..+|Microsoft\.UI\.Xaml|Microsoft\.WindowsAppRuntime.*)\.dll)$'
    }
    if ($framework) { throw "Bundled framework components: $($framework.Name -join ', ')" }
    foreach ($entry in 'CommShare','WindowsSharingRuntime','HwCommShare.Independent') {
        $config = (Get-Content -LiteralPath (Join-Path $app "$entry.runtimeconfig.json") -Raw | ConvertFrom-Json).runtimeOptions
        $references = @($config.framework) + @($config.frameworks)
        if ($config.includedFrameworks -or !($references | Where-Object { $_.name -eq 'Microsoft.NETCore.App' -and $_.version -like '10.0.*' }) -or
            ($entry -eq 'CommShare' -and !($references | Where-Object { $_.name -eq 'Microsoft.WindowsDesktop.App' -and $_.version -like '10.0.*' }))) {
            throw "Invalid framework references for $entry."
        }
    }
    Write-Output "Verified framework-dependent payload using $dotnet."
    $vendor = Get-ChildItem -LiteralPath $app -Recurse -File | Where-Object {
        $_.Name -match '^((?:Share)?HmsDiscovery|hmscore_.*|HWAccountSdk|(?:lib)?huks.*|HwDistributed.*|(?:lib)?softbus.*)\.(dll|exe)$'
    }
    if ($vendor) { throw "Unexpected Huawei runtime files in the standalone package: $($vendor.Name -join ', ')" }
    $desktop = Join-Path $PSScriptRoot '../src/Desktop'
    $version = ([xml](Get-Content -LiteralPath (Join-Path $desktop 'CommShare.csproj') -Raw)).Project.PropertyGroup.Version
    $fileVersion = ([xml](Get-Content -LiteralPath (Join-Path $desktop 'app.manifest') -Raw)).assembly.assemblyIdentity.version
    foreach ($artifact in $copy, (Join-Path $app 'CommShare.exe'), (Join-Path $app 'CommShare.dll')) {
        $info = [Diagnostics.FileVersionInfo]::GetVersionInfo($artifact)
        if ($info.ProductVersion -ne $version -or $info.FileVersion -ne $fileVersion) {
            throw "Unexpected version on $artifact ($($info.ProductVersion), $($info.FileVersion))."
        }
    }
    Write-Output "Verified CommShare $version ($fileVersion) in the launcher and desktop."
    $manifest = Get-Content -LiteralPath (Join-Path $app 'Prepare.ps1') -Raw
    $tileRoot = Join-Path $app 'QuickSettings'
    $tileEntries = [regex]::Matches($manifest, ",@\('((?:runtime/[\w.+/-]+)|Manage-Shell\.ps1|runtime-manifest\.json)','([0-9A-F]{64})'\)")
    if (Test-Path -LiteralPath $tileRoot) {
        $tile = Get-Content -LiteralPath (Join-Path $tileRoot 'runtime-manifest.json') -Raw | ConvertFrom-Json
        if ($tile.surface -ne 'PaginatedGridView' -or $tile.protocol -ne 2 -or !$tile.commShareTileOnly -or
            !$tile.initialModDisabled -or $tileEntries.Count -ne ($tile.files.Count + 2)) {
            throw 'Unexpected or incomplete Quick Settings package.'
        }
        foreach ($entry in $tileEntries) {
            $path = Join-Path $tileRoot $entry.Groups[1].Value
            if ((Get-FileHash -LiteralPath $path).Hash -ne $entry.Groups[2].Value) { throw "Hash mismatch: $path" }
        }
        $cfg = Get-Content -LiteralPath (Join-Path $tileRoot 'runtime/Data/Engine/Mods/honor-companion-control-center.ini') -Raw
        if ($cfg -notmatch '(?m)^Disabled=1\r?$' -or $cfg -notmatch '(?m)^Include=ShellHost\.exe\r?$') {
            throw 'Unsafe default shell configuration.'
        }
        $ini = Get-Content -LiteralPath (Join-Path $tileRoot 'runtime/Data/Engine/settings.ini')
        if ($ini[0] -cne '[Settings]') { throw 'Unexpected tile runtime section.' }
        $scope = ConvertFrom-StringData (($ini | Select-Object -Skip 1) -join "`n")
        if ($scope.Exclude -cne '*' -or $scope.Include -cne 'ShellHost.exe') {
            throw 'Tile runtime was not restricted to the Quick Settings host.'
        }
        $archive = Join-Path $tileRoot 'runtime/Source/windhawk-v1.7.3-source.tar.xz'
        if ((Get-FileHash -LiteralPath $archive).Hash -ne $tile.sourceArchiveSha256 -or
            $tile.upstreamSourceSha256 -ne '7DCCE5A390081B8EB241A4661F306E8B3E56B85F26DEF5AAC4B36385783D855F') {
            throw 'Unexpected Windhawk source archive.'
        }
        Write-Output "Verified $($tileEntries.Count) files in the gated native tile package."
    } elseif ($tileEntries.Count) { throw 'Quick Settings payload missing.' }
    $entries = [regex]::Matches($manifest.Split('$tileFiles =')[0], ",@\('([\w.-]+)','([0-9A-F]{64})'\)")
    if (!$entries.Count -or $manifest.Contains('PUBLISH_')) { throw 'Incomplete engine manifest.' }
    foreach ($entry in $entries) {
        $path = Join-Path $app $entry.Groups[1].Value
        if ((Get-FileHash -LiteralPath $path).Hash -ne $entry.Groups[2].Value) { throw "Hash mismatch: $path" }
    }
    Write-Output "Single EXE opened. $($entries.Count) engine files verified."
    # The preparation mode handles only its typed arguments and never opens a tray.
    Invoke-PackageProcess (Join-Path $app 'CommShare.exe') @('--prepare-sharing', 'invalid') 4
    Write-Output 'Invalid preparation request rejected without elevation.'

    # Only damage disposable test files under the new temporary cache.
    $script = Join-Path $app 'Prepare.ps1'
    $expected = (Get-FileHash -LiteralPath $script).Hash
    $corrupt = [IO.File]::ReadAllBytes($script)
    $corrupt[6] = $corrupt[6] -bxor 1
    [IO.File]::WriteAllBytes($script, $corrupt)
    [IO.File]::Delete((Join-Path $app 'CommShare.RawIp.dll'))
    Invoke-PackageProcess $copy '--check-package'
    if ((Get-FileHash -LiteralPath $script).Hash -ne $expected) { throw 'Failed to repair a modified script.' }
    $extra = Join-Path $app 'unlisted.dll'
    [IO.File]::WriteAllText($extra, 'unexpected')
    Invoke-PackageProcess $copy '--check-package' 1
    [IO.File]::Delete($extra)
    Write-Output 'Missing and changed files restored. Unexpected DLL rejected.'

    Invoke-PackageProcess (Join-Path $app 'HwCommShare.Independent.exe') 'self-test'
    Invoke-PackageProcess (Join-Path $app 'WindowsSharingRuntime.exe') '--peer-go-self-test'
    Write-Output 'Pairing and Wi-Fi Direct self-tests passed.'
    if ($SkipFirewallTest) {
        Write-Warning 'Skipped engine --self-test, which reads Windows Firewall rules.'
    } else {
        Invoke-PackageProcess (Join-Path $app 'WindowsSharingRuntime.exe') '--self-test'
        Write-Output 'Engine and Windows Firewall checks passed.'
    }

    $created = $false
    $event = [Threading.EventWaitHandle]::new($false, 'AutoReset', 'Local\CommShareLocal.Desktop.Show', [ref]$created)
    try {
        if ($created) {
            Invoke-PackageProcess (Join-Path $app 'CommShare.exe') @()
            if (!$event.WaitOne(1000)) { throw 'Second launch did not request the existing panel.' }
            Write-Output 'Second launch sent the panel activation signal.'
        } else { Write-Output 'Skipped activation test because CommShare is already running.' }
    }
    finally { $event.Dispose() }
    if (@($download.GetFileSystemInfos()).Count -ne 1) { throw 'Unexpected files next to the single EXE.' }
    Write-Output 'No files created beside the downloaded EXE.'
}
finally { $sandbox.Delete($true) }
