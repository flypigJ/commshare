#requires -Version 7.4
param(
    [Parameter(Mandatory)][string]$WintunDll,
    [string]$Dotnet = 'dotnet',
    [string]$QuickSettingsDirectory,
    [string]$OutputDirectory = (Join-Path $PSScriptRoot '../out/single-file')
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$OutputDirectory = [IO.Path]::GetFullPath($OutputDirectory)
$output = Join-Path $OutputDirectory 'CommShare-Local.exe'
if (Test-Path -LiteralPath $output) { throw "Choose a new output directory. $output already exists." }
$compiler = Join-Path $env:SystemRoot 'Microsoft.NET/Framework64/v4.0.30319/csc.exe'
$desktop = Join-Path $repoRoot 'src/Desktop'
$project = [xml](Get-Content -LiteralPath (Join-Path $desktop 'CommShare.csproj') -Raw)
$version = $project.Project.PropertyGroup.Version
# Windows manifests require four components even for a two-part release name.
$fileVersion = if ($version -match '^\d+\.\d+$') { "$version.0.0" } else { "$version.0" }
$icon = Join-Path $desktop $project.Project.PropertyGroup.ApplicationIcon
$manifest = Join-Path $desktop 'app.manifest'
if (([xml](Get-Content -LiteralPath $manifest -Raw)).assembly.assemblyIdentity.version -ne $fileVersion) {
    throw 'Update the desktop manifest and project version together.'
}

# Always derive the EXE from a clean, complete publish, never an installed copy.
$stage = [IO.Directory]::CreateTempSubdirectory('cs-')
try {
    $payload = Join-Path $stage.FullName 'app'
    & (Join-Path $PSScriptRoot 'Publish.ps1') -WintunDll $WintunDll -Dotnet $Dotnet -NoSymbols -OutputDirectory $payload -QuickSettingsDirectory $QuickSettingsDirectory
    $files = Get-ChildItem -LiteralPath $payload -Recurse -File | Sort-Object FullName
    foreach ($required in 'CommShare.exe','HwCommShare.Independent.exe','WindowsSharingRuntime.exe',
        'wintun.dll','Prepare.ps1','LICENSE','notices/Wintun-LICENSE.txt') {
        if (!(Test-Path -LiteralPath (Join-Path $payload $required) -PathType Leaf)) { throw "Missing $required" }
    }
    Add-Type -Path (Join-Path $PSScriptRoot 'CommSharePacker.cs')
    $resources = [Collections.Generic.List[string]]::new()
    $rows = foreach ($file in $files) {
        $path = [IO.Path]::GetRelativePath($payload, $file.FullName).Replace('\', '/')
        $allowed = ($QuickSettingsDirectory -and $path.StartsWith('QuickSettings/')) -or
            $path -match '^(?:CommShare|HwCommShare\.Independent|WindowsSharingRuntime)\.exe$' -or
            $path -match '^(?:CommShare|HwCommShare\.Independent|WindowsSharingRuntime)\.(?:deps|runtimeconfig)\.json$' -or
            $path -match '^(?:BouncyCastle\.Cryptography|CommShare|CommShare\.RawIp|CryptoCandidate|HwCommShare\.Independent|Microsoft\.Windows\.SDK\.NET|WindowsSharingRuntime|WinRT\.Runtime|wintun)\.dll$' -or
            $path -in 'Prepare.ps1','LICENSE','README.md','README.en.md','notices/BouncyCastle-LICENSE.md',
                'notices/dotnet-LICENSE.txt','notices/dotnet-ThirdPartyNotices.txt','notices/Signal-icons.txt','notices/Wintun-LICENSE.txt'
        if (!$allowed) {
            throw "Unexpected release file $path"
        }
        $hash = (Get-FileHash -LiteralPath $file.FullName).Hash
        $part = Join-Path $stage.FullName $hash
        if (![IO.File]::Exists($part)) {
            [CommSharePacker]::Pack($file.FullName, $part)
            $resources.Add('/resource:"' + $part + '",part.' + $hash)
        }
        "$hash $($file.Length) $path"
    }
    $hashes = Join-Path $stage.FullName 'files.sha256'
    [IO.File]::WriteAllLines($hashes, [string[]]$rows)
    $response = Join-Path $stage.FullName 'resources.rsp'
    [IO.File]::WriteAllLines($response, $resources, [Text.Encoding]::UTF8)
    $metadata = Join-Path $stage.FullName 'Version.cs'
    [IO.File]::WriteAllLines($metadata, [string[]]@(
        "[assembly: System.Reflection.AssemblyVersion(`"$fileVersion`")]"
        "[assembly: System.Reflection.AssemblyInformationalVersion(`"$version`")]"
    ))
    $exe = Join-Path $stage.FullName 'CommShare.exe'
    & $compiler /nologo /target:winexe /platform:x64 /optimize+ /debug- /warnaserror+ /codepage:65001 `
        /reference:System.Windows.Forms.dll `
        "/win32icon:$icon" "/win32manifest:$manifest" "/out:$exe" `
        "@$response" "/resource:$hashes,files.sha256" `
        $metadata (Join-Path $repoRoot 'src/Launcher/Program.cs')
    if ($LASTEXITCODE -ne 0) { throw 'Compiling the Windows launcher failed.' }
    [void][IO.Directory]::CreateDirectory($OutputDirectory)
    [IO.File]::Copy($exe, $output)
    Get-FileHash -LiteralPath $output
}
finally { $stage.Delete($true) }
