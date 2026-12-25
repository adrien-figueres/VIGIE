using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;

namespace Vigie.Core
{
    /// <summary>Règle de pare-feu telle que relue, ou brouillon du formulaire. Propriétés : la liaison WPF ignore les champs.</summary>
    public sealed class FwRule
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string Description { get; set; } = "";
        public string Group { get; set; } = "";
        public bool Enabled { get; set; } = true;
        public bool Inbound { get; set; } = true;
        public string Action { get; set; } = "Allow";
        public string Profiles { get; set; } = "Any";
        public string Source { get; set; } = "Local";
        public string SourceName { get; set; } = "";
        public string Program { get; set; } = "Any";
        public string Package { get; set; } = "";
        /// <summary>Compte propriétaire : c'est lui qui lie une règle à son application du Store, Windows laissant Package vide en lecture.</summary>
        public string Owner { get; set; } = "";
        public string Service { get; set; } = "Any";
        public string Protocol { get; set; } = "Any";
        public string LocalPort { get; set; } = "Any";
        public string RemotePort { get; set; } = "Any";
        public string Icmp { get; set; } = "Any";
        public string LocalAddress { get; set; } = "Any";
        public string RemoteAddress { get; set; } = "Any";
        public string InterfaceType { get; set; } = "Any";
        public string Edge { get; set; } = "Block";
        public string Auth { get; set; } = "NotRequired";
        public string Encrypt { get; set; } = "NotRequired";

        /// <summary>Sans élévation, Windows refuse une partie des filtres : ports et adresses restent alors inconnus.</summary>
        public bool Known { get; set; } = true;

        public FwRule Clone() => (FwRule)MemberwiseClone();

