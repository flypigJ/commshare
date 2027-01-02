# Publish-time only. The caller must explicitly choose the project's
# code-signing certificate. Never select another publisher's certificate.
function Get-HuaweiSharePublisher {
    [CmdletBinding()]
    param([Parameter(Mandatory)][ValidatePattern('^[0-9A-Fa-f]{40}$')][string]$Thumbprint)
    $cert = Get-Item -LiteralPath "Cert:\CurrentUser\My\$Thumbprint" -ErrorAction Stop
    $purposes = foreach ($extension in $cert.Extensions) {
        if ($extension -is [Security.Cryptography.X509Certificates.X509EnhancedKeyUsageExtension]) {
            foreach ($oid in $extension.EnhancedKeyUsages) { $oid.Value }
        }
    }
    if ($cert.Thumbprint -ne $Thumbprint -or !$cert.HasPrivateKey -or $cert.Subject -eq $cert.Issuer -or
        '1.3.6.1.5.5.7.3.3' -notin $purposes -or !$cert.Verify()) {
        throw 'A valid, trusted publisher code-signing certificate for this project is required.'
    }
    return $cert
}

function Set-HuaweiShareSignature {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][Security.Cryptography.X509Certificates.X509Certificate2]$Publisher,
        [Parameter(Mandatory)][string]$Stage,
        [switch]$Launcher
    )
    $files = @('HuaweiShare.exe')
    if (!$Launcher) {
        $files += @('HuaweiShare.dll',
            'CleanShare.dll', 'CleanShare.LiveProbe.exe', 'CleanShare.LiveProbe.dll',
            'shell-menu\CleanShareMenu.dll', 'shell-menu\CleanShareMenuHost.exe')
    }
    foreach ($file in $files) {
        $path = Join-Path $Stage $file
        if ((Get-Item -LiteralPath $path -ErrorAction Stop).Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw "Cannot sign a link: $file"
        }
        $result = Set-AuthenticodeSignature -LiteralPath $path -HashAlgorithm SHA256 -Certificate $Publisher -ErrorAction Stop
        $signature = Get-AuthenticodeSignature -LiteralPath $path -ErrorAction Stop
        if ($result.Status -ne 'Valid' -or $signature.Status -ne 'Valid' -or
            $signature.SignerCertificate.Thumbprint -ne $Publisher.Thumbprint) {
            throw "Failed to verify the signature for $file"
        }
    }
}
