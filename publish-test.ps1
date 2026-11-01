# Produit dist\test\Vigie.exe, branche sur l'API de dev (Docker local). Ne jamais le distribuer.
# Une copie du projet est compilee : LicenseConfig.cs reste vide dans les sources.
param(
    [string] $ApiUrl = 'http://localhost:8082/api/vigie/v1',
    # Cle publique de dev, associee a LICENSE_SIGNING_KEY dans app/.env.local.
    [string] $PublicKey = 'ERrH2m88nApqjaaWHGFLcb9i/tOYR9/sR5mJh0mwxLwmoSwjF23eIfItpMDylw3RA9qJtvXdkGXTb0OjMbTsSw=='
)
$ErrorActionPreference = 'Stop'
$utf8 = New-Object System.Text.UTF8Encoding($false)
$copy = Join-Path $env:TEMP 'vigie-test-build'
Push-Location $PSScriptRoot
try {
    if (Test-Path $copy) { Remove-Item $copy -Recurse -Force }
    robocopy . $copy /E /XD bin obj dist /NFL /NDL /NJH /NJS /NP | Out-Null
    $config = Join-Path $copy 'Core\Licensing\LicenseConfig.cs'
    $text = [IO.File]::ReadAllText($config, $utf8).Replace('ApiUrl = ""', "ApiUrl = `"$ApiUrl`"").Replace('PublicKey = ""', "PublicKey = `"$PublicKey`"")
    [IO.File]::WriteAllText($config, $text, $utf8)
    dotnet build (Join-Path $copy 'Vigie.csproj') -c Release -nologo -v q
    if ($LASTEXITCODE -ne 0) { throw 'Compilation en echec.' }
    New-Item -ItemType Directory -Force dist\test | Out-Null
    Copy-Item (Join-Path $copy 'bin\Release\net472\Vigie.exe') dist\test\Vigie.exe -Force
    'dist\test\Vigie.exe pret, branche sur ' + $ApiUrl
}
finally { Pop-Location }
