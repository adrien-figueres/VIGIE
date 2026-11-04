# Produit dist\Vigie.exe, avec le choix du serveur (Production ou Local) : a ne jamais distribuer.
# -Public retire ce choix et la cle de dev : c'est la version a distribuer.
# L'exe est signe avec le certificat de signature de code du magasin CurrentUser\My
# (ou celui designe par -CertThumbprint) ; la version publique refuse de sortir sans signature.
param([switch]$Public, [string]$CertThumbprint)

$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    # Le certificat est choisi avant la compilation : un refus ne laisse rien dans dist.
    $certs = @(Get-ChildItem Cert:\CurrentUser\My -CodeSigningCert |
        Where-Object { $_.HasPrivateKey -and $_.NotAfter -gt (Get-Date) })
    if ($CertThumbprint) { $certs = @($certs | Where-Object Thumbprint -eq $CertThumbprint) }
    if ($certs.Count -gt 1) { throw 'Plusieurs certificats de signature : preciser -CertThumbprint.' }
    $cert = $certs | Select-Object -First 1
    # Un certificat auto-signe sert a tester le circuit, jamais a distribuer.
    $selfSigned = $cert -and $cert.Subject -eq $cert.Issuer
    if ($Public -and -not $cert) { throw 'Aucun certificat de signature de code : la version publique doit etre signee.' }
    if ($Public -and $selfSigned) { throw 'Certificat auto-signe : interdit pour la version publique.' }

    dotnet build Vigie.csproj -c Release -nologo -v q "-p:VigiePublic=$($Public.IsPresent.ToString().ToLower())"
    if ($LASTEXITCODE -ne 0) { throw 'Echec de la compilation.' }
    New-Item -ItemType Directory -Force dist | Out-Null
    Copy-Item bin\Release\net472\Vigie.exe dist\Vigie.exe -Force

    if ($cert) {
        # Horodatage : la signature reste valide apres l'expiration du certificat.
        $sig = Set-AuthenticodeSignature dist\Vigie.exe -Certificate $cert -HashAlgorithm SHA256 `
            -TimestampServer 'http://timestamp.digicert.com'
        # Auto-signe et non approuve : Windows repond UnknownError, mais l'exe est bien signe.
        $ok = $sig.Status -eq 'Valid' -or ($selfSigned -and $sig.Status -eq 'UnknownError')
        if (-not $ok) {
            Remove-Item dist\Vigie.exe -Force
            throw "Signature : $($sig.Status) - $($sig.StatusMessage)"
        }
        $note = if ($selfSigned) { ' (auto-signe, test uniquement)' } else { '' }
        "Signe par $($cert.Subject)$note"
    }
    else { 'Aucun certificat de signature de code : exe non signe.' }

    $size = (Get-Item dist\Vigie.exe).Length / 1MB
    $kind = if ($Public) { 'version publique' } else { 'avec choix du serveur, a ne pas distribuer' }
    'dist\Vigie.exe : {0:N1} Mo ({1})' -f $size, $kind
}
finally { Pop-Location }
