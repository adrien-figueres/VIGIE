# Produit dist\Vigie.exe, bancs de test compris : a ne pas distribuer.
# -Public retire les bancs de test : c'est la version a distribuer.
# L'exe est signe avec le certificat de signature de code du magasin CurrentUser\My
# (ou celui designe par -CertThumbprint) ; la version publique refuse de sortir sans signature.
# -AutoSigne accepte un certificat auto-signe pour la version publique : Windows affichera un editeur inconnu.
param([switch]$Public, [switch]$AutoSigne, [string]$CertThumbprint)

$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    # Le certificat est choisi avant la compilation : un refus ne laisse rien dans dist.
    $certs = @(Get-ChildItem Cert:\CurrentUser\My -CodeSigningCert |
        Where-Object { $_.HasPrivateKey -and $_.NotAfter -gt (Get-Date) })
    if ($CertThumbprint) { $certs = @($certs | Where-Object Thumbprint -eq $CertThumbprint) }
    if ($certs.Count -gt 1) { throw 'Plusieurs certificats de signature : preciser -CertThumbprint.' }
    $cert = $certs | Select-Object -First 1
    # Un certificat auto-signe ne se distribue que sur demande explicite.
    $selfSigned = $cert -and $cert.Subject -eq $cert.Issuer
    if ($Public -and -not $cert) { throw 'Aucun certificat de signature de code : la version publique doit etre signee.' }
    if ($Public -and $selfSigned -and -not $AutoSigne) { throw 'Certificat auto-signe : refuse pour la version publique, sauf avec -AutoSigne.' }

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
        $note = if ($selfSigned) { ' (auto-signe, editeur inconnu de Windows)' } else { '' }
        "Signe par $($cert.Subject)$note"
    }
    else { 'Aucun certificat de signature de code : exe non signe.' }

    $size = (Get-Item dist\Vigie.exe).Length / 1MB
    $kind = if ($Public) { 'version publique' } else { 'avec bancs de test, a ne pas distribuer' }
    'dist\Vigie.exe : {0:N1} Mo ({1})' -f $size, $kind
}
finally { Pop-Location }
