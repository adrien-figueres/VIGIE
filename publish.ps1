# Produit dist\Vigie.exe, avec le choix du serveur (Production ou Local) : a ne jamais distribuer.
# -Public retire ce choix et la cle de dev : c'est la version a distribuer.
param([switch]$Public)

$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    dotnet build Vigie.csproj -c Release -nologo -v q "-p:VigiePublic=$($Public.IsPresent.ToString().ToLower())"
    if ($LASTEXITCODE -ne 0) { throw 'Echec de la compilation.' }
    New-Item -ItemType Directory -Force dist | Out-Null
    Copy-Item bin\Release\net472\Vigie.exe dist\Vigie.exe -Force
    $size = (Get-Item dist\Vigie.exe).Length / 1MB
    $kind = if ($Public) { 'version publique' } else { 'avec choix du serveur, a ne pas distribuer' }
    'dist\Vigie.exe : {0:N1} Mo ({1})' -f $size, $kind
}
finally { Pop-Location }