        public bool Local => Source == "Local";
        public bool Blocks => Action == "Block";
        public bool StoreApp => Package.Length > 0 || Owner.Length > 0;
        public string Title => Name.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase) || Name.StartsWith("@", StringComparison.Ordinal) ? "Application du Store" : Name;
        public string DirText => Inbound ? "Entrant" : "Sortant";
        public string ActionText => Blocks ? "Bloque" : Action == "Allow" ? "Autorise" : Action;
        public string ProfilesText => FwPlan.ProfileLabel(Profiles);
        public string ProtoText => !Known ? "—" : Protocol == "Any" ? "Tous" : Protocol;

        public string PortText
        {
            get
            {
                if (!Known)
                {
                    return "—";
                }
                if (FwPlan.IsIcmp(Protocol))
                {
                    return Icmp == "Any" ? "Tous types" : "Type " + Icmp;
                }
                var port = Inbound ? LocalPort : RemotePort;
                return port == "Any" ? "Tous" : port;
            }
        }

        public string AppText =>
            StoreApp ? "Application du Store"
            : Program != "Any" ? System.IO.Path.GetFileName(Program)
            : Service != "Any" ? "Service " + Service
            : "Toutes";

        public string OriginText => Source == "Local" ? (Group.Length > 0 ? "Windows ou application" : "Ajoutée")
            : Source == "GroupPolicy" ? "Stratégie de groupe"
            : Source == "Dynamic" ? "Dynamique"
            : Source == "MDM" ? "Gestion à distance (MDM)"
            : Source;

        private string _hay;
        public string Haystack => _hay ??= string.Join(" ", Name, Description, Group, Program, Service, LocalPort, RemotePort, RemoteAddress, Id).ToLowerInvariant();

        /// <summary>Tout ce qui permet de recréer la règle à la main : tracé dans la Boîte noire avant une suppression.</summary>
        public string Summary =>
            Name + " (" + DirText + ", " + ActionText + ", " + (Enabled ? "active" : "inactive") + ")\n" +
            "  Profils : " + ProfilesText + "\n" +
            "  Protocole : " + Protocol + ", ports locaux " + LocalPort + ", ports distants " + RemotePort + ", ICMP " + Icmp + "\n" +
            "  Adresses : locales " + LocalAddress + ", distantes " + RemoteAddress + "\n" +
            "  Programme : " + Program + ", service " + Service + (StoreApp ? ", application du Store, identifiant " + Id : "");
    }

    public sealed class FwLogLine
    {
        public string Time { get; set; } = "";
        public string Action { get; set; } = "";
        public string Protocol { get; set; } = "";
        public string SrcIp { get; set; } = "";
        public string DstIp { get; set; } = "";
        public string SrcPort { get; set; } = "";
        public string DstPort { get; set; } = "";
        public bool Inbound { get; set; }
        public string Pid { get; set; } = "";

        public bool Dropped => Action == "DROP";
        public string ActionText => Dropped ? "Bloqué" : Action == "ALLOW" ? "Autorisé" : Action;
        public string DirText => Inbound ? "Entrant" : "Sortant";
        public string Haystack => (Time + " " + Protocol + " " + SrcIp + " " + DstIp + " " + SrcPort + " " + DstPort + " " + Pid).ToLowerInvariant();
    }

    /// <summary>Réglage de profil exposé en interrupteur. <see cref="Param"/> ne vient que de <see cref="FwPlan.Toggles"/> : il entre tel quel dans le script.</summary>
    public sealed class FwToggleDef
    {
        public string Key, Param, IfOn, IfOff, Label, Hint, Policy;
        /// <summary>Ce que coûte l'état demandé, null s'il est sans danger.</summary>
        public Func<bool, string> Danger = on => null;
    }

    /// <summary>
    /// Validation et écriture des scripts du pare-feu. Ne lit rien du système : tout se teste sans droits ni Windows Firewall.
    /// Toute valeur passe par une liste blanche ici, puis par <see cref="NetCmd.Q"/>.
    /// </summary>
    public static class FwPlan
    {
        public static readonly string[] ProfileNames = { "Domain", "Private", "Public" };

        public static readonly IReadOnlyList<FwToggleDef> Toggles = new[]
        {
            new FwToggleDef
            {
                Key = "on", Param = "Enabled", IfOn = "True", IfOff = "False", Policy = "EnableFirewall",
                Label = "Pare-feu actif", Hint = "Coupé, toutes les règles cessent de s'appliquer sur ce profil.",
                Danger = on => on ? null : "Le poste ne filtrera plus rien sur ce profil, entrant compris."
            },
            new FwToggleDef
            {
                Key = "blockin", Param = "DefaultInboundAction", IfOn = "Block", IfOff = "Allow", Policy = "DefaultInboundAction",
                Label = "Bloquer l'entrant sans règle", Hint = "Le comportement normal : seul ce qu'une règle autorise entre.",
                Danger = on => on ? null : "Tout logiciel en écoute deviendra joignable depuis le réseau, sans règle."
            },
            new FwToggleDef
            {
                Key = "blockout", Param = "DefaultOutboundAction", IfOn = "Block", IfOff = "Allow", Policy = "DefaultOutboundAction",
                Label = "Bloquer le sortant sans règle", Hint = "Mode liste blanche : chaque programme a besoin d'une règle sortante.",
                Danger = on => on ? "Tout programme sans règle sortante perd le réseau : navigateur et Windows Update compris." : null
            },
            new FwToggleDef
            {
                Key = "shields", Param = "AllowInboundRules", IfOn = "False", IfOff = "True", Policy = "DoNotAllowExceptions",
                Label = "Refuser tout l'entrant", Hint = "Ignore aussi les règles d'autorisation. Pour un réseau peu sûr.",
                Danger = on => on ? "Les règles d'autorisation entrantes seront ignorées : partage de fichiers, Bureau à distance et serveurs locaux ne répondront plus." : null
            },
            new FwToggleDef
            {
                Key = "notify", Param = "NotifyOnListen", IfOn = "True", IfOff = "False", Policy = "DisableNotifications",
                Label = "Prévenir d'un blocage", Hint = "Windows demande quoi faire quand un programme veut écouter."
            },
            new FwToggleDef
            {
                Key = "unicast", Param = "AllowUnicastResponseToMulticast", IfOn = "True", IfOff = "False", Policy = "DisableUnicastResponsesToMulticastBroadcast",
                Label = "Répondre au multicast", Hint = "Laisse revenir les réponses à une diffusion, comme DHCP et la découverte."
            },
        };

        private static readonly string[] PortWords = { "RPC", "RPCEPMap", "IPHTTPSIn", "IPHTTPSOut", "Teredo", "PlayToDiscovery" };
        private static readonly string[] AddressWords =
        {
            "Any", "LocalSubnet", "LocalSubnet4", "LocalSubnet6", "DNS", "DHCP", "WINS", "DefaultGateway",
            "Internet", "Intranet", "IntranetRemoteAccess", "PlayToDevice", "CaptivePortal", "Ply2Renderers"
        };
        private static readonly string[] Interfaces = { "Any", "Wired", "Wireless", "RemoteAccess" };
        private static readonly string[] Edges = { "Block", "Allow", "DeferToUser", "DeferToApp" };
        private static readonly string[] Actions = { "Allow", "Block" };

        // ---------- Formes ----------

        public static bool HasPorts(string protocol) => protocol == "TCP" || protocol == "UDP";
        public static bool IsIcmp(string protocol) => protocol == "ICMPv4" || protocol == "ICMPv6";

        public static string Protocol(string s)
        {
            s = (s ?? "").Trim();
            if (s == "" || s.Equals("Any", StringComparison.OrdinalIgnoreCase))
            {
                return "Any";
            }
            foreach (var k in new[] { "TCP", "UDP", "ICMPv4", "ICMPv6" })
            {
                if (s.Equals(k, StringComparison.OrdinalIgnoreCase))
                {
                    return k;
                }
            }
            return s == "6" ? "TCP" : s == "17" ? "UDP" : s == "1" ? "ICMPv4" : s == "58" ? "ICMPv6" : s;
        }

        /// <summary>Liste normalisée : sans espaces, « Any » si vide.</summary>
        public static string List(string s)
        {
            var parts = Split(s);
            return parts.Length == 0 ? "Any" : string.Join(",", parts);
        }

        private static string[] Split(string s) =>
            (s ?? "").Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()).Where(x => x.Length > 0).ToArray();

        /// <summary>« Domain, Private, Public » vaut « Any » : Windows écrit l'un ou l'autre selon l'origine de la règle.</summary>
        public static string Profiles(string s)
        {
            var parts = Split(s);
            if (parts.Length == 0 || parts.Any(p => p == "Any" || p == "NotApplicable"))
            {
                return "Any";
            }
            var known = ProfileNames.Where(n => parts.Contains(n, StringComparer.OrdinalIgnoreCase)).ToArray();
            return known.Length == 3 ? "Any" : string.Join(",", known);
        }

        public static string ProfileLabel(string s)
        {
            var p = Profiles(s);
            return p == "Any" ? "Tous" : string.Join(", ", Split(p).Select(Label));
        }

        public static string Label(string profile) => profile == "Domain" ? "Domaine" : profile == "Private" ? "Privé" : profile == "Public" ? "Public" : profile;

        // ---------- Validation ----------

        public static string CheckPorts(string s)
        {
            foreach (var p in Split(s))
            {
                if (p.Equals("Any", StringComparison.OrdinalIgnoreCase) || PortWords.Contains(p, StringComparer.OrdinalIgnoreCase))
                {
                    continue;
                }
                var range = p.Split('-');
                if (range.Length > 2 || !range.All(IsPort))
                {
                    return "Port invalide : " + p;
                }
                if (range.Length == 2 && int.Parse(range[0]) > int.Parse(range[1]))
                {
                    return "Plage inversée : " + p;
                }
            }
            return null;
        }

        private static bool IsPort(string s) => Regex.IsMatch(s, @"^\d{1,5}$") && int.Parse(s) <= 65535;

        public static string CheckAddresses(string s)
        {
            foreach (var a in Split(s))
            {
                if (!AddressWords.Contains(a, StringComparer.OrdinalIgnoreCase) && !IsAddress(a))
                {
                    return "Adresse invalide : " + a;
                }
            }
            return null;
        }

        private static bool IsAddress(string a)
        {
            var range = a.Split('-');
            if (range.Length == 2)
            {
                return IsIp(range[0]) && IsIp(range[1]) && range[0].Contains(':') == range[1].Contains(':');
            }
            if (range.Length != 1)
            {
                return false;
            }

            var mask = a.Split('/');
            if (mask.Length == 1)
            {
                return IsIp(a);
            }
            if (mask.Length != 2 || !IsIp(mask[0]))
            {
                return false;
            }
            if (IsIp(mask[1]))
            {
                return mask[0].Contains(':') == mask[1].Contains(':');
            }
            return Regex.IsMatch(mask[1], @"^\d{1,3}$") && int.Parse(mask[1]) <= (mask[0].Contains(':') ? 128 : 32);
        }

        // IPAddress.TryParse accepte « 1 » ou « 10.1 », que le pare-feu refuserait.
        private static bool IsIp(string s) =>
            (s.Contains(':') || Regex.IsMatch(s, @"^\d{1,3}(\.\d{1,3}){3}$")) && !s.Contains('%') && IPAddress.TryParse(s, out _);

        public static string CheckProgram(string s)
        {
            s = (s ?? "").Trim();
            if (s == "" || s.Equals("Any", StringComparison.OrdinalIgnoreCase) || s.Equals("System", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
            if (s.Length > 512 || s.IndexOfAny(new[] { '"', '*', '?', '<', '>', '|' }) >= 0 || s.Any(char.IsControl))
            {
                return "Chemin de programme invalide.";
            }
            return Regex.IsMatch(s, @"^([A-Za-z]:\\|%[A-Za-z0-9_()]+%\\)") ? null : "Le programme doit être un chemin complet, comme C:\\Outils\\app.exe.";
        }

        public static string CheckService(string s)
        {
            s = (s ?? "").Trim();
            return s == "" || s == "*" || Regex.IsMatch(s, @"^[\p{L}\p{N} _.$@+\-]{1,256}$") ? null : "Nom de service invalide.";
        }

        public static string CheckIcmp(string s)
        {
            foreach (var t in Split(s))
            {
                if (t.Equals("Any", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                var m = Regex.Match(t, @"^(\d{1,3})(:(\d{1,3}))?$");
                if (!m.Success || int.Parse(m.Groups[1].Value) > 255 || (m.Groups[3].Success && int.Parse(m.Groups[3].Value) > 255))
                {
                    return "Type ICMP invalide : " + t;
                }
            }
            return null;
        }

        public static string CheckProtocol(string s)
        {
            s = Protocol(s);
            if (s == "Any" || HasPorts(s) || IsIcmp(s))
            {
                return null;
            }
            return Regex.IsMatch(s, @"^\d{1,3}$") && int.Parse(s) <= 255 ? null : "Protocole invalide : " + s;
        }

        // Le séparateur « | » est celui du format de stockage des règles : Windows le refuse dans un nom.
        private static string CheckText(string s, string label, int max, bool required)
        {
            s = (s ?? "").Trim();
            if (required && s.Length == 0)
            {
                return label + " obligatoire.";
            }
            if (s.Length > max)
            {
                return label + " trop long.";
            }
            return s.IndexOf('|') >= 0 || s.Any(char.IsControl) ? label + " : caractère refusé." : null;
        }

        /// <summary>Première erreur du brouillon, null s'il est valide. Avec <paramref name="before"/>, seul ce qui change est contrôlé : une règle de Windows peut porter une forme que le formulaire ne produit pas.</summary>
        public static string Check(FwRule d, FwRule before = null)
        {
            bool New(Func<FwRule, string> f) => before == null || f(d) != f(before);

            string e = null;
            if (New(r => r.Name))
            {
                e ??= CheckText(d.Name, "Nom", 400, true);
            }
            if (New(r => r.Description))
            {
                e ??= CheckText(d.Description, "Description", 1000, false);
            }
            if (New(r => r.Protocol))
            {
                e ??= CheckProtocol(d.Protocol);
            }
            if (HasPorts(d.Protocol))
            {
                if (New(r => r.LocalPort))
                {
                    e ??= CheckPorts(d.LocalPort);
                }
                if (New(r => r.RemotePort))
                {
                    e ??= CheckPorts(d.RemotePort);
                }
            }
            if (IsIcmp(d.Protocol) && New(r => r.Icmp))
            {
                e ??= CheckIcmp(d.Icmp);
            }
            if (New(r => r.LocalAddress))
            {
                e ??= CheckAddresses(d.LocalAddress);
            }
            if (New(r => r.RemoteAddress))
            {
                e ??= CheckAddresses(d.RemoteAddress);
            }
            if (New(r => r.Program))
            {
                e ??= CheckProgram(d.Program);
            }
            if (New(r => r.Service))
            {
                e ??= CheckService(d.Service);
            }
            if (New(r => r.Action) && !Actions.Contains(d.Action))
            {
                e ??= "Action invalide.";
            }
            if (New(r => r.InterfaceType) && !Interfaces.Contains(d.InterfaceType))
            {
                e ??= "Type de carte invalide.";
            }
            if (New(r => r.Edge) && !Edges.Contains(d.Edge))
            {
                e ??= "Traversée invalide.";
            }
            if (New(r => r.Profiles) && d.Profiles.Length == 0)
            {
                e ??= "Cochez au moins un profil.";
            }
            return e;
        }

        /// <summary>Ce qui mérite une confirmation renforcée, null si la règle reste ciblée.</summary>
        public static string Alert(FwRule d, bool remote)
        {
            var wide = !d.StoreApp && d.Program == "Any" && d.Service == "Any" && d.RemoteAddress == "Any";
            var allPorts = !HasPorts(d.Protocol) || (d.Inbound ? d.LocalPort : d.RemotePort) == "Any";
            if (d.Enabled && d.Inbound && !d.Blocks && wide && allPorts && d.Protocol == "Any")
            {
                return "Cette règle laisse entrer tout le trafic : le pare-feu ne filtrerait plus rien sur ces profils.";
            }
            if (d.Enabled && d.Blocks && wide && allPorts)
            {
                return (d.Inbound ? "Cette règle bloque tout l'entrant" : "Cette règle bloque tout le sortant") +
                    ", et un blocage l'emporte sur toute autorisation. Vigie comme le reste du poste peuvent perdre le réseau.";
            }
            if (remote && d.Enabled && d.Blocks && d.Inbound && (d.Protocol == "Any" || d.Protocol == "TCP") && PortIncludes(d.LocalPort, 3389))
            {
                return "Cette règle bloque le Bureau à distance : vous êtes en session à distance, elle vous couperait de cette machine.";
            }
            return null;
        }

        private static bool PortIncludes(string ports, int port)
        {
            foreach (var p in Split(ports))
            {
                if (p == "Any")
                {
                    return true;
                }
                var r = p.Split('-');
                if (r.All(x => int.TryParse(x, out _)) && int.Parse(r[0]) <= port && port <= int.Parse(r[r.Length - 1]))
                {
                    return true;
                }
            }
            return false;
        }

        // ---------- Scripts ----------

        private static string Q(string s) => NetCmd.Q(s);
        private static string QList(string s) => "@(" + string.Join(",", Split(s).Select(Q)) + ")";
        private static string Bool(bool b) => b ? "True" : "False";

        /// <summary>Le message d'erreur sort sur une ligne, sans l'enveloppe CLIXML que PowerShell peut produire.</summary>
        private static string Wrap(string body) =>
            "$ErrorActionPreference='Stop';try{" + body + "}catch{[Console]::Error.WriteLine($_.Exception.Message);exit 1}";

        // -Name accepte les jokers et les identifiants contiennent des chemins : une règle ne se désigne que par égalité stricte.
        private static string Pick(string cmdlet, string[] ids) =>
            "$ids=@(" + string.Join(",", ids.Select(Q)) + ");" +
            "$r=@(" + cmdlet + " -PolicyStore PersistentStore|Where-Object{$ids -contains $_.InstanceID});" +
            "if($r.Count -ne $ids.Count){throw 'Règle introuvable dans la configuration locale : relisez la liste.'};";

        private static string Common(FwRule d, bool create)
        {
            var a = new List<string>();
            if (create)
            {
                a.Add("-DisplayName " + Q(d.Name.Trim()));
            }
            if (d.Description.Trim().Length > 0)
            {
                a.Add("-Description " + Q(d.Description.Trim()));
            }
            a.Add("-Enabled " + Bool(d.Enabled));
            a.Add("-Direction " + (d.Inbound ? "Inbound" : "Outbound"));
            a.Add("-Action " + Q(d.Action));
            a.Add("-Profile " + Q(Profiles(d.Profiles)));
            a.Add(ProtocolArgs(d));
            a.Add("-LocalAddress " + QList(d.LocalAddress));
            a.Add("-RemoteAddress " + QList(d.RemoteAddress));
            if (d.Program != "Any")
            {
                a.Add("-Program " + Q(d.Program));
            }
            if (d.Service != "Any")
            {
                a.Add("-Service " + Q(d.Service));
            }
            if (d.InterfaceType != "Any")
            {
                a.Add("-InterfaceType " + Q(d.InterfaceType));
            }
            if (d.Inbound && d.Edge != "Block")
            {
                a.Add("-EdgeTraversalPolicy " + Q(d.Edge));
            }
            if (d.Auth != "NotRequired" || d.Encrypt != "NotRequired")
            {
                a.Add(SecurityArgs(d));
            }
            return string.Join(" ", a);
        }

        private static string ProtocolArgs(FwRule d)
        {
            var p = "-Protocol " + Q(d.Protocol);
            if (HasPorts(d.Protocol))
            {
                return p + " -LocalPort " + QList(d.LocalPort) + " -RemotePort " + QList(d.RemotePort);
            }
            return IsIcmp(d.Protocol) ? p + " -IcmpType " + QList(d.Icmp) : p;
        }

        private static string SecurityArgs(FwRule d) => "-Authentication " + Q(d.Auth) + " -Encryption " + Q(d.Encrypt);

        // Ce qu'une rubrique compare : les ports d'une règle ICMP ne signifient rien, Windows y laisse parfois « RPC ».
        private static string PortPart(FwRule r) =>
            r.Protocol + "|" + (HasPorts(r.Protocol) ? List(r.LocalPort) + "|" + List(r.RemotePort) : "") + "|" + (IsIcmp(r.Protocol) ? List(r.Icmp) : "");

        /// <summary>Écrit l'identifiant de la nouvelle règle sur la sortie.</summary>
        public static string Create(FwRule d) =>
            Wrap("$n=New-NetFirewallRule -PolicyStore PersistentStore " + Common(d, true) + ";$n.InstanceID");

        /// <summary>Script de modification, null si rien ne change. Seul ce qui a changé est écrit : renommer une règle de Windows ne doit pas figer le reste.</summary>
        public static string Update(FwRule before, FwRule d)
        {
            var a = new List<string>();
            if (d.Name.Trim() != before.Name)
            {
                a.Add("-NewDisplayName " + Q(d.Name.Trim()));
            }
            if (d.Description.Trim() != before.Description)
            {
                a.Add("-Description " + Q(d.Description.Trim()));
            }
            if (d.Enabled != before.Enabled)
            {
                a.Add("-Enabled " + Bool(d.Enabled));
            }
            if (d.Inbound != before.Inbound)
            {
                a.Add("-Direction " + (d.Inbound ? "Inbound" : "Outbound"));
            }
            if (d.Action != before.Action)
            {
                a.Add("-Action " + Q(d.Action));
            }
            if (Profiles(d.Profiles) != Profiles(before.Profiles))
            {
                a.Add("-Profile " + Q(Profiles(d.Profiles)));
            }
            if (PortPart(d) != PortPart(before))
            {
                a.Add(ProtocolArgs(d));
            }
            if (List(d.LocalAddress) != List(before.LocalAddress))
            {
                a.Add("-LocalAddress " + QList(d.LocalAddress));
            }
            if (List(d.RemoteAddress) != List(before.RemoteAddress))
            {
                a.Add("-RemoteAddress " + QList(d.RemoteAddress));
            }
            if (d.Program != before.Program)
            {
                a.Add("-Program " + Q(d.Program));
            }
            if (d.Service != before.Service)
            {
                a.Add("-Service " + Q(d.Service));
            }
            if (d.InterfaceType != before.InterfaceType)
            {
                a.Add("-InterfaceType " + Q(d.InterfaceType));
            }
            // La traversée n'existe qu'en entrant : passer en sortant impose de la retirer.
            var edge = d.Inbound ? d.Edge : "Block";
            if (edge != before.Edge)
            {
                a.Add("-EdgeTraversalPolicy " + Q(edge));
            }
            if (d.Auth != before.Auth || d.Encrypt != before.Encrypt)
            {
                a.Add(SecurityArgs(d));
            }
            if (a.Count == 0)
            {
                return null;
            }
            return Wrap(Pick("Get-NetFirewallRule", new[] { before.Id }) + "$r|Set-NetFirewallRule " + string.Join(" ", a));
        }

        public static string Switch(IEnumerable<string> ids, bool on) =>
            Wrap(Pick("Get-NetFirewallRule", ids.ToArray()) + "$r|" + (on ? "Enable" : "Disable") + "-NetFirewallRule");

        public static string Delete(IEnumerable<string> ids) =>
            Wrap(Pick("Get-NetFirewallRule", ids.ToArray()) + "$r|Remove-NetFirewallRule");

        public static string SwitchIpsec(IEnumerable<string> ids, bool on) =>
            Wrap(Pick("Get-NetIPsecRule", ids.ToArray()) + "$r|" + (on ? "Enable" : "Disable") + "-NetIPsecRule");

        public static string DeleteIpsec(IEnumerable<string> ids) =>
            Wrap(Pick("Get-NetIPsecRule", ids.ToArray()) + "$r|Remove-NetIPsecRule");

        private static string Profile(string profile) =>
            ProfileNames.Contains(profile) ? profile : throw new ArgumentException("Profil inconnu : " + profile);

        public static string SetToggle(string profile, FwToggleDef t, bool on) =>
            Wrap("Set-NetFirewallProfile -Profile " + Profile(profile) + " -PolicyStore PersistentStore -" + t.Param + " " + (on ? t.IfOn : t.IfOff));

        /// <summary>Vider la liste passe par « NotConfigured » : une liste vide serait refusée.</summary>
        public static string SetExcluded(string profile, IEnumerable<string> aliases)
        {
            var list = aliases.ToArray();
            return Wrap("Set-NetFirewallProfile -Profile " + Profile(profile) + " -PolicyStore PersistentStore -DisabledInterfaceAliases @(" +
                (list.Length == 0 ? "'NotConfigured'" : string.Join(",", list.Select(Q))) + ")");
        }

        public static string SetLogging(bool blocked, bool allowed, int sizeKb) =>
            Wrap("Set-NetFirewallProfile -All -PolicyStore PersistentStore -LogBlocked " + Bool(blocked) + " -LogAllowed " + Bool(allowed) +
                " -LogMaxSizeKilobytes " + Math.Max(1, Math.Min(32767, sizeKb)).ToString(CultureInfo.InvariantCulture));

        public static string SetCategory(int ifIndex, bool isPrivate) =>
            Wrap("Set-NetConnectionProfile -InterfaceIndex " + ifIndex.ToString(CultureInfo.InvariantCulture) + " -NetworkCategory " + (isPrivate ? "Private" : "Public"));

        // ---------- Modèles et journal ----------

        public static FwRule Preset(string kind)
        {
            switch (kind)
            {
                case "port": return new FwRule { Name = "Ouvrir le port 8080", Protocol = "TCP", LocalPort = "8080", Profiles = "Private" };
                case "program": return new FwRule { Name = "Bloquer un programme", Inbound = false, Action = "Block" };
                case "ping": return new FwRule { Name = "Répondre au ping", Protocol = "ICMPv4", Icmp = "8", Profiles = "Private" };
                case "address": return new FwRule { Name = "Bloquer une adresse", Action = "Block", RemoteAddress = "203.0.113.10" };
                default: return new FwRule { Name = "Nouvelle règle" };
            }
        }

        /// <summary>Brouillon d'autorisation tiré d'une ligne du journal. Il repasse par <see cref="Check"/> : le journal n'est pas une source de confiance.</summary>
        public static FwRule FromLog(FwLogLine l)
        {
            var proto = l.Protocol.Equals("ICMP", StringComparison.OrdinalIgnoreCase) ? "ICMPv4" : Protocol(l.Protocol);
            var port = l.DstPort == "-" ? "Any" : l.DstPort;
            var r = new FwRule
            {
                Name = "Autoriser " + proto + (port == "Any" ? "" : " " + port) + (l.Inbound ? " depuis " + l.SrcIp : " vers " + l.DstIp),
                Inbound = l.Inbound,
                Protocol = proto,
                RemoteAddress = l.Inbound ? l.SrcIp : l.DstIp,
            };
            if (HasPorts(proto))
            {
                if (l.Inbound)
                {
                    r.LocalPort = port;
                }
                else
                {
                    r.RemotePort = port;
                }
            }
            return r;
        }

        private static readonly string[] DefaultFields = { "date", "time", "action", "protocol", "src-ip", "dst-ip", "src-port", "dst-port", "size", "tcpflags", "tcpsyn", "tcpack", "tcpwin", "icmptype", "icmpcode", "info", "path", "pid" };

        /// <summary>Lignes du journal W3C, la plus récente d'abord. L'ordre des colonnes vient de l'en-tête, qui varie selon la version de Windows.</summary>
        public static List<FwLogLine> ParseLog(IEnumerable<string> lines, string fieldsHeader = null)
        {
            var fields = Columns(fieldsHeader) ?? DefaultFields;
            var result = new List<FwLogLine>();
            foreach (var line in lines)
            {
                if (line.StartsWith("#", StringComparison.Ordinal))
                {
                    fields = Columns(line) ?? fields;
                    continue;
                }
                var c = line.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                if (c.Length < 8)
                {
                    continue;
                }
                string Get(string name)
                {
                    var i = Array.IndexOf(fields, name);
                    return i >= 0 && i < c.Length ? c[i] : "";
                }
                result.Add(new FwLogLine
                {
                    Time = (Get("date") + " " + Get("time")).Trim(),
                    Action = Get("action"),
                    Protocol = Get("protocol"),
                    SrcIp = Get("src-ip"),
                    DstIp = Get("dst-ip"),
                    SrcPort = Get("src-port"),
                    DstPort = Get("dst-port"),
                    Inbound = Get("path") == "RECEIVE",
                    Pid = Get("pid")
                });
            }
            result.Reverse();
            return result;
        }

        private static string[] Columns(string header) =>
            header != null && header.StartsWith("#Fields:", StringComparison.OrdinalIgnoreCase)
                ? header.Substring(8).Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries)
                : null;
    }
}
