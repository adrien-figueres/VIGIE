using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Vigie.Core.Ad
{
    public enum DeployMethod { WinRm, Wmi }

    /// <summary>Un modèle de script : ce qu'il fait, le paramètre qu'il attend et la charge PowerShell exécutée sur chaque poste.</summary>
    public sealed class DeployTemplate
    {
        // Des propriétés, pas des champs : la liste déroulante les lit par liaison WPF.
        public string Id { get; set; }
        public string Title { get; set; }
        public string Detail { get; set; }
        public string ParamLabel { get; set; }
        public string ParamDefault { get; set; }
        public Func<string, string> Payload { get; set; }
        // Contrôle du paramètre saisi : null si valide, sinon le message à afficher.
        public Func<string, string> Check { get; set; } = _ => null;
        public bool NeedsOutput { get; set; }
    }

    /// <summary>
    /// Générateur de scripts déployables sur les postes du domaine, par WinRM (Invoke-Command) ou par WMI (Win32_Process.Create, en DCOM).
    /// Règles :
    /// - la charge est placée telle quelle dans une chaîne ici-document entre apostrophes : PowerShell n'y développe rien ;
    /// - pour WMI, elle part encodée en base64 (-EncodedCommand) : aucun guillemet ne traverse la ligne de commande distante ;
    /// - un paramètre saisi entre dans la charge entre apostrophes doublées, jamais brut ;
    /// - les postes viennent de l'annuaire et passent par une liste blanche de noms DNS.
    /// Le script est toujours montré avant d'être copié, enregistré ou exécuté.
    /// </summary>
    public static class DeployScripts
    {
        private const int MaxPayload = 8000;
        private static readonly Regex Unc = new Regex(@"\A\\\\[A-Za-z0-9.\-]+\\[A-Za-z0-9$ ._\-]+(\\[^\\/:*?""<>|\r\n]+)+\.msi\z", RegexOptions.IgnoreCase);

        public static readonly IReadOnlyList<DeployTemplate> All = new[]
        {
            new DeployTemplate
            {
                Id = "gpupdate", Title = "Appliquer les stratégies de groupe",
                Detail = "Relit et applique tout de suite les stratégies sur chaque poste, sans attendre le cycle de 90 minutes.",
                Payload = _ => "gpupdate.exe /target:computer /force | Out-String"
            },
            new DeployTemplate
            {
                Id = "inventory", Title = "Inventaire des postes", NeedsOutput = true,
                Detail = "Système, version, mémoire, dernier démarrage et espace libre de C:. Résultat lisible dans la Boîte noire (WinRM seulement).",
                Payload = _ => string.Join("\n",
                    "$os = Get-CimInstance Win32_OperatingSystem",
                    "$cs = Get-CimInstance Win32_ComputerSystem",
                    "$c = Get-CimInstance Win32_LogicalDisk -Filter \"DeviceID='C:'\"",
                    "[pscustomobject]@{ Poste = $env:COMPUTERNAME; Systeme = $os.Caption; Version = $os.Version; MemoireGo = [math]::Round($cs.TotalPhysicalMemory / 1GB, 1); Demarrage = $os.LastBootUpTime; LibreCGo = [math]::Round($c.FreeSpace / 1GB, 1) } | Format-List | Out-String")
            },
            new DeployTemplate
            {
                Id = "msi", Title = "Installer un paquet MSI",
                Detail = "Installation silencieuse depuis un partage réseau, sans redémarrage. Le partage doit être lisible par les comptes d'ordinateur.",
                ParamLabel = "CHEMIN UNC DU .MSI", ParamDefault = @"\\serveur\logiciels\paquet.msi",
                Check = p => Unc.IsMatch(p ?? "") && !p.Contains(@"\..") ? null : @"Chemin attendu : \\serveur\partage\dossier\fichier.msi, sans guillemet ni « .. ».",
                Payload = p => "$p = Start-Process msiexec.exe -ArgumentList @('/i', " + Quote(p) + ", '/qn', '/norestart') -Wait -PassThru\n\"Code de sortie : $($p.ExitCode)\""
            },
            new DeployTemplate
            {
                Id = "restart", Title = "Redémarrer les postes",
                Detail = "Prévient l'utilisateur puis redémarre après le délai choisi. Un arrêt planifié peut être annulé sur le poste par shutdown /a.",
                ParamLabel = "DÉLAI EN MINUTES", ParamDefault = "10",
                Check = p => int.TryParse(p, out var m) && m >= 0 && m <= 1440 ? null : "Un nombre de minutes entre 0 et 1440.",
                Payload = p => "shutdown.exe /r /t " + (int.Parse(p) * 60) + " /c 'Redémarrage demandé par le service informatique.' /d p:4:1"
            },
            new DeployTemplate
            {
                Id = "message", Title = "Message aux utilisateurs",
                Detail = "Affiche un message dans chaque session ouverte sur le poste.",
                ParamLabel = "MESSAGE", ParamDefault = "Merci d'enregistrer votre travail : intervention à 18 h.",
                Check = p => string.IsNullOrWhiteSpace(p) || p.Length > 255 ? "Un message de 255 caractères au plus." : null,
                Payload = p => "msg.exe * " + Quote(p)
            },
            new DeployTemplate
            {
                Id = "dns", Title = "Réinitialiser le DNS du poste",
                Detail = "Vide le cache DNS et réenregistre le poste auprès du DNS du domaine.",
                Payload = _ => "ipconfig.exe /flushdns | Out-String\nipconfig.exe /registerdns | Out-String"
            },
            new DeployTemplate
            {
                Id = "custom", Title = "Script PowerShell libre",
                Detail = "Votre propre script, exécuté tel quel avec les droits du compte qui lance le déploiement. Relisez-le : Vigie ne le vérifie pas.",
                ParamLabel = "SCRIPT", ParamDefault = "Get-Service Spooler | Select-Object Status, Name | Out-String",
                Check = p => string.IsNullOrWhiteSpace(p) ? "Le script est vide." : null,
                Payload = p => p.Replace("\r\n", "\n")
            }
        };

        /// <summary>Apostrophes PowerShell : seule l'apostrophe a un sens dedans, elle se double.</summary>
        public static string Quote(string s) => "'" + (s ?? "").Replace("'", "''").Replace("\u2018", "''").Replace("\u2019", "''") + "'";

        /// <summary>Le script complet, ou une exception lisible si un paramètre ou un poste est refusé.</summary>
        public static string Build(DeployTemplate t, string param, IEnumerable<string> computers, DeployMethod method)
        {
            var error = t.Check(param);
            if (error != null)
            {
                throw new ArgumentException(error);
            }
            var hosts = computers.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (hosts.Count == 0)
            {
                throw new ArgumentException("Choisissez au moins un poste.");
            }
            var bad = hosts.FirstOrDefault(h => !AdNames.IsDnsName(h));
            if (bad != null)
            {
                throw new ArgumentException("Nom de poste refusé : " + bad);
            }

            var payload = t.Payload(param);
            if (payload.Length > MaxPayload)
            {
                throw new ArgumentException("Script trop long pour un déploiement (8 000 caractères au plus).");
            }
            // La seule séquence qui fermerait l'ici-document : une ligne qui commence par '@.
            if (Regex.IsMatch(payload, @"(^|\n)'@", RegexOptions.Multiline))
            {
                throw new ArgumentException("Une ligne du script commence par '@ : elle fermerait le bloc du script.");
            }

            var sb = new StringBuilder();
            sb.Append("# Vigie · ").Append(t.Title).Append(" · ").Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm")).Append('\n');
            sb.Append("# Méthode : ").Append(method == DeployMethod.WinRm ? "WinRM (Invoke-Command), résultat de chaque poste affiché" : "WMI (Win32_Process.Create en DCOM), sans retour de résultat").Append('\n');
            sb.Append("# Compte : celui qui lance ce script. Postes : ").Append(hosts.Count).Append('\n');
            sb.Append("$ErrorActionPreference = 'Continue'\n");
            sb.Append("$postes = @(\n");
            foreach (var h in hosts)
            {
                sb.Append("    ").Append(Quote(h)).Append('\n');
            }
            sb.Append(")\n");
            sb.Append("$charge = @'\n").Append(payload).Append("\n'@\n\n");

            if (method == DeployMethod.WinRm)
            {
                sb.Append("$bloc = [scriptblock]::Create($charge)\n");
                sb.Append("foreach ($p in $postes) {\n");
                sb.Append("    try {\n");
                sb.Append("        $r = Invoke-Command -ComputerName $p -ScriptBlock $bloc -ErrorAction Stop\n");
                sb.Append("        \"[OK] $p\"; if ($r) { $r | Out-String }\n");
                sb.Append("    } catch { \"[ÉCHEC] $p : $($_.Exception.Message)\" }\n");
                sb.Append("}\n");
            }
            else
            {
                sb.Append("# -EncodedCommand : la charge traverse la ligne de commande distante sans aucun guillemet à échapper.\n");
                sb.Append("$code = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($charge))\n");
                sb.Append("$ligne = \"powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand $code\"\n");
                sb.Append("$option = New-CimSessionOption -Protocol Dcom\n");
                sb.Append("foreach ($p in $postes) {\n");
                sb.Append("    try {\n");
                sb.Append("        $s = New-CimSession -ComputerName $p -SessionOption $option -ErrorAction Stop\n");
                sb.Append("        $r = Invoke-CimMethod -CimSession $s -ClassName Win32_Process -MethodName Create -Arguments @{ CommandLine = $ligne } -ErrorAction Stop\n");
                sb.Append("        Remove-CimSession $s\n");
                sb.Append("        if ($r.ReturnValue -eq 0) { \"[OK] $p : processus $($r.ProcessId) lancé\" } else { \"[ÉCHEC] $p : code $($r.ReturnValue)\" }\n");
                sb.Append("    } catch { \"[ÉCHEC] $p : $($_.Exception.Message)\" }\n");
                sb.Append("}\n");
            }
            return sb.ToString();
        }
    }
}
