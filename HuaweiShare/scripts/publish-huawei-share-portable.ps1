[CmdletBinding()]
param(
    [ValidatePattern('^[a-zA-Z0-9_-]+$')][string]$Name = 'HuaweiShare-Local-win-x64',
    [ValidatePattern('^[0-9A-Fa-f]{40}$')][string]$CertificateThumbprint,
    [switch]$Force
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$base = Join-Path $root "dist\$Name"
$zip = "$base.zip"
if (((Test-Path -LiteralPath $base) -or (Test-Path -LiteralPath $zip)) -and !$Force) {
    throw 'Choose a fresh -Name or pass -Force to replace a previous package.'
}
$publisher = $null
if ($CertificateThumbprint) {
    . (Join-Path $PSScriptRoot 'huawei-share-signing.ps1')
    $publisher = Get-HuaweiSharePublisher -Thumbprint $CertificateThumbprint
}
$work = Join-Path $root ('build\share-next\publish-' + [guid]::NewGuid().ToString('N'))
$stage = Join-Path $work $Name
$menu = Join-Path $work 'shell-menu'
$dotnet = (Get-Command dotnet.exe -ErrorAction Stop).Source
$sdk = Split-Path -Parent $dotnet
$previous = $env:ArtifactsPath, $env:DOTNET_NOLOGO, $env:DOTNET_CLI_TELEMETRY_OPTOUT

try {
    # Keep each publish separate from working-tree and previous build outputs.
    $env:DOTNET_NOLOGO = '1'
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    $env:ArtifactsPath = Join-Path $work 'obj'
    foreach ($proj in 'src\share\CleanShare.LiveProbe\CleanShare.LiveProbe.csproj', 'src\share\CleanShare.Desktop\CleanShare.Desktop.csproj') {
        $options = @('-m:1','-c','Release','-r','win-x64','--self-contained','false','-o',$stage,'-v:q',
            '-p:UseAppHost=true','-p:UseSharedCompilation=false','-p:DebugType=none','-p:DebugSymbols=false')
        & $dotnet publish (Join-Path $root $proj) @options
        if ($LASTEXITCODE -ne 0) { throw "Failed to publish $proj" }
    }

    & (Join-Path $PSScriptRoot 'build-cleanshare-menu.ps1') -OutputDirectory $menu | Out-Null
    $menuDest = New-Item -Path (Join-Path $stage 'shell-menu') -ItemType Directory
    foreach ($item in 'AppxManifest.xml','CleanShareMenu.dll','CleanShareMenuHost.exe','Share.ico','ShareDark.ico','ShareLogo.png') {
        Copy-Item -LiteralPath (Join-Path $menu $item) -Destination $menuDest.FullName
    }
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'register-cleanshare-menu.ps1') -Destination $stage
    Copy-Item -LiteralPath (Join-Path $root 'src\share\CleanShare.Desktop\README.md') -Destination $stage -Force
    Copy-Item -LiteralPath (Join-Path $root '..\LICENSE') -Destination $stage
    foreach ($notice in 'LICENSE.txt','ThirdPartyNotices.txt') {
        Copy-Item -LiteralPath (Join-Path $sdk $notice) -Destination (Join-Path $stage "dotnet-$notice")
    }
    & (Join-Path $PSScriptRoot 'check-huawei-share-payload.ps1') -Directory $stage
    & (Join-Path $stage 'CleanShare.LiveProbe.exe') --self-test
    if ($LASTEXITCODE -ne 0) { throw 'Offline verification failed.' }
    if ($publisher) { Set-HuaweiShareSignature -Publisher $publisher -Stage $stage }

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [IO.Compression.ZipFile]::CreateFromDirectory($stage, "$stage.zip", [IO.Compression.CompressionLevel]::Optimal, $true)
    [void][IO.Directory]::CreateDirectory((Join-Path $root 'dist'))
    # Preserve the previous build in the staging directory rather than deleting a directory tree.
    foreach ($item in $base, $zip) {
        if (Test-Path -LiteralPath $item) {
            $previousItem = Get-Item -LiteralPath $item -Force
            if (!$Force -or ($previousItem.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
                [IO.Path]::GetDirectoryName($previousItem.FullName) -ne (Join-Path $root 'dist')) { throw "Cannot replace $item" }
            Move-Item -LiteralPath $item -Destination (Join-Path $work ('previous-' + $previousItem.Name))
        }
    }
    # Windows may still hold the just-tested apphost as the self-test exits.
    for ($attempt = 0; ; $attempt++) {
        try { [IO.Directory]::Move($stage, $base); break }
        catch [UnauthorizedAccessException], [IO.IOException] {
            if ($attempt -ge 5 -or (Test-Path -LiteralPath $base) -or !(Test-Path -LiteralPath $stage)) { throw }
            Start-Sleep -Milliseconds 400
        }
    }
    [IO.File]::Move("$stage.zip", $zip)
    Write-Output "PORTABLE_DIR=$base"
    Write-Output "PORTABLE_ZIP=$zip"
    Write-Output "PORTABLE_SHA256=$((Get-FileHash -LiteralPath $zip).Hash)"
}
finally {
    $env:ArtifactsPath, $env:DOTNET_NOLOGO, $env:DOTNET_CLI_TELEMETRY_OPTOUT = $previous
}
