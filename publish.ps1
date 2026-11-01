# Produit dist\Vigie.exe : le seul fichier à copier sur une clé USB.
$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    if (Select-String -Path Core\Licensing\LicenseConfig.cs -Pattern 'ApiUrl = ""' -Quiet) {
        Write-Warning 'LicenseConfig.cs est vide : cette version restera en offre Gratuite. Voir docs\MISE-EN-SERVICE-COMPTES.md.'
    }
    dotnet build Vigie.csproj -c Release -nologo -v q
    New-Item -ItemType Directory -Force dist | Out-Null
    Copy-Item bin\Release\net472\Vigie.exe dist\Vigie.exe -Force
    $size = (Get-Item dist\Vigie.exe).Length / 1MB
    'dist\Vigie.exe : {0:N1} Mo' -f $size
}
finally { Pop-Location }
