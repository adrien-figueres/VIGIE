using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Vigie.Core
{
    public sealed class FwToggle
    {
        public FwProfile Profile { get; set; }
        public FwToggleDef Def { get; set; }
        public bool On { get; set; }
        public bool Locked { get; set; }
        public bool Free => !Locked;
        public string Label => Def.Label;
        public string Hint => Locked ? "Imposé par une stratégie de groupe." : Def.Hint;
    }

    public sealed class FwProfile
    {
        public string Name { get; set; }
        public string Label => FwPlan.Label(Name);
        public bool InUse { get; set; }
        public bool LocalRules { get; set; } = true;
        public string LogFile { get; set; } = "";
        public int LogSize { get; set; }
        public bool LogBlocked { get; set; }
        public bool LogAllowed { get; set; }
        public string[] Excluded { get; set; } = new string[0];
        public List<FwToggle> Toggles { get; set; } = new List<FwToggle>();
        public string ExcludedText => Excluded.Length == 0 ? "Aucune carte exclue" : "Exclues : " + string.Join(", ", Excluded);
        public bool Enabled => Toggles.FirstOrDefault(t => t.Def.Key == "on")?.On == true;
    }

    public sealed class FwNetwork
    {
        public string Name { get; set; }
        public string Alias { get; set; }
        public int Index { get; set; }
        public string Category { get; set; }
        public string Connectivity { get; set; }
        public bool Private => Category == "Private";
        public bool CanChange => Category != "DomainAuthenticated";
        public string Line => Alias + (Connectivity == "Internet" ? ", accès Internet" : "");
    }

    public sealed class FwState
    {
        public bool Available;
        public bool ServiceRunning;
        public List<FwProfile> Profiles = new List<FwProfile>();
        public List<FwNetwork> Networks = new List<FwNetwork>();
        public List<string> Adapters = new List<string>();
        public List<string> OtherProducts = new List<string>();
    }

    public sealed class FwIpsecRule
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public bool Enabled { get; set; }
        public string Mode { get; set; }
        public string InSecurity { get; set; }
        public string OutSecurity { get; set; }
        public string Profiles { get; set; }
        public string Source { get; set; }
        public bool Local => Source == "Local";
        public string StateText => Enabled ? "Active" : "Inactive";
        public string ProfilesText => FwPlan.ProfileLabel(Profiles);
    }

    public sealed class FwLogRead
    {
        public List<FwLogLine> Lines = new List<FwLogLine>();
        public string Problem;
    }

    /// <summary>Lecture du pare-feu Windows, et les opérations qui passent par netsh.</summary>
    public static class Firewall
    {
        private const int TailBytes = 512 * 1024;

        // Le magasin actif dit ce qui s'applique vraiment, stratégies comprises. Le registre des stratégies reste lisible sans élévation, pas le magasin RSOP.
        private const string StateScript = @"
$e='SilentlyContinue';
$pol={param($n) foreach($k in ""HKLM:\SOFTWARE\Policies\Microsoft\WindowsFirewall\${n}Profile""){if(Test-Path $k){(Get-Item $k).Property}}};
$svc=Get-Service mpssvc -ErrorAction $e;
[pscustomobject]@{
 Svc=""$($svc.Status)"";
 P=@(Get-NetFirewallProfile -PolicyStore ActiveStore -ErrorAction $e|ForEach-Object{[pscustomobject]@{
  Name=""$($_.Name)"";Enabled=""$($_.Enabled)"";DefaultInboundAction=""$($_.DefaultInboundAction)"";DefaultOutboundAction=""$($_.DefaultOutboundAction)"";
  AllowInboundRules=""$($_.AllowInboundRules)"";NotifyOnListen=""$($_.NotifyOnListen)"";AllowUnicastResponseToMulticast=""$($_.AllowUnicastResponseToMulticast)"";
  AllowLocalFirewallRules=""$($_.AllowLocalFirewallRules)"";LogFileName=""$($_.LogFileName)"";LogMaxSizeKilobytes=[int]$_.LogMaxSizeKilobytes;
  LogBlocked=""$($_.LogBlocked)"";LogAllowed=""$($_.LogAllowed)"";Excluded=@($_.DisabledInterfaceAliases|ForEach-Object{""$_""});Policy=@(& $pol $_.Name)
 }});
 N=@(Get-NetConnectionProfile -ErrorAction $e|ForEach-Object{[pscustomobject]@{
  Name=""$($_.Name)"";Alias=""$($_.InterfaceAlias)"";Index=[int]$_.InterfaceIndex;Category=""$($_.NetworkCategory)"";V4=""$($_.IPv4Connectivity)""
 }});
 A=@(Get-NetAdapter -ErrorAction $e|Where-Object{$_.Status -ne 'Not Present'}|ForEach-Object{""$($_.Name)""});
 T=@(Get-CimInstance -Namespace root/SecurityCenter2 -ClassName FirewallProduct -ErrorAction $e|ForEach-Object{""$($_.displayName)""})
}";

        // Les filtres se lisent en une fois et se recollent par identifiant : les demander règle par règle prendrait des minutes.
        // Sans élévation, Windows arrête leur énumération en cours de route : une règle sans filtre reste affichée, « Known » à faux.
        private const string RulesScript = @"
$e='SilentlyContinue';$st='ActiveStore';
$map={param($c) $h=@{};& $c -PolicyStore $st -ErrorAction $e|ForEach-Object{$h[$_.InstanceID]=$_};$h};
$pf=& $map 'Get-NetFirewallPortFilter';$af=& $map 'Get-NetFirewallApplicationFilter';$sf=& $map 'Get-NetFirewallServiceFilter';
$nf=& $map 'Get-NetFirewallAddressFilter';$tf=& $map 'Get-NetFirewallInterfaceTypeFilter';$xf=& $map 'Get-NetFirewallSecurityFilter';
Get-NetFirewallRule -PolicyStore $st|ForEach-Object{
 $i=$_.InstanceID;$p=$pf[$i];$a=$af[$i];$s=$sf[$i];$n=$nf[$i];$t=$tf[$i];$x=$xf[$i];
 [pscustomobject]@{
  Id=$i;Name=""$($_.DisplayName)"";Desc=""$($_.Description)"";Group=""$($_.DisplayGroup)"";On=(""$($_.Enabled)"" -eq 'True');In=(""$($_.Direction)"" -eq 'Inbound');
  Action=""$($_.Action)"";Prof=""$($_.Profile)"";Edge=""$($_.EdgeTraversalPolicy)"";Owner=""$($_.Owner)"";Src=""$($_.PolicyStoreSourceType)"";SrcName=""$($_.PolicyStoreSource)"";
  Known=[bool]($p -and $n);Proto=""$($p.Protocol)"";LP=($p.LocalPort -join ',');RP=($p.RemotePort -join ',');Icmp=($p.IcmpType -join ',');
  LA=($n.LocalAddress -join ',');RA=($n.RemoteAddress -join ',');Prog=""$($a.Program)"";Pkg=""$($a.Package)"";Svc=""$($s.Service)"";
  If=""$($t.InterfaceType)"";Auth=""$($x.Authentication)"";Enc=""$($x.Encryption)""
 }
}";

        private const string IpsecScript = @"
Get-NetIPsecRule -PolicyStore ActiveStore -ErrorAction SilentlyContinue|ForEach-Object{[pscustomobject]@{
 Id=$_.InstanceID;Name=""$($_.DisplayName)"";On=(""$($_.Enabled)"" -eq 'True');Mode=""$($_.Mode)"";In=""$($_.InboundSecurity)"";Out=""$($_.OutboundSecurity)"";
 Prof=""$($_.Profile)"";Src=""$($_.PolicyStoreSourceType)""
}}";

        public static async Task<FwState> ReadState()
        {
            var rows = await Sh.PsRows(StateScript, 4).ConfigureAwait(false);
            var state = new FwState();
            var r = rows.FirstOrDefault();
            if (r == null)
            {
                return state;
            }

            state.ServiceRunning = r.S("Svc") == "Running";
            state.Networks = r.Rows("N").Select(n => new FwNetwork
            {
                Name = n.S("Name"),
                Alias = n.S("Alias"),
                Index = (int)n.L("Index"),
                Category = n.S("Category"),
                Connectivity = n.S("V4")
            }).ToList();
            state.Adapters = Json.Strings(r["A"]).ToList();
            state.OtherProducts = Json.Strings(r["T"]).Where(n => n.IndexOf("Windows", StringComparison.OrdinalIgnoreCase) < 0 && n.IndexOf("Microsoft", StringComparison.OrdinalIgnoreCase) < 0).ToList();

            var active = new HashSet<string>(state.Networks.Select(n => n.Category == "DomainAuthenticated" ? "Domain" : n.Category));
            state.Profiles = r.Rows("P").Select(p => ToProfile(p, active)).OrderBy(p => Array.IndexOf(FwPlan.ProfileNames, p.Name)).ToList();
            state.Available = state.Profiles.Count > 0;
            return state;
        }

        private static FwProfile ToProfile(Row r, HashSet<string> active)
        {
            var policy = new HashSet<string>(Json.Strings(r["Policy"]));
            var p = new FwProfile
            {
                Name = r.S("Name"),
                InUse = active.Contains(r.S("Name")),
                LocalRules = r.S("AllowLocalFirewallRules") != "False",
                LogFile = r.S("LogFileName"),
                LogSize = (int)r.L("LogMaxSizeKilobytes"),
                LogBlocked = r.S("LogBlocked") == "True",
                LogAllowed = r.S("LogAllowed") == "True",
                Excluded = Json.Strings(r["Excluded"]).Where(a => a.Length > 0 && a != "NotConfigured").ToArray()
            };
            foreach (var t in FwPlan.Toggles)
            {
                p.Toggles.Add(new FwToggle { Profile = p, Def = t, On = r.S(t.Param) == t.IfOn, Locked = policy.Contains(t.Policy) });
            }
            return p;
        }

        public static async Task<List<FwRule>> ReadRules()
        {
            var rows = await Sh.PsRows(RulesScript, 2).ConfigureAwait(false);
            return rows.Select(ToRule).OrderBy(r => r.Title, StringComparer.CurrentCultureIgnoreCase).ToList();
        }

        private static FwRule ToRule(Row r)
        {
            string Or(string k) => r.S(k).Length > 0 ? r.S(k) : "Any";
            return new FwRule
            {
                Id = r.S("Id"),
                Name = r.S("Name"),
                Description = r.S("Desc"),
                Group = r.S("Group"),
                Enabled = r.B("On"),
                Inbound = r.B("In"),
                Action = r.S("Action"),
                Profiles = FwPlan.Profiles(r.S("Prof")),
                Edge = r.S("Edge"),
                Source = r.S("Src"),
                SourceName = r.S("SrcName"),
                Known = r.B("Known"),
                Protocol = FwPlan.Protocol(r.S("Proto")),
                LocalPort = FwPlan.List(r.S("LP")),
                RemotePort = FwPlan.List(r.S("RP")),
                Icmp = FwPlan.List(r.S("Icmp")),
                LocalAddress = FwPlan.List(r.S("LA")),
                RemoteAddress = FwPlan.List(r.S("RA")),
                Program = Or("Prog"),
                Package = r.S("Pkg"),
                Owner = r.S("Owner"),
                Service = Or("Svc"),
                InterfaceType = Or("If"),
                Auth = r.S("Auth").Length > 0 ? r.S("Auth") : "NotRequired",
                Encrypt = r.S("Enc").Length > 0 ? r.S("Enc") : "NotRequired"
            };
        }

        public static async Task<List<FwIpsecRule>> ReadIpsec()
        {
            var rows = await Sh.PsRows(IpsecScript, 2).ConfigureAwait(false);
            return rows.Select(r => new FwIpsecRule
            {
                Id = r.S("Id"),
                Name = r.S("Name"),
                Enabled = r.B("On"),
                Mode = r.S("Mode"),
                InSecurity = r.S("In"),
                OutSecurity = r.S("Out"),
                Profiles = r.S("Prof"),
                Source = r.S("Src")
            }).OrderBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        }

        /// <summary>Fin du journal : il peut peser 32 Mo, et seul le récent intéresse.</summary>
        public static Task<FwLogRead> ReadLog(string path) => Task.Run(() =>
        {
            var read = new FwLogRead();
            try
            {
                using var f = new FileStream(Environment.ExpandEnvironmentVariables(path), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var head = new byte[Math.Min(f.Length, 1024)];
                var headRead = f.Read(head, 0, head.Length);
                var fields = Encoding.ASCII.GetString(head, 0, headRead).Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("#Fields:", StringComparison.Ordinal));

                var from = Math.Max(0, f.Length - TailBytes);
                f.Seek(from, SeekOrigin.Begin);
                var tail = new byte[f.Length - from];
                var got = f.Read(tail, 0, tail.Length);
                var lines = Encoding.ASCII.GetString(tail, 0, got).Split('\n').Select(l => l.TrimEnd('\r'));
                read.Lines = FwPlan.ParseLog(from > 0 ? lines.Skip(1) : lines, fields);
            }
            catch (FileNotFoundException)
            {
                read.Problem = "Aucun journal pour l'instant : activez la consignation, Windows crée le fichier au premier événement.";
            }
            catch (DirectoryNotFoundException)
            {
                read.Problem = "Aucun journal pour l'instant : activez la consignation, Windows crée le fichier au premier événement.";
            }
            catch (UnauthorizedAccessException)
            {
                read.Problem = "Le journal n'est lisible qu'en administrateur.";
            }
            catch (Exception ex)
            {
                read.Problem = "Journal illisible : " + ex.Message;
            }
            return read;
        });

        // ---------- netsh ----------

        private static string Quoted(string path) =>
            path.IndexOf('"') >= 0 ? throw new ArgumentException("Chemin invalide.") : "\"" + path + "\"";

        public static Task<ShResult> Export(string path) => Sh.Run(Sh.System32("netsh.exe"), "advfirewall export " + Quoted(path));
        public static Task<ShResult> Import(string path) => Sh.Run(Sh.System32("netsh.exe"), "advfirewall import " + Quoted(path));
        public static Task<ShResult> Reset() => Sh.Run(Sh.System32("netsh.exe"), "advfirewall reset");
    }
}
