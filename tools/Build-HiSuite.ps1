#requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$WintunDll,
    [string]$QuickSettingsDirectory,
    [string]$OutputDirectory = (Join-Path $PSScriptRoot '../dist')
)
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$installer = Join-Path $PSScriptRoot 'installer'
$project = Join-Path $installer 'HiSuite.Setup.csproj'
$settings = ([xml][IO.File]::ReadAllText($project)).Project.PropertyGroup
$version = $settings.Version
$destination = [IO.Path]::GetFullPath($OutputDirectory)
$setup = Join-Path $destination 'HiSuite-Setup.exe'
if (Test-Path -LiteralPath $setup) { throw 'Choose a fresh -OutputDirectory.' }

function Assert-SuiteVersion([string]$File) {
    $info = [Diagnostics.FileVersionInfo]::GetVersionInfo($File)
    if ($info.ProductVersion -cne $version -or [version]$info.FileVersion -ne [version]"$version.0.0") {
        throw "Expected HiSuite $version in $File, found $($info.ProductVersion) / $($info.FileVersion)."
    }
}

function Assert-ApplicationPayload([string]$File) {
    Assert-SuiteVersion $File
    $assembly = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes($File))
    $reader = [IO.StreamReader]::new($assembly.GetManifestResourceStream('files.sha256'))
    try { $entries = $reader.ReadToEnd().Trim() -split '\r?\n' }
    finally { $reader.Dispose() }
    $licenseHash = (Get-FileHash -LiteralPath (Join-Path $repo 'LICENSE')).Hash
    if (!($entries -match "^$licenseHash [0-9]+ LICENSE$")) { throw "Missing GPL license in $File" }
    foreach ($entry in $entries) {
        $name = ($entry -split ' ', 3)[2]
        if ($name -match '(^|/)(dotnet\.exe|coreclr\.dll|clrjit\.dll|hostfxr\.dll|hostpolicy\.dll|System\.[^/]+\.dll|Microsoft\.UI\.Xaml.*|Microsoft\.WindowsAppRuntime.*|Microsoft\.WinUI.*)$') {
            throw "Runtime bundled in $File ($name)"
        }
        if (!$name -or $name -match '(^|/)((?:share)?hmsdiscovery|hmscore|hwaccount|hwdistributed|(?:lib)?(?:huks|softbus)|huaweipc)|\.(msi|hap|appx|msix|pfx|p12|key|dpapi|db|log)$') {
            throw "Unexpected component in $File ($name)"
        }
    }
    Write-Host "$([IO.Path]::GetFileName($File)) $version, $($entries.Count) files"
}

# Always build the two public launchers from source in separate, fresh output trees.
$id = 'HiSuite-' + [guid]::NewGuid().ToString('N')
$work = Join-Path $repo "build/$id"
$stage = Join-Path $work 'payload'
$apps = Join-Path $stage 'apps'
[void][IO.Directory]::CreateDirectory($apps)
& (Join-Path $repo 'CommShare/tools/Publish-SingleFile.ps1') -WintunDll $WintunDll -OutputDirectory $apps -QuickSettingsDirectory $QuickSettingsDirectory
& (Join-Path $repo 'HuaweiShare/scripts/publish-huawei-share-single.ps1') -Name $id
[IO.File]::Copy((Join-Path $repo "HuaweiShare/dist/$id/HuaweiShare.exe"), (Join-Path $apps 'HuaweiShare.exe'))
foreach ($app in 'CommShare-Local.exe','HuaweiShare.exe') {
    Assert-ApplicationPayload (Join-Path $apps $app)
}
foreach ($script in 'Install.ps1','Uninstall.ps1','InstallCommon.ps1') {
    Copy-Item -LiteralPath (Join-Path $installer $script) -Destination $stage
}
Copy-Item -LiteralPath (Join-Path $repo 'LICENSE') -Destination $stage

# Bind the exact archive to the WPF launcher. The running installer also
# checks the entry list, file versions and digest before invoking any script.
$zip = Join-Path $work 'payload.zip'
[IO.Compression.ZipFile]::CreateFromDirectory($stage, $zip, [IO.Compression.CompressionLevel]::NoCompression, $false)
$size = (Get-ChildItem -LiteralPath $stage -File -Recurse | Measure-Object -Property Length -Sum).Sum
$metadata = Join-Path $work 'size.txt'
[IO.File]::WriteAllLines($metadata, [string[]]@("$size", (Get-FileHash -LiteralPath $zip).Hash), [Text.Encoding]::ASCII)
$publish = Join-Path $work 'setup'
& dotnet build $project -c Release -o $publish "-p:SizeFile=$metadata" -p:UseSharedCompilation=false --disable-build-servers -v:q
if ($LASTEXITCODE -ne 0) { throw 'WPF installer build failed.' }
$launcher = Join-Path $publish 'HiSuite.Setup.exe'
Assert-SuiteVersion $launcher
$bundle = Join-Path $work 'HiSuite-Setup.exe'
[IO.File]::Copy($launcher, $bundle)
$stream = [IO.File]::Open($bundle, [IO.FileMode]::Append, [IO.FileAccess]::Write)
try {
    $inputZip = [IO.File]::OpenRead($zip)
    try {
        $inputZip.CopyTo($stream)
        $stream.Write([BitConverter]::GetBytes([long]$inputZip.Length))
        $stream.Write([Text.Encoding]::ASCII.GetBytes('HiSuite1'))
    }
    finally { $inputZip.Dispose() }
}
finally { $stream.Dispose() }

# Exercise the embedded unpacker without running the elevated application.
$stub = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes($launcher))
$stub.GetType('HiSuite.Package', $true).GetMethod('Verify').Invoke($null, [string[]]@($bundle))
[void][IO.Directory]::CreateDirectory($destination)
[IO.File]::Copy($bundle, $setup)
Get-FileHash -LiteralPath $setup
