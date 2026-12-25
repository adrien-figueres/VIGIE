# Construit, teste et, sur demande, publie Vigie. Appele par build.cmd.
#   build.cmd -Essai                               construit et teste, ne publie rien
#   build.cmd correctif | mineure | majeure | 1.2.1  publie une version : commit, push et release GitHub
#   -AutoSigne                                     accepte de publier avec un certificat auto-signe
param([string]$Cible, [switch]$Essai, [switch]$AutoSigne, [string]$CertThumbprint)

$ErrorActionPreference = 'Stop'
$branche = 'master'
$utf8 = New-Object System.Text.UTF8Encoding($false)
$fichierVersion = Join-Path $PSScriptRoot 'Directory.Build.props'
$fichierLisezMoi = Join-Path $PSScriptRoot 'README.md'
$executable = Join-Path $PSScriptRoot 'dist\Vigie.exe'

function Invoke-Outil([string]$Echec, [scriptblock]$Commande) {
    & $Commande
    if ($LASTEXITCODE -ne 0) {
        throw $Echec
    }
}

function Assert-Outil([string]$Nom, [string]$Aide) {
    if (-not (Get-Command $Nom -ErrorAction SilentlyContinue)) {
        throw "$Nom est introuvable. $Aide"
    }
}

function Read-Version {
    $texte = [IO.File]::ReadAllText($fichierVersion)
    if ($texte -notmatch '<Version>(\d+)\.(\d+)\.(\d+)</Version>') {
        throw 'Version illisible dans Directory.Build.props.'
    }
    return New-Object Version ([int]$Matches[1]), ([int]$Matches[2]), ([int]$Matches[3])
}

function Get-NouvelleVersion([Version]$Actuelle, [string]$Demande) {
    switch -Regex ($Demande) {
        '^majeure$' { $nouvelle = New-Object Version ($Actuelle.Major + 1), 0, 1; break }
        '^mineure$' { $nouvelle = New-Object Version $Actuelle.Major, ($Actuelle.Minor + 1), 1; break }
        '^correctif$' {
            $nouvelle = New-Object Version $Actuelle.Major, $Actuelle.Minor, ($Actuelle.Build + 1)
            # Apres le build 99, la mineure augmente et le build repart a 1.
            if ($Actuelle.Build -ge 99) {
                $nouvelle = New-Object Version $Actuelle.Major, ($Actuelle.Minor + 1), 1
            }
            break
        }
        '^\d+\.\d+\.\d+$' { $nouvelle = [Version]$Demande; break }
        default { throw "Cible inconnue : $Demande. Attendu : correctif, mineure, majeure ou une version comme 1.2.1." }
    }
    if ($nouvelle -le $Actuelle) {
        throw "La version $nouvelle doit depasser $Actuelle."
    }
    if ($nouvelle.Major -gt 9 -or $nouvelle.Minor -gt 999 -or $nouvelle.Build -lt 1 -or $nouvelle.Build -gt 99) {
        throw "Version $nouvelle refusee : 9.999.99 au plus, avec un build de 1 a 99."
    }
    return $nouvelle
}

function Format-Version([Version]$Version) {
    return '{0}.{1:000}.{2:00}' -f $Version.Major, $Version.Minor, $Version.Build
}

function Set-Version([Version]$Version) {
    $affichee = Format-Version $Version
    $texte = [IO.File]::ReadAllText($fichierVersion)
    $texte = $texte -replace '<Version>[^<]+</Version>', "<Version>$Version</Version>"
    [IO.File]::WriteAllText($fichierVersion, $texte, $utf8)

    $texte = [IO.File]::ReadAllText($fichierLisezMoi)
    $texte = $texte -replace 'version-\d+\.\d+\.\d+-', "version-$affichee-" -replace 'alt="Version [\d.]+"', "alt=""Version $affichee"""
    [IO.File]::WriteAllText($fichierLisezMoi, $texte, $utf8)
}

function Invoke-Tests {
    # Un avertissement arrete tout : les accolades et les comparaisons de chaines sont controlees ici.
    # Sans compilation incrementale, sinon un avertissement deja vu ne reapparaitrait pas.
    Invoke-Outil 'Echec de la compilation.' { dotnet build Tests\Vigie.Tests.csproj -c Release -nologo -v q --no-incremental -warnaserror }
    Invoke-Outil 'Des tests echouent.' { & .\Tests\bin\Release\net472\Vigie.Tests.exe }
}

function Assert-Publication {
    Assert-Outil 'git' 'Installez Git.'
    Assert-Outil 'gh' 'Installez GitHub CLI.'
    if ((git branch --show-current) -ne $branche) {
        throw "La publication part de la branche $branche."
    }
    if (git status --porcelain) {
        throw 'Des modifications ne sont pas validees : faites un commit avant de publier.'
    }
    Invoke-Outil 'GitHub est injoignable.' { git fetch --quiet origin $branche }
    if ((git rev-list --count "HEAD..origin/$branche") -ne '0') {
        throw "La branche $branche est en retard sur GitHub."
    }
    if ((git remote get-url origin) -notmatch 'github\.com[/:](.+?)(\.git)?$') {
        throw 'Le depot distant n''est pas sur GitHub.'
    }
    $depot = $Matches[1]
    Invoke-Outil "Le compte de GitHub CLI n'a pas acces a $depot (gh auth login ou gh auth switch)." { gh repo view $depot --json name | Out-Null }
    return $depot
}

Push-Location $PSScriptRoot
try {
    Assert-Outil 'dotnet' 'Installez le SDK .NET.'
    if ($Essai -eq [bool]$Cible) {
        throw 'Usage : build.cmd -Essai, ou build.cmd correctif | mineure | majeure | 1.2.1'
    }

    if ($Essai) {
        Invoke-Tests
        & .\publish.ps1 -CertThumbprint $CertThumbprint
        "Essai reussi, version $(Format-Version (Read-Version)). Rien n'a ete publie."
        return
    }

    $depot = Assert-Publication
    $ancienne = Read-Version
    $nouvelle = Get-NouvelleVersion $ancienne $Cible
    $affichee = Format-Version $nouvelle
    $validee = $false
    try {
        Set-Version $nouvelle
        Invoke-Tests
        & .\publish.ps1 -Public -AutoSigne:$AutoSigne -CertThumbprint $CertThumbprint
        Invoke-Outil 'Echec du commit.' { git commit --quiet -m "Version $affichee" -- Directory.Build.props README.md }
        $validee = $true
    }
    finally {
        # Un echec avant le commit ne laisse pas une version jamais publiee.
        if (-not $validee) {
            Set-Version $ancienne
        }
    }
    Invoke-Outil 'Echec de l''etiquette.' { git tag "v$affichee" }
    Invoke-Outil 'Echec du push.' { git push --atomic origin $branche "v$affichee" }
    $empreinte = (Get-FileHash $executable -Algorithm SHA256).Hash
    $notes = "SHA-256 de Vigie.exe : $empreinte"
    if ($AutoSigne) {
        $signataire = (Get-AuthenticodeSignature $executable).SignerCertificate.Thumbprint
        $notes += "`n`nCertificat auto-signe : Windows peut afficher un editeur inconnu. Empreinte du certificat : $signataire"
    }
    # Chemin relatif : gh prend ce qui suit un # pour un libelle, et le dossier parent peut en contenir un.
    Invoke-Outil 'Echec de la release GitHub.' {
        gh release create "v$affichee" dist\Vigie.exe --repo $depot --verify-tag --title "Vigie $affichee" --notes $notes
    }
    "Vigie $affichee est publiee."
}
finally {
    Pop-Location
}
