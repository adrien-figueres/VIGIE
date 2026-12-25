using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Vigie.Core
{
    /// <summary>NeedsAdmin et Unknown sont exclus du score : une mesure absente n'est ni un bon ni un mauvais point.</summary>
    public enum AuditStatus { Ok, Warn, Bad, Info, NeedsAdmin, Unknown }

    /// <summary>Correctif sûr et réversible. Jamais appliqué sans confirmation explicite des effets de bord.</summary>
    public sealed class AuditFix
    {
        public string Title, Script, Effects;
        public bool User;       // N'exige pas l'élévation
    }

    public sealed class AuditItem
    {
        public string Group { get; set; }
        public string Title { get; set; }
        public AuditStatus Status { get; set; }
        public string Finding { get; set; }
        public string Why { get; set; }
        public string Advice { get; set; }
        public int Weight { get; set; } = 1;
        public AuditFix Fix { get; set; }

        public string StatusLabel => SecurityAudit.Label(Status);
        public bool HasFix => Fix != null && (Status == AuditStatus.Warn || Status == AuditStatus.Bad);
        public bool HasAdvice => !string.IsNullOrEmpty(Advice) && (Status == AuditStatus.Warn || Status == AuditStatus.Bad);
        public bool Quiet => Status == AuditStatus.Ok || Status == AuditStatus.Info;
        public bool Todo => Status == AuditStatus.Warn || Status == AuditStatus.Bad;
        public string FixLabel => Fix == null || Fix.User || Elevation.IsAdmin ? "Corriger…" : "Élever et corriger…";
        public bool FixLocked => Fix != null && !Fix.User && !Elevation.IsAdmin;
        public bool Counted => Status == AuditStatus.Ok || Status == AuditStatus.Warn || Status == AuditStatus.Bad;
        public string Glyph => Status switch
        {
            AuditStatus.Ok => "",
            AuditStatus.Warn => "",
            AuditStatus.Bad => "",
            AuditStatus.NeedsAdmin => "",
            _ => ""
        };
    }

    public sealed class AuditGroup
    {
        public string Name { get; set; }
        public List<AuditItem> Items { get; set; }
        /// <summary>Le groupe complet : le décompte reste juste quand un filtre réduit <see cref="Items"/>.</summary>
        public List<AuditItem> All { get; set; }
        public string Tally
        {
            get
            {
                var l = All ?? Items;
                return l.Count(i => i.Status == AuditStatus.Bad) + " en défaut · " + l.Count(i => i.Status == AuditStatus.Warn) + " à revoir · " + l.Count(i => i.Status == AuditStatus.Ok) + " conformes";
            }
        }
    }

    public sealed class AuditReport
    {
        public DateTime Time = DateTime.Now;
        public bool Elevated;
        public List<AuditItem> Items = new List<AuditItem>();

        public int NeedAdmin => Items.Count(i => i.Status == AuditStatus.NeedsAdmin);
        public int Bad => Items.Count(i => i.Status == AuditStatus.Bad);
        public int Warn => Items.Count(i => i.Status == AuditStatus.Warn);
        public int Ok => Items.Count(i => i.Status == AuditStatus.Ok);

        /// <summary>Note sur 100, ou -1 si aucun contrôle n'a pu être noté.</summary>
        public int Score
        {
            get
            {
                var c = Items.Where(i => i.Counted).ToList();
                var total = c.Sum(i => i.Weight);
                if (total == 0)
                {
                    return -1;
                }
                return (int)Math.Round(c.Sum(i => i.Weight * (i.Status == AuditStatus.Ok ? 1 : i.Status == AuditStatus.Warn ? .5 : 0)) * 100 / total);
            }
        }

        /// <summary>Ce qui pèse le plus : les défauts d'abord, puis ce qui a un correctif direct.</summary>
        public List<AuditItem> Priorities(int n) => Items.Where(i => i.Todo).OrderByDescending(i => i.Status == AuditStatus.Bad).ThenByDescending(i => i.Weight).ThenByDescending(i => i.Fix != null).Take(n).ToList();

        public List<AuditGroup> Groups() => Items.GroupBy(i => i.Group).Select(g => new AuditGroup { Name = g.Key, Items = g.OrderBy(Order).ToList() }).ToList();

        private static int Order(AuditItem i) => i.Status == AuditStatus.Bad ? 0 : i.Status == AuditStatus.Warn ? 1 : i.Status == AuditStatus.NeedsAdmin ? 2 : i.Status == AuditStatus.Unknown ? 3 : i.Status == AuditStatus.Ok ? 4 : 5;
    }

    /// <summary>Audit de durcissement en lecture seule. Une seule passe PowerShell collecte tout, l'évaluation se fait ici.</summary>
    public static class SecurityAudit
    {
        public static AuditReport Last { get; private set; }
        public static event Action Completed;

        public static string Label(AuditStatus s) => s switch
        {
            AuditStatus.Ok => "Conforme",
            AuditStatus.Warn => "À revoir",
            AuditStatus.Bad => "En défaut",
            AuditStatus.Info => "Sans objet",
            AuditStatus.NeedsAdmin => "Non vérifiable sans élévation",
            _ => "Indisponible"
        };

        public static async Task<AuditReport> Run(CancellationToken ct = default)
        {
            var rows = await Sh.PsRows(Collector, 4, ct).ConfigureAwait(false);
            var rep = new AuditReport { Elevated = Elevation.IsAdmin };
            if (ct.IsCancellationRequested)
            {
                return rep;
            }
            if (rows.Count == 0)
            {
                rep.Items.Add(new AuditItem { Group = "Protection", Title = "Collecte de l'état du poste", Status = AuditStatus.Unknown, Finding = "Le script de collecte n'a rien renvoyé.", Why = "PowerShell est peut-être bloqué par une stratégie." });
            }
            else
            {
                Evaluate(rows[0], rep.Items);
            }
            Last = rep;
            Completed?.Invoke();
            Journal.Note("Audit de sécurité", "Score " + rep.Score + "/100 : " + rep.Bad + " en défaut, " + rep.Warn + " à revoir, " + rep.Ok + " conformes, " + rep.NeedAdmin + " non vérifiables sans élévation.");
            return rep;
        }

        // ---------- Collecte ----------

        private const string Collector = """
            $ErrorActionPreference='SilentlyContinue'
            function RegV($p,$n){ try{ (Get-ItemProperty -LiteralPath ('HKLM:\'+$p) -Name $n -ErrorAction Stop).$n }catch{ $null } }
            $isAdmin=([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
            $o=@{}
            try{ $m=Get-MpComputerStatus -ErrorAction Stop; $o.MpOk=$true; $o.MpRt=[bool]$m.RealTimeProtectionEnabled; $o.MpAge=[int]$m.AntivirusSignatureAge; $o.MpTamper=[bool]$m.IsTamperProtected; $o.MpMode="$($m.AMRunningMode)"; $o.MpQuick=[long]$m.QuickScanAge }catch{ $o.MpOk=$false }
            try{ $p=Get-MpPreference -ErrorAction Stop; $o.PrefOk=$true; $o.Maps=[int]$p.MAPSReporting; $o.Pua=[int]$p.PUAProtection; $o.Asr=@($p.AttackSurfaceReductionRules_Actions | Where-Object { $_ -eq 1 }).Count
              if($isAdmin){ $o.ExOk=$true; $o.Ex=@(@($p.ExclusionPath)+@($p.ExclusionProcess)+@($p.ExclusionExtension) | Where-Object { $_ } | ForEach-Object { "$_" }) } }catch{ $o.PrefOk=$false }
            $o.Det=@(Get-MpThreatDetection | Where-Object { $_.InitialDetectionTime -gt (Get-Date).AddDays(-30) }).Count
            $o.Av=@(Get-CimInstance -Namespace root\SecurityCenter2 AntiVirusProduct | ForEach-Object { [pscustomobject]@{N="$($_.displayName)";S=[int]$_.productState} })
            $o.AvReadable=$?
            $o.Fw=@(Get-NetFirewallProfile -PolicyStore ActiveStore | ForEach-Object { [pscustomobject]@{N="$($_.Name)";E=("$($_.Enabled)" -match 'True|1')} })
            $h=Get-HotFix | Where-Object InstalledOn | Sort-Object InstalledOn -Descending | Select-Object -First 1
            if($h){ $o.PatchId="$($h.HotFixID)"; $o.PatchDays=[int]((Get-Date)-$h.InstalledOn).TotalDays; $o.PatchDate=$h.InstalledOn.ToString('dd/MM/yyyy') }
            $s='SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System'
            $o.Lua=RegV $s 'EnableLUA'; $o.Consent=RegV $s 'ConsentPromptBehaviorAdmin'
            $wl='SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon'
            $o.AutoLogon="$(RegV $wl 'AutoAdminLogon')"; $o.Cached="$(RegV $wl 'CachedLogonsCount')"
            $cs=Get-CimInstance Win32_ComputerSystem; $o.Domain=[bool]$cs.PartOfDomain
            $os=Get-CimInstance Win32_OperatingSystem; $o.Edition="$($os.Caption)"
            $users=@(Get-LocalUser)
            $o.UsersOk=($users.Count -gt 0)
            $b=$users | Where-Object { "$($_.SID)" -like '*-500' } | Select-Object -First 1
            if($b){ $o.BuiltinOn=[bool]$b.Enabled; $o.BuiltinName="$($b.Name)" }
            $g=$users | Where-Object { "$($_.SID)" -like '*-501' } | Select-Object -First 1
            if($g){ $o.GuestOn=[bool]$g.Enabled; $o.GuestName="$($g.Name)" }
            $o.NoPass=@($users | Where-Object { $_.Enabled -and -not $_.PasswordRequired } | ForEach-Object { "$($_.Name)" })
            try{
              $mem=@(Get-LocalGroupMember -SID 'S-1-5-32-544' -ErrorAction Stop)
              $o.Admins=@($mem | Where-Object { $sid="$($_.SID)"; $u=$users | Where-Object { "$($_.SID)" -eq $sid }; (-not $u) -or $u.Enabled } | ForEach-Object { "$($_.Name)" })
              $o.AdminsOk=$true
            }catch{ $o.AdminsOk=$false }
            $n=@(& net accounts 2>$null)
            if($n.Count -ge 6){ $o.MinLen=(($n[3] -split ':')[-1]).Trim(); $o.Lockout=(($n[5] -split ':')[-1]).Trim() }
            $f=@(Get-CimInstance Win32_OptionalFeature -Filter "Name='SMB1Protocol' or Name='MicrosoftWindowsPowerShellV2Root'")
            $o.Smb1=($f | Where-Object Name -eq 'SMB1Protocol').InstallState
            $o.PsV2=($f | Where-Object Name -eq 'MicrosoftWindowsPowerShellV2Root').InstallState
            $sc=Get-SmbServerConfiguration -ErrorAction SilentlyContinue
            if($sc){ $o.SmbSrvSign=[bool]$sc.RequireSecuritySignature } else { $o.SmbSrvSignReg=RegV 'SYSTEM\CurrentControlSet\Services\LanmanServer\Parameters' 'RequireSecuritySignature' }
            $o.SmbCliSign=RegV 'SYSTEM\CurrentControlSet\Services\LanmanWorkstation\Parameters' 'RequireSecuritySignature'
            $t='SYSTEM\CurrentControlSet\Control\Terminal Server'
            $o.RdpDeny=RegV $t 'fDenyTSConnections'; $o.RdpNla=RegV ($t+'\WinStations\RDP-Tcp') 'UserAuthentication'
            $o.Llmnr=RegV 'SOFTWARE\Policies\Microsoft\Windows NT\DNSClient' 'EnableMulticast'
            $o.Netbios=@(Get-CimInstance Win32_NetworkAdapterConfiguration -Filter 'IPEnabled=TRUE' | ForEach-Object { [pscustomobject]@{N="$($_.Description)";V=[int]$_.TcpipNetbiosOptions} })
            $o.Shares=@(Get-CimInstance Win32_Share | Where-Object { $_.Type -eq 0 -and $_.Name -notmatch '\$$' } | ForEach-Object { "$($_.Name)" })
            $o.Ports=@(Get-NetTCPConnection -State Listen | Where-Object { $_.LocalPort -in 21,23,445,3389,5900,5985 } | Select-Object -ExpandProperty LocalPort -Unique | ForEach-Object { [int]$_ })
            $o.PortsOk=$?
            $shell=New-Object -ComObject Shell.Application
            $o.Bl=$shell.NameSpace($env:SystemDrive+'\').Self.ExtendedProperty('System.Volume.BitLockerProtection')
            if($isAdmin){ try{ $v=Get-BitLockerVolume -MountPoint $env:SystemDrive -ErrorAction Stop; $o.BlOn="$($v.ProtectionStatus)"; $o.BlPct=[int]$v.EncryptionPercentage; $o.BlKeys=@($v.KeyProtector | ForEach-Object { "$($_.KeyProtectorType)" }) }catch{} }
            $o.Sb=RegV 'SYSTEM\CurrentControlSet\Control\SecureBoot\State' 'UEFISecureBootEnabled'
            $o.Firmware=$env:firmware_type
            $tp=@(Get-CimInstance Win32_PnPEntity -Filter "PNPClass='SecurityDevices'" | ForEach-Object { "$($_.Name)|$($_.DeviceID)" })
            $o.TpmPnp=$tp
            if($isAdmin){ $x=Get-CimInstance -Namespace root\cimv2\security\MicrosoftTpm Win32_Tpm; if($x){ $o.TpmSpec="$($x.SpecVersion)"; $o.TpmOn=[bool]$x.IsEnabled_InitialValue } }
            $d=Get-CimInstance -Namespace root\Microsoft\Windows\DeviceGuard Win32_DeviceGuard
            if($d){ $o.Vbs=[int]$d.VirtualizationBasedSecurityStatus; $o.Guard=@($d.SecurityServicesRunning | ForEach-Object { [int]$_ }) }
            foreach($v in '1.0','1.1'){ foreach($r in 'Server','Client'){ $o["Tls$($v.Replace('.',''))$r"]=RegV "SYSTEM\CurrentControlSet\Control\SecurityProviders\SCHANNEL\Protocols\TLS $v\$r" 'Enabled' } }
            $o.Ppl=RegV 'SYSTEM\CurrentControlSet\Control\Lsa' 'RunAsPPL'
            $o.Lm=RegV 'SYSTEM\CurrentControlSet\Control\Lsa' 'LmCompatibilityLevel'
            $o.Smart="$(RegV 'SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer' 'SmartScreenEnabled')"; $o.SmartPol=RegV 'SOFTWARE\Policies\Microsoft\Windows\System' 'EnableSmartScreen'
            $o.HostsOk=Test-Path "$env:windir\System32\drivers\etc\hosts"
            $o.Hosts=@(Get-Content "$env:windir\System32\drivers\etc\hosts" | Where-Object { $_ -match '^\s*[0-9a-fA-F:.]+\s+\S' -and $_ -notmatch '\blocalhost\b' } | ForEach-Object { "$_".Trim() })
            $o.Wdigest=RegV 'SYSTEM\CurrentControlSet\Control\SecurityProviders\WDigest' 'UseLogonCredential'
            $ex='SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Explorer'
            $o.Autorun=RegV $ex 'NoDriveTypeAutoRun'
            $o.AutorunUser=try{ (Get-ItemProperty -LiteralPath ('HKCU:\'+$ex) -Name 'NoDriveTypeAutoRun' -ErrorAction Stop).NoDriveTypeAutoRun }catch{ $null }
            $o.Autoplay=try{ (Get-ItemProperty -LiteralPath 'HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\AutoplayHandlers' -Name 'DisableAutoplay' -ErrorAction Stop).DisableAutoplay }catch{ $null }
            $o.Sbl=RegV 'SOFTWARE\Policies\Microsoft\Windows\PowerShell\ScriptBlockLogging' 'EnableScriptBlockLogging'
            if($isAdmin){ $c=@(& auditpol /get /subcategory:"{0CCE9215-69AE-11D9-BED3-505054503030}" /r 2>$null | Where-Object { $_ -match '\S' }); if($c.Count -ge 2){ $o.AuditLogon=(($c[-1] -split ',')[4]).Trim() } }
            $o.SpoolPriv=RegV 'SYSTEM\CurrentControlSet\Control\Print' 'RpcAuthnLevelPrivacyEnabled'
            $sp=Get-Service Spooler; $o.SpoolOn=($sp -and "$($sp.Status)" -eq 'Running')
            $o.SpoolRemote=RegV 'SOFTWARE\Policies\Microsoft\Windows NT\Printers' 'RegisterSpoolerRemoteRpcEndPoint'
            $o.SharedPrinters=@(Get-CimInstance Win32_Printer -Filter 'Shared=TRUE').Count
            $pp='SOFTWARE\Policies\Microsoft\Windows NT\Printers\PointAndPrint'
            $o.PpRestrict=RegV $pp 'RestrictDriverInstallationToAdministrators'; $o.PpNoWarn=RegV $pp 'NoWarningNoElevationOnInstall'
            [pscustomobject]$o
            """;

        // ---------- Évaluation ----------

        private sealed class Ctx
        {
            public Row R;
            public List<AuditItem> Out;
            public string Group;
            public bool Admin;

            public AuditItem Add(string title, AuditStatus st, string finding, string why, int weight = 1, AuditFix fix = null, string advice = null)
            {
                var i = new AuditItem { Group = Group, Title = title, Status = st, Finding = finding, Why = why, Weight = weight, Fix = fix, Advice = advice };
                Out.Add(i);
                return i;
            }
        }

        private static AuditFix RegFix(string title, string path, string name, int value, string effects) => new AuditFix
        {
            Title = title,
            Effects = effects,
            Script = "$p='HKLM:\\" + path + "';if(-not(Test-Path $p)){New-Item -Path $p -Force|Out-Null};Set-ItemProperty -Path $p -Name '" + name + "' -Value " + value + " -Type DWord;'Valeur " + name + " = " + value + "'"
        };

        private static string[] Strs(Row r, string k) => Json.Strings(r[k]);
        private static int? Int(Row r, string k) => r[k] == null || r.S(k).Length == 0 ? (int?)null : int.TryParse(r.S(k), out var v) ? v : (int?)null;

        private static void Evaluate(Row r, List<AuditItem> o)
        {
            var c = new Ctx { R = r, Out = o, Admin = Elevation.IsAdmin };
            Protection(c);
            Accounts(c);
            Network(c);
            CryptoBoot(c);
            Hardening(c);
        }

        private static void Protection(Ctx c)
        {
            c.Group = "Protection";
            var r = c.R;
            var avs = r.Rows("Av").Select(a => new { Name = a.S("N"), On = (a.L("S") & 0x1000) != 0, Stale = (a.L("S") & 0x10) != 0 }).ToList();
            var third = avs.Where(a => a.Name.IndexOf("Defender", StringComparison.OrdinalIgnoreCase) < 0).ToList();
            var other = third.FirstOrDefault(a => a.On);
            const string whyRt = "Sans protection en temps réel, un fichier malveillant s'exécute avant toute analyse.";

            if (!r.B("MpOk"))
            {
                c.Add("Defender : protection en temps réel", other != null ? AuditStatus.Info : AuditStatus.Unknown, other != null ? "Remplacé par " + other.Name + "." : "État de Defender non lisible.", whyRt, 3);
                c.Add("Defender : signatures", AuditStatus.Info, "Sans objet si Defender n'est pas actif.", "Des signatures périmées laissent passer les menaces récentes.", 2);
                c.Add("Defender : protection contre les falsifications", AuditStatus.Info, "Sans objet si Defender n'est pas actif.", "Elle empêche un maliciel de couper l'antivirus.", 2);
            }
            else
            {
                if (r.B("MpRt"))
                {
                    c.Add("Defender : protection en temps réel", AuditStatus.Ok, "Active.", whyRt, 3);
                }
                else if (other != null)
                {
                    c.Add("Defender : protection en temps réel", AuditStatus.Info, "Inactive, " + other.Name + " prend le relais.", whyRt, 3);
                }
                else
                {
                    c.Add("Defender : protection en temps réel", AuditStatus.Bad, "Inactive et aucun autre antivirus actif.", whyRt, 3, null, "Réactiver dans Sécurité Windows, puis chercher qui l'a coupée : stratégie ou maliciel.");
                }

                var age = r.L("MpAge");
                var sigFix = new AuditFix { Title = "Mettre à jour les signatures", Script = ActionRunner.Find("defender-update")?.Script, Effects = "Télécharge les dernières définitions. Aucun effet de bord.", User = true };
                if (!r.B("MpRt") && other != null)
                {
                    c.Add("Defender : signatures", AuditStatus.Info, "Sans objet tant que " + other.Name + " est l'antivirus principal.", "Des signatures périmées laissent passer les menaces récentes.", 2);
                }
                else
                {
                    c.Add("Defender : signatures", age <= 3 ? AuditStatus.Ok : age <= 7 ? AuditStatus.Warn : AuditStatus.Bad, "Âgées de " + age + " jour(s).", "Des signatures périmées laissent passer les menaces récentes.", 2, sigFix);
                }

                if (!r.B("MpRt") && other != null)
                {
                    c.Add("Defender : protection contre les falsifications", AuditStatus.Info, "Sans objet.", "Elle empêche un maliciel de couper l'antivirus.", 2);
                }
                else
                {
                    c.Add("Defender : protection contre les falsifications", r.B("MpTamper") ? AuditStatus.Ok : AuditStatus.Warn, r.B("MpTamper") ? "Active." : "Inactive.", "Elle empêche un maliciel de couper l'antivirus.", 2, null, "À activer dans Sécurité Windows > Protection contre les virus.");
                }
            }

            if (r.B("MpOk") && r.B("MpRt"))
            {
                const string whyCloud = "La protection cloud identifie les menaces récentes que les signatures locales ignorent encore.";
                if (!r.B("PrefOk"))
                {
                    c.Add("Defender : protection cloud", AuditStatus.Unknown, "Préférences non lisibles.", whyCloud);
                }
                else if (r.L("Maps") > 0)
                {
                    c.Add("Defender : protection cloud", AuditStatus.Ok, "Active.", whyCloud, 2);
                }
                else
                {
                    c.Add("Defender : protection cloud", AuditStatus.Warn, "Désactivée.", whyCloud, 2, new AuditFix { Title = "Activer la protection cloud", Script = "Set-MpPreference -MAPSReporting Advanced;'Protection cloud activée.'", Effects = "Defender envoie à Microsoft des informations sur les fichiers suspects. Réversible avec Set-MpPreference -MAPSReporting Disabled." });
                }

                const string whyPua = "Les logiciels indésirables (barres d'outils, fausses optimisations) passent sous le seuil d'un antivirus classique.";
                if (r.B("PrefOk"))
                {
                    if (r.L("Pua") == 1)
                    {
                        c.Add("Defender : applications indésirables", AuditStatus.Ok, "Blocage actif.", whyPua);
                    }
                    else
                    {
                        c.Add("Defender : applications indésirables", AuditStatus.Warn, r.L("Pua") == 2 ? "En audit seulement." : "Blocage inactif.", whyPua, 1, new AuditFix { Title = "Bloquer les applications indésirables", Script = "Set-MpPreference -PUAProtection Enabled;'Blocage activé.'", Effects = "Certains installeurs gratuits avec offres groupées seront bloqués. Réversible avec Set-MpPreference -PUAProtection Disabled." });
                    }

                    const string whyAsr = "Ces règles coupent des comportements typiques d'attaque : macros qui lancent un programme, scripts obfusqués.";
                    var asr = r.L("Asr");
                    c.Add("Defender : réduction de la surface d'attaque", asr > 0 ? AuditStatus.Ok : AuditStatus.Warn, asr > 0 ? asr + " règle(s) en mode blocage." : "Aucune règle en mode blocage.", whyAsr, 1, null, "À déployer d'abord en audit par stratégie : certaines règles gênent des macros métier.");
                }

                const string whyEx = "Une exclusion crée une zone que Defender ne regarde plus : les maliciels en ajoutent pour s'y cacher.";
                if (!c.Admin)
                {
                    c.Add("Defender : exclusions", AuditStatus.NeedsAdmin, "Windows réserve leur lecture aux administrateurs.", whyEx, 2);
                }
                else if (r.B("ExOk"))
                {
                    var ex = Strs(r, "Ex");
                    c.Add("Defender : exclusions", ex.Length == 0 ? AuditStatus.Ok : AuditStatus.Warn, ex.Length == 0 ? "Aucune exclusion." : ex.Length + " exclusion(s) : " + string.Join(", ", ex.Take(5)) + (ex.Length > 5 ? "…" : "."), whyEx, 2, null, "Vérifier que chacune est connue et justifiée, retirer les autres dans Sécurité Windows.");
                }
                else
                {
                    c.Add("Defender : exclusions", AuditStatus.Unknown, "Préférences non lisibles.", whyEx, 2);
                }

                const string whyScan = "Le temps réel ne voit que ce qui bouge : une analyse régulière rattrape ce qui dort sur le disque.";
                var q = r.L("MpQuick");
                c.Add("Defender : dernière analyse", q <= 14 ? AuditStatus.Ok : AuditStatus.Warn, q > 100000 ? "Aucune analyse enregistrée." : q == 0 ? "Aujourd'hui." : "Il y a " + q + " jour(s).", whyScan, 1, null, "Lancer une analyse depuis l'onglet Analyses.");

                const string whyDet = "Une détection récente mérite un coup d'œil, même traitée : comment la menace est-elle arrivée ?";
                var det = r.L("Det");
                c.Add("Defender : détections sur 30 jours", det == 0 ? AuditStatus.Ok : AuditStatus.Warn, det == 0 ? "Aucune." : det + " détection(s).", whyDet, 2, null, "Ouvrir l'historique Defender dans l'onglet Analyses.");
            }

            const string whySs = "SmartScreen avertit avant de lancer un programme téléchargé de réputation inconnue.";
            var ssp = Int(r, "SmartPol");
            var off = ssp == 0 || r.S("Smart").Equals("Off", StringComparison.OrdinalIgnoreCase);
            c.Add("SmartScreen (fichiers téléchargés)", off ? AuditStatus.Warn : AuditStatus.Ok, off ? (ssp == 0 ? "Désactivé par stratégie." : "Désactivé.") : "Actif.", whySs, 2, null, "Réactiver dans Sécurité Windows > Contrôle des applications et du navigateur.");

            const string whyAv = "Deux antivirus actifs se gênent ; aucun antivirus actif laisse le poste nu.";
            if (avs.Count == 0)
            {
                c.Add("Antivirus déclarés", AuditStatus.Unknown, "Le Centre de sécurité ne répond pas (normal sur Windows Server).", whyAv, 2);
            }
            else if (avs.Count(a => a.On) == 0)
            {
                c.Add("Antivirus déclarés", AuditStatus.Bad, "Aucun antivirus actif parmi : " + string.Join(", ", avs.Select(a => a.Name)) + ".", whyAv, 2);
            }
            else if (third.Count(a => a.On) >= 2)
            {
                c.Add("Antivirus déclarés", AuditStatus.Bad, "Plusieurs antivirus tiers actifs : " + string.Join(", ", third.Where(a => a.On).Select(a => a.Name)) + ".", whyAv, 2, null, "En garder un seul.");
            }
            else
            {
                c.Add("Antivirus déclarés", AuditStatus.Ok, string.Join(", ", avs.Where(a => a.On).Select(a => a.Name)) + ".", whyAv, 2);
            }

            var fw = r.Rows("Fw").ToList();
            foreach (var (id, label) in new[] { ("Domain", "domaine"), ("Private", "privé"), ("Public", "public") })
            {
                var p = fw.FirstOrDefault(x => x.S("N").Equals(id, StringComparison.OrdinalIgnoreCase));
                const string why = "Le pare-feu filtre ce qui arrive du réseau, et coupe la plupart des attaques de voisinage.";
                if (p == null)
                {
                    c.Add("Pare-feu : profil " + label, AuditStatus.Unknown, "État non lisible.", why, 2);
                }
                else if (p.B("E"))
                {
                    c.Add("Pare-feu : profil " + label, AuditStatus.Ok, "Actif.", why, 2);
                }
                else
                {
                    c.Add("Pare-feu : profil " + label, AuditStatus.Bad, "Désactivé.", why, 2, new AuditFix
                    {
                        Title = "Activer le pare-feu (" + label + ")",
                        Script = "Set-NetFirewallProfile -Profile " + id + " -Enabled True;'Profil " + id + " activé.'",
                        Effects = "Un logiciel serveur qui écoutait sans règle pourrait ne plus être joignable. Réversible depuis la page Pare-feu."
                    });
                }
            }

            const string whyPatch = "Les correctifs ferment des failles déjà exploitées.";
            if (r.S("PatchId").Length == 0)
            {
                c.Add("Dernier correctif Windows", AuditStatus.Unknown, "Historique non lisible.", whyPatch, 3);
            }
            else
            {
                var d = r.L("PatchDays");
                c.Add("Dernier correctif Windows", d <= 45 ? AuditStatus.Ok : d <= 90 ? AuditStatus.Warn : AuditStatus.Bad, r.S("PatchId") + " installé le " + r.S("PatchDate") + ", il y a " + d + " jours.", whyPatch, 3, null, "Lancer le Diagnostic « Windows Update bloqué ».");
            }
        }

        private static void Accounts(Ctx c)
        {
            c.Group = "Comptes";
            var r = c.R;
            const string sys = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System";

            var lua = Int(r, "Lua");
            const string whyLua = "Sans UAC, tout programme lancé par un administrateur a tous les droits sur la machine.";
            if (lua == null)
            {
                c.Add("Contrôle de compte (UAC)", AuditStatus.Unknown, "Valeur EnableLUA absente.", whyLua, 3);
            }
            else if (lua == 1)
            {
                c.Add("Contrôle de compte (UAC)", AuditStatus.Ok, "Activé.", whyLua, 3);
            }
            else
            {
                c.Add("Contrôle de compte (UAC)", AuditStatus.Bad, "Désactivé (EnableLUA=0).", whyLua, 3, RegFix("Réactiver l'UAC", sys, "EnableLUA", 1, "Exige un redémarrage. Les invites d'élévation réapparaissent. Réversible."));
            }

            var cp = Int(r, "Consent");
            const string whyCp = "Une élévation silencieuse rend l'UAC inutile.";
            if (cp == null)
            {
                c.Add("UAC : invite administrateur", AuditStatus.Unknown, "Valeur absente.", whyCp, 2);
            }
            else if (cp == 0)
            {
                c.Add("UAC : invite administrateur", AuditStatus.Bad, "Élévation sans invite (valeur 0).", whyCp, 2, RegFix("Rétablir l'invite UAC", sys, "ConsentPromptBehaviorAdmin", 5, "L'invite par défaut revient pour les binaires non Windows. Réversible."));
            }
            else
            {
                c.Add("UAC : invite administrateur", AuditStatus.Ok, cp == 2 ? "Invite systématique sur le bureau sécurisé (valeur 2)." : cp == 5 ? "Réglage par défaut de Windows (valeur 5)." : "Invite active (valeur " + cp + ").", whyCp, 2);
            }

            const string whyGuest = "Le compte Invité permet d'entrer sans mot de passe.";
            if (r["GuestOn"] == null)
            {
                c.Add("Compte Invité", AuditStatus.Unknown, "Compte non trouvé ou liste illisible.", whyGuest, 2);
            }
            else if (!r.B("GuestOn"))
            {
                c.Add("Compte Invité", AuditStatus.Ok, "Désactivé.", whyGuest, 2);
            }
            else
            {
                c.Add("Compte Invité", AuditStatus.Bad, "Activé (" + r.S("GuestName") + ").", whyGuest, 2, new AuditFix
                {
                    Title = "Désactiver le compte Invité",
                    Script = "Get-LocalUser | Where-Object { \"$($_.SID)\" -like '*-501' } | Disable-LocalUser;'Compte Invité désactivé.'",
                    Effects = "Les accès anonymes qui passaient par ce compte cessent. Réversible avec Enable-LocalUser."
                });
            }

            const string whyAdm = "Chaque administrateur est une porte d'entrée de plus vers tout le poste.";
            if (!r.B("AdminsOk"))
            {
                c.Add("Administrateurs locaux", AuditStatus.Unknown, "Membres non lisibles (compte orphelin dans le groupe ?).", whyAdm, 2);
            }
            else
            {
                var a = Strs(r, "Admins");
                c.Add("Administrateurs locaux", a.Length <= 2 ? AuditStatus.Ok : a.Length <= 4 ? AuditStatus.Warn : AuditStatus.Bad, a.Length + " actif(s) : " + string.Join(", ", a) + ".", whyAdm, 2, null, "Retirer ceux qui n'en ont pas l'usage.");
            }

            const string whyBuilt = "Le compte Administrateur intégré a un nom connu et une invite UAC allégée : c'est la première cible des attaques par mot de passe.";
            if (r["BuiltinOn"] != null)
            {
                c.Add("Compte Administrateur intégré", r.B("BuiltinOn") ? AuditStatus.Warn : AuditStatus.Ok, r.B("BuiltinOn") ? "Activé (" + r.S("BuiltinName") + ")." : "Désactivé.", whyBuilt, 2, null, "Le désactiver après avoir vérifié qu'un autre administrateur existe.");
            }

            var np = Strs(r, "NoPass");
            const string whyNp = "Un compte actif pour lequel Windows n'exige pas de mot de passe peut en avoir un vide.";
            if (!r.B("UsersOk"))
            {
                c.Add("Comptes sans mot de passe requis", AuditStatus.Unknown, "Comptes locaux non lisibles.", whyNp, 2);
            }
            else if (np.Length == 0)
            {
                c.Add("Comptes sans mot de passe requis", AuditStatus.Ok, "Tous les comptes actifs exigent un mot de passe.", whyNp, 2);
            }
            else
            {
                c.Add("Comptes sans mot de passe requis", AuditStatus.Warn, "Non exigé pour : " + string.Join(", ", np) + ". Le drapeau ne dit pas si un mot de passe existe réellement.", whyNp, 2, null, "Sur un compte local, vérifier avec « net user » et définir un mot de passe. Normal pour un compte Microsoft.");
            }

            const string whyLen = "Une politique sans longueur minimale autorise les mots de passe triviaux.";
            var ml = r.S("MinLen");
            if (ml.Length == 0)
            {
                c.Add("Longueur minimale du mot de passe", AuditStatus.Unknown, "Stratégie non lisible.", whyLen);
            }
            else if (int.TryParse(ml, out var len))
            {
                c.Add("Longueur minimale du mot de passe", len >= 8 ? AuditStatus.Ok : AuditStatus.Warn, len == 0 ? "Aucune longueur minimale imposée." : len + " caractères.", whyLen, 1, null, "Fixer 12 caractères ou plus dans la stratégie de sécurité locale (secpol).");
            }
            else
            {
                c.Add("Longueur minimale du mot de passe", AuditStatus.Warn, "Aucune longueur minimale imposée.", whyLen, 1, null, "Fixer 12 caractères ou plus dans la stratégie de sécurité locale (secpol).");
            }

            const string whyLock = "Sans verrouillage, un attaquant peut essayer des mots de passe indéfiniment.";
            var lo = r.S("Lockout");
            if (lo.Length == 0)
            {
                c.Add("Verrouillage après échecs", AuditStatus.Unknown, "Stratégie non lisible.", whyLock);
            }
            else if (int.TryParse(lo, out var th) && th > 0)
            {
                c.Add("Verrouillage après échecs", th <= 20 ? AuditStatus.Ok : AuditStatus.Warn, "Après " + th + " tentatives.", whyLock, 1, null, "Abaisser le seuil à 10 dans la stratégie de sécurité locale.");
            }
            else
            {
                c.Add("Verrouillage après échecs", AuditStatus.Warn, "Aucun verrouillage configuré.", whyLock, 1, null, "Fixer un seuil de 10 dans la stratégie de sécurité locale.");
            }

            const string whyCache = "Chaque session de domaine en cache laisse une empreinte attaquable hors ligne sur le disque.";
            if (!r.B("Domain"))
            {
                c.Add("Identifiants de domaine en cache", AuditStatus.Info, "Sans objet : poste hors domaine.", whyCache);
            }
            else if (int.TryParse(r.S("Cached"), out var cached))
            {
                c.Add("Identifiants de domaine en cache", cached <= 4 ? AuditStatus.Ok : AuditStatus.Warn, cached + " session(s) conservée(s).", whyCache, 1, null, "Abaisser à 2 ou 4 par stratégie, sauf sur les portables souvent hors réseau.");
            }
            else
            {
                c.Add("Identifiants de domaine en cache", AuditStatus.Unknown, "Valeur non lisible.", whyCache);
            }

            const string whyAuto = "L'ouverture de session automatique stocke le mot de passe, et donne le poste à qui l'allume.";
            c.Add("Ouverture de session automatique", r.S("AutoLogon") == "1" ? AuditStatus.Bad : AuditStatus.Ok, r.S("AutoLogon") == "1" ? "Activée." : "Désactivée.", whyAuto, 2, null, "Désactiver avec netplwiz, et changer le mot de passe s'il est stocké.");
        }

        private static void Network(Ctx c)
        {
            c.Group = "Réseau";
            var r = c.R;

            const string whySmb1 = "SMBv1 est le protocole exploité par WannaCry, obsolète depuis 2014.";
            var s1 = Int(r, "Smb1");
            if (s1 == null || s1 == 3 || s1 == 2)
            {
                c.Add("SMBv1", AuditStatus.Ok, s1 == 2 ? "Désactivé." : "Non installé.", whySmb1, 3);
            }
            else
            {
                c.Add("SMBv1", AuditStatus.Bad, "Activé.", whySmb1, 3, new AuditFix
                {
                    Title = "Désactiver SMBv1",
                    Script = "Disable-WindowsOptionalFeature -Online -FeatureName SMB1Protocol -NoRestart",
                    Effects = "Un vieux NAS, copieur ou serveur Windows XP/2003 qui ne parle que SMBv1 ne sera plus accessible. Redémarrage nécessaire. Réversible avec Enable-WindowsOptionalFeature."
                });
            }

            const string whySign = "La signature empêche de relayer ou modifier le trafic de partage de fichiers.";
            const string adviceSign = "À activer par stratégie après vérification : certains NAS et imprimantes ne la supportent pas.";
            bool? srv = r["SmbSrvSign"] != null ? r.B("SmbSrvSign") : Int(r, "SmbSrvSignReg") is int sv ? sv == 1 : (bool?)null;
            if (srv == null)
            {
                c.Add("Signature SMB (serveur)", c.Admin ? AuditStatus.Unknown : AuditStatus.NeedsAdmin, "Réglage non lisible.", whySign);
            }
            else
            {
                c.Add("Signature SMB (serveur)", srv.Value ? AuditStatus.Ok : AuditStatus.Warn, srv.Value ? "Exigée." : "Non exigée.", whySign, 1, null, adviceSign);
            }
            var cli = Int(r, "SmbCliSign");
            c.Add("Signature SMB (client)", cli == 1 ? AuditStatus.Ok : AuditStatus.Warn, cli == 1 ? "Exigée." : "Non exigée.", whySign, 1, null, adviceSign);

            const string whyRdp = "Le Bureau à distance exposé est un vecteur d'attaque majeur ; NLA exige l'authentification avant d'ouvrir la session.";
            var deny = Int(r, "RdpDeny");
            if (deny == null)
            {
                c.Add("Bureau à distance", AuditStatus.Unknown, "Réglage absent.", whyRdp, 2);
            }
            else if (deny == 1)
            {
                c.Add("Bureau à distance", AuditStatus.Ok, "Désactivé.", whyRdp, 2);
            }
            else if (Int(r, "RdpNla") == 1)
            {
                c.Add("Bureau à distance", AuditStatus.Warn, "Activé, avec NLA.", whyRdp, 2, null, "Si ce n'est pas utilisé, désactiver dans Paramètres > Bureau à distance.");
            }
            else
            {
                c.Add("Bureau à distance", AuditStatus.Bad, "Activé, sans NLA.", whyRdp, 2, RegFix("Exiger NLA pour le Bureau à distance", @"SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations\RDP-Tcp", "UserAuthentication", 1, "Les très vieux clients RDP sans NLA ne pourront plus se connecter. Réversible."));
            }

            const string whyLl = "LLMNR permet à un voisin de se faire passer pour un serveur et de capter des identifiants.";
            if (Int(r, "Llmnr") == 0)
            {
                c.Add("LLMNR", AuditStatus.Ok, "Désactivé par stratégie.", whyLl);
            }
            else
            {
                c.Add("LLMNR", AuditStatus.Warn, "Actif (réglage par défaut).", whyLl, 1, RegFix("Désactiver LLMNR", @"SOFTWARE\Policies\Microsoft\Windows NT\DNSClient", "EnableMulticast", 0, "La résolution de noms entre postes sans serveur DNS peut cesser sur un petit réseau. Réversible en supprimant la valeur."));
            }

            const string whyNb = "NetBIOS expose les mêmes faiblesses que LLMNR sur le réseau local.";
            var nb = r.Rows("Netbios").ToList();
            if (nb.Count == 0)
            {
                c.Add("NetBIOS sur TCP/IP", AuditStatus.Unknown, "Aucune carte active lisible.", whyNb);
            }
            else
            {
                var on = nb.Count(n => n.L("V") != 2);
                c.Add("NetBIOS sur TCP/IP", on == 0 ? AuditStatus.Ok : AuditStatus.Warn, on == 0 ? "Désactivé sur toutes les cartes." : "Actif ou laissé au DHCP sur " + on + " carte(s) sur " + nb.Count + ".", whyNb, 1, null, "À désactiver dans les options WINS de chaque carte, s'il n'y a pas d'ancienne application qui en dépende.");
            }

            const string whyLm = "NTLMv1 et LM se cassent en quelques heures : une capture réseau suffit à retrouver le mot de passe.";
            var lm = Int(r, "Lm");
            if (lm == null)
            {
                c.Add("Authentification NTLM", AuditStatus.Ok, "Valeur absente : NTLMv2 seul, défaut de Windows.", whyLm, 2);
            }
            else if (lm >= 3)
            {
                c.Add("Authentification NTLM", AuditStatus.Ok, "NTLMv2 seul (niveau " + lm + ").", whyLm, 2);
            }
            else
            {
                c.Add("Authentification NTLM", AuditStatus.Bad, "Niveau " + lm + " : NTLMv1 ou LM encore acceptés.", whyLm, 2, RegFix("N'envoyer que NTLMv2", @"SYSTEM\CurrentControlSet\Control\Lsa", "LmCompatibilityLevel", 3, "Un très vieux NAS ou système ne parlant que NTLMv1 ne sera plus joignable. Réversible."));
            }

            const string whyHosts = "Le fichier hosts court-circuite le DNS : une ligne ajoutée détourne un site, ou coupe les mises à jour d'un antivirus.";
            if (!r.B("HostsOk"))
            {
                c.Add("Fichier hosts", AuditStatus.Info, "Absent.", whyHosts);
            }
            else
            {
                var hosts = Strs(r, "Hosts");
                c.Add("Fichier hosts", hosts.Length == 0 ? AuditStatus.Ok : AuditStatus.Warn, hosts.Length == 0 ? "Aucune entrée active." : hosts.Length + " entrée(s) active(s), dont : " + string.Join(" ; ", hosts.Take(3)) + ".", whyHosts, 1, null, "Vérifier que chaque ligne vient de vous ou d'un outil connu.");
            }

            const string whyShares = "Un partage oublié expose des données à tout le réseau.";
            var sh = Strs(r, "Shares");
            c.Add("Partages hors administratifs", sh.Length == 0 ? AuditStatus.Ok : AuditStatus.Warn, sh.Length == 0 ? "Aucun partage utilisateur." : sh.Length + " partage(s) : " + string.Join(", ", sh.Take(6)) + ".", whyShares, 1, null, "Vérifier les droits de chaque partage, retirer ceux devenus inutiles.");

            const string whyPorts = "Telnet, FTP et VNC font circuler les identifiants en clair ou presque.";
            if (!r.B("PortsOk"))
            {
                c.Add("Ports sensibles à l'écoute", AuditStatus.Unknown, "Liste des écoutes non lisible.", whyPorts, 2);
            }
            else
            {
                var p = Strs(r, "Ports").Select(x => int.TryParse(x, out var v) ? v : 0).ToList();
                var clear = p.Where(x => x == 21 || x == 23).ToList();
                var remote = p.Where(x => x == 3389 || x == 5900 || x == 5985).ToList();
                var list = p.Count == 0 ? "Aucun des ports 21, 23, 445, 3389, 5900, 5985." : string.Join(", ", p.OrderBy(x => x)) + " à l'écoute.";
                if (p.Contains(5985))
                {
                    list += " 5985 est la gestion à distance (WinRM).";
                }
                if (p.Contains(445))
                {
                    list += " 445 (SMB) est normal sous Windows, à filtrer au pare-feu.";
                }
                c.Add("Ports sensibles à l'écoute", clear.Count > 0 ? AuditStatus.Bad : remote.Count > 0 ? AuditStatus.Warn : AuditStatus.Ok, list, whyPorts, 2, null, "Identifier le service qui écoute, l'arrêter s'il n'est pas utile.");
            }
        }

        private static void CryptoBoot(Ctx c)
        {
            c.Group = "Chiffrement et démarrage";
            var r = c.R;

            const string whyBl = "Sans chiffrement, un disque volé ou un PC perdu livre toutes ses données.";
            var bl = Int(r, "Bl");
            if (r.S("BlOn").Length > 0)
            {
                // En administrateur, l'état vient de Get-BitLockerVolume : seuls les types de protecteurs sont lus, jamais les clés.
                var keys = Strs(r, "BlKeys");
                var on = r.S("BlOn").Equals("On", StringComparison.OrdinalIgnoreCase);
                var pct = r.L("BlPct");
                var detail = "Chiffré à " + pct + " %, protection " + (on ? "active" : "suspendue ou inactive") + (keys.Length > 0 ? ", protecteurs : " + string.Join(", ", keys.Distinct()) : "") + ".";
                if (pct == 0 && !on)
                {
                    c.Add("BitLocker sur le volume système", AuditStatus.Warn, "Volume non chiffré.", whyBl, 3, null, "À activer après avoir sauvegardé la clé de récupération. Vigie ne l'active pas : une clé perdue, c'est un disque perdu.");
                }
                else
                {
                    c.Add("BitLocker sur le volume système", on ? AuditStatus.Ok : AuditStatus.Warn, detail, whyBl, 3, null, "Reprendre la protection : un volume suspendu laisse sa clé en clair sur le disque.");
                }
            }
            else if (bl == null)
            {
                c.Add("BitLocker sur le volume système", c.Admin ? AuditStatus.Unknown : AuditStatus.NeedsAdmin, "État non lisible.", whyBl, 3);
            }
            else if (bl == 1 || bl == 3)
            {
                c.Add("BitLocker sur le volume système", AuditStatus.Ok, bl == 1 ? "Volume chiffré, protection active." : "Chiffrement en cours.", whyBl, 3);
            }
            else if (bl == 0)
            {
                c.Add("BitLocker sur le volume système", AuditStatus.Warn, "BitLocker n'est pas disponible sur ce volume ou cette édition.", whyBl, 3, null, "Sur l'édition Famille, utiliser le chiffrement de l'appareil s'il est proposé.");
            }
            else
            {
                c.Add("BitLocker sur le volume système", AuditStatus.Warn, bl == 2 ? "Volume non chiffré." : "Protection non active (état " + bl + ").", whyBl, 3, null, "À activer après avoir sauvegardé la clé de récupération. Vigie ne l'active pas : une clé perdue, c'est un disque perdu.");
            }

            const string whySb = "Secure Boot empêche un chargeur de démarrage altéré de se lancer.";
            var sb = Int(r, "Sb");
            if (sb == 1)
            {
                c.Add("Secure Boot", AuditStatus.Ok, "Actif.", whySb, 2);
            }
            else if (sb == 0)
            {
                c.Add("Secure Boot", AuditStatus.Warn, "Présent mais désactivé.", whySb, 2, null, "À activer dans le firmware, après avoir vérifié que le disque est en GPT.");
            }
            else
            {
                c.Add("Secure Boot", AuditStatus.Warn, "Non pris en charge ou démarrage hérité.", whySb, 2, null, "Convertir en GPT et passer en UEFI si le matériel le permet.");
            }

            const string whyTpm = "Le TPM garde les clés de chiffrement et atteste l'intégrité du démarrage.";
            var pnp = Strs(r, "TpmPnp");
            var spec = r.S("TpmSpec");
            if (spec.Length > 0)
            {
                var v2 = spec.StartsWith("2.", StringComparison.Ordinal);
                c.Add("TPM 2.0", v2 ? AuditStatus.Ok : AuditStatus.Warn, "TPM version " + spec.Split(',')[0].Trim() + ".", whyTpm, 2, null, "Activer le fTPM ou PTT dans le BIOS, si disponible.");
            }
            else if (pnp.Any(x => x.Contains("MSFT0101") || x.Contains("2.0")))
            {
                c.Add("TPM 2.0", AuditStatus.Ok, "Périphérique TPM 2.0 détecté.", whyTpm, 2);
            }
            else if (pnp.Length > 0)
            {
                c.Add("TPM 2.0", AuditStatus.Warn, "TPM détecté, version antérieure à 2.0.", whyTpm, 2);
            }
            else
            {
                c.Add("TPM 2.0", c.Admin ? AuditStatus.Bad : AuditStatus.NeedsAdmin, c.Admin ? "Aucun TPM détecté." : "Aucun périphérique TPM visible sans élévation.", whyTpm, 2, null, "Activer le fTPM ou PTT dans le BIOS, si disponible.");
            }

            var vbs = Int(r, "Vbs");
            var guard = Strs(r, "Guard");
            var enterprise = Regex.IsMatch(r.S("Edition"), "Enterprise|Entreprise|Education|Éducation", RegexOptions.IgnoreCase);
            const string whyVbs = "La sécurité basée sur la virtualisation isole les secrets du noyau.";
            if (vbs == null)
            {
                c.Add("Sécurité basée sur la virtualisation", AuditStatus.Unknown, "Win32_DeviceGuard non lisible.", whyVbs, 2);
            }
            else
            {
                c.Add("Sécurité basée sur la virtualisation", vbs == 2 ? AuditStatus.Ok : AuditStatus.Warn, vbs == 2 ? "En cours d'exécution." : vbs == 1 ? "Activée, pas encore en cours d'exécution." : "Inactive.", whyVbs, 2, null, "Sécurité Windows > Sécurité des appareils > Isolation du noyau.");

                const string whyCg = "Credential Guard empêche d'extraire les empreintes de mot de passe de la mémoire.";
                if (guard.Contains("1"))
                {
                    c.Add("Credential Guard", AuditStatus.Ok, "En cours d'exécution.", whyCg, 2);
                }
                else if (!enterprise)
                {
                    c.Add("Credential Guard", AuditStatus.Info, "Réservé aux éditions Entreprise et Éducation.", whyCg, 2);
                }
                else
                {
                    c.Add("Credential Guard", AuditStatus.Warn, "Non actif.", whyCg, 2, null, "À activer par stratégie, après validation des applications d'authentification.");
                }

                const string whyHv = "L'intégrité mémoire refuse les pilotes non conformes au cœur du noyau.";
                c.Add("Intégrité mémoire (HVCI)", guard.Contains("2") ? AuditStatus.Ok : AuditStatus.Warn, guard.Contains("2") ? "En cours d'exécution." : "Non active.", whyHv, 2, null, "Sécurité Windows > Isolation du noyau. Un vieux pilote peut bloquer l'activation.");
            }

            foreach (var (key, name) in new[] { ("10", "TLS 1.0"), ("11", "TLS 1.1") })
            {
                const string why = "Ces protocoles sont obsolètes et affaiblissent les connexions chiffrées.";
                var s = Int(r, "Tls" + key + "Server");
                var cl = Int(r, "Tls" + key + "Client");
                if (s == 0 && cl == 0)
                {
                    c.Add(name + " désactivé", AuditStatus.Ok, "Désactivé côté client et serveur.", why);
                }
                else if (s == 1 || cl == 1)
                {
                    c.Add(name + " désactivé", AuditStatus.Bad, "Explicitement activé.", why, 1, null, "Vérifier qui en a besoin, puis désactiver dans SCHANNEL.");
                }
                else
                {
                    c.Add(name + " désactivé", AuditStatus.Warn, "Pas de réglage explicite : le comportement par défaut de cette version de Windows s'applique.", why, 1, null, "Forcer Enabled=0 dans SCHANNEL, après avoir vérifié les vieilles applications et imprimantes.");
                }
            }
        }

        private static void Hardening(Ctx c)
        {
            c.Group = "Durcissement";
            var r = c.R;

            const string whyPpl = "Le LSA protégé empêche les outils comme Mimikatz de lire les secrets de LSASS.";
            var ppl = Int(r, "Ppl");
            c.Add("LSA protégé (RunAsPPL)", ppl == 1 || ppl == 2 ? AuditStatus.Ok : AuditStatus.Warn, ppl == 1 || ppl == 2 ? "Actif." : "Inactif.", whyPpl, 2, null, "À activer par stratégie après tests : certains modules d'authentification tiers cessent de charger.");

            const string whyWd = "WDigest conserve les mots de passe en clair en mémoire.";
            if (Int(r, "Wdigest") == 1)
            {
                c.Add("WDigest (UseLogonCredential)", AuditStatus.Bad, "Activé : mots de passe en clair en mémoire.", whyWd, 3, RegFix("Désactiver WDigest", @"SYSTEM\CurrentControlSet\Control\SecurityProviders\WDigest", "UseLogonCredential", 0, "Seule une très vieille application en authentification Digest serait affectée. Effectif à la prochaine ouverture de session. Réversible."));
            }
            else
            {
                c.Add("WDigest (UseLogonCredential)", AuditStatus.Ok, "Désactivé.", whyWd, 3);
            }

            const string whyV2 = "PowerShell 2 n'a ni journalisation de scripts ni AMSI : il sert à contourner les protections.";
            var v2 = Int(r, "PsV2");
            if (v2 == 1)
            {
                c.Add("PowerShell v2", AuditStatus.Warn, "Installé.", whyV2, 1, new AuditFix
                {
                    Title = "Retirer PowerShell v2",
                    Script = "Disable-WindowsOptionalFeature -Online -FeatureName MicrosoftWindowsPowerShellV2Root -NoRestart",
                    Effects = "Un très vieux script qui appelle explicitement PowerShell 2 ne tournera plus. Réversible avec Enable-WindowsOptionalFeature."
                });
            }
            else
            {
                c.Add("PowerShell v2", AuditStatus.Ok, v2 == 2 ? "Désactivé." : "Absent de ce système.", whyV2);
            }

            const string whyAuto = "L'exécution automatique d'un support amovible est un vecteur classique de maliciels.";
            var autorun = Int(r, "Autorun") ?? Int(r, "AutorunUser");
            var autoplay = Int(r, "Autoplay");
            if (autorun == 255)
            {
                c.Add("AutoRun et AutoPlay", AuditStatus.Ok, "Désactivés sur tous les lecteurs.", whyAuto, 2);
            }
            else if (autoplay == 1)
            {
                c.Add("AutoRun et AutoPlay", AuditStatus.Ok, "Lecture automatique désactivée pour cet utilisateur.", whyAuto, 2);
            }
            else
            {
                c.Add("AutoRun et AutoPlay", AuditStatus.Warn, "Réglage par défaut : la lecture automatique reste possible.", whyAuto, 2, RegFix("Désactiver AutoRun", @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Explorer", "NoDriveTypeAutoRun", 255, "Les clés USB et CD n'ouvrent plus rien automatiquement. Réversible en supprimant la valeur."));
            }

            const string whySbl = "Sans journalisation, un script malveillant ne laisse aucune trace exploitable.";
            if (Int(r, "Sbl") == 1)
            {
                c.Add("Journalisation PowerShell", AuditStatus.Ok, "ScriptBlockLogging actif.", whySbl);
            }
            else
            {
                c.Add("Journalisation PowerShell", AuditStatus.Warn, "ScriptBlockLogging inactif.", whySbl, 1, RegFix("Activer la journalisation PowerShell", @"SOFTWARE\Policies\Microsoft\Windows\PowerShell\ScriptBlockLogging", "EnableScriptBlockLogging", 1, "Le journal PowerShell grossit un peu plus vite, et un script affichant un secret le laisserait dans le journal. Réversible."));
            }

            const string whyAud = "Sans audit des connexions, on ne peut pas reconstituer une intrusion.";
            var aud = r.S("AuditLogon");
            if (aud.Length == 0)
            {
                c.Add("Audit des connexions", c.Admin ? AuditStatus.Unknown : AuditStatus.NeedsAdmin, c.Admin ? "Réglage non lisible." : "auditpol exige les droits administrateur.", whyAud);
            }
            else
            {
                var none = Regex.IsMatch(aud, "Aucun|Pas d.audit|No Auditing", RegexOptions.IgnoreCase);
                c.Add("Audit des connexions", none ? AuditStatus.Warn : AuditStatus.Ok, "Réglage : " + aud + ".", whyAud, 1, null, "Activer l'audit de l'ouverture de session par stratégie.");
            }

            const string whySp = "Le spouleur a été la porte de PrintNightmare : ses appels RPC doivent être chiffrés.";
            var priv = Int(r, "SpoolPriv");
            if (priv == 0)
            {
                c.Add("Spouleur : RPC chiffré", AuditStatus.Bad, "Chiffrement RPC désactivé (RpcAuthnLevelPrivacyEnabled=0).", whySp, 2, RegFix("Exiger le chiffrement RPC du spouleur", @"SYSTEM\CurrentControlSet\Control\Print", "RpcAuthnLevelPrivacyEnabled", 1, "De vieux clients d'impression peuvent ne plus se connecter à ce poste. Redémarrer le spouleur. Réversible."));
            }
            else
            {
                c.Add("Spouleur : RPC chiffré", AuditStatus.Ok, priv == 1 ? "Exigé." : "Valeur absente : exigé par défaut sur un Windows à jour.", whySp, 2);
            }

            const string whyRem = "Un poste qui ne partage aucune imprimante n'a pas à écouter le spouleur à distance.";
            var shared = r.L("SharedPrinters");
            if (!r.B("SpoolOn"))
            {
                c.Add("Spouleur : exposition réseau", AuditStatus.Ok, "Service arrêté.", whyRem);
            }
            else if (shared > 0)
            {
                c.Add("Spouleur : exposition réseau", AuditStatus.Info, shared + " imprimante(s) partagée(s) : l'accès distant est attendu.", whyRem);
            }
            else if (Int(r, "SpoolRemote") == 2)
            {
                c.Add("Spouleur : exposition réseau", AuditStatus.Ok, "Connexions distantes refusées par stratégie.", whyRem);
            }
            else
            {
                c.Add("Spouleur : exposition réseau", AuditStatus.Warn, "Service actif, aucune imprimante partagée, connexions distantes non bloquées.", whyRem, 1, null, "Activer « Autoriser le spouleur à accepter les connexions clients » sur Désactivé, par stratégie.");
            }

            const string whyPp = "Point and Print permet d'installer un pilote d'imprimante ; sans restriction, un simple utilisateur peut charger du code système.";
            if (Int(r, "PpRestrict") == 0 || Int(r, "PpNoWarn") == 1)
            {
                c.Add("Spouleur : Point and Print", AuditStatus.Bad, "Restriction levée par stratégie.", whyPp, 2, null, "Remettre RestrictDriverInstallationToAdministrators à 1, en vérifiant le déploiement des imprimantes.");
            }
            else
            {
                c.Add("Spouleur : Point and Print", AuditStatus.Ok, "Installation de pilotes réservée aux administrateurs.", whyPp, 2);
            }
        }
    }
}
