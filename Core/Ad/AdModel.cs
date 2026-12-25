using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace Vigie.Core.Ad
{
    public enum AdKind { User, Group, Computer, Unit, Container, Contact, Other }

    /// <summary>Le domaine tel que le décrivent RootDSE, l'objet domaine et la partition de configuration.</summary>
    public sealed class AdDomain
    {
        public string Dn, DnsName, NetBios, Forest, ConfigDn, SchemaDn, Server;
        public int DomainLevel = -1, ForestLevel = -1;
        public DateTime? Created;
        public int MinPasswordLength, PasswordHistory, LockoutThreshold, MachineQuota;
        public TimeSpan MaxPasswordAge, LockoutDuration;
        public bool Complexity;
        public string PdcOwner, RidOwner, InfraOwner, SchemaOwner, NamingOwner;
        public List<AdController> Controllers = new List<AdController>();
        public List<AdSite> Sites = new List<AdSite>();
        public List<AdTrust> Trusts = new List<AdTrust>();
    }

    public sealed class AdController
    {
        public string Name, DnsName, Site, Os, Addresses;
        public bool GlobalCatalog, ReadOnly;
    }

    public sealed class AdSite
    {
        public string Name, Dn;
        public List<string> Subnets = new List<string>();
        public List<string> Links = new List<string>();
    }

    public sealed class AdTrust
    {
        public string Partner, Direction, Type;
    }

    /// <summary>Un objet de l'annuaire. Ce qui en vient est affiché, jamais inséré tel quel dans un filtre ou un script.</summary>
    public sealed class AdObject
    {
        // Des propriétés, pas des champs : les tableaux et listes WPF ne lisent que des propriétés par liaison.
        public AdKind Kind { get; set; }
        public string Dn { get; set; }
        public string Name { get; set; }
        public string Sam { get; set; }
        public string Upn { get; set; }
        public string DisplayName { get; set; }
        public string Description { get; set; }
        public string Mail { get; set; }
        public string Os { get; set; }
        public string DnsHost { get; set; }
        public string ManagedBy { get; set; }
        public string Parent { get; set; }
        public int Uac { get; set; }
        public int GroupType { get; set; }
        public int Members { get; set; }
        public DateTime? LastLogon { get; set; }
        public DateTime? PasswordSet { get; set; }
        public DateTime? Created { get; set; }
        public DateTime? LockedSince { get; set; }
        public List<string> MemberOf { get; set; } = new List<string>();
        public string GpLink { get; set; }
        public bool BlockInheritance { get; set; }

        public bool Disabled => (Uac & 0x2) != 0;
        public bool Locked => LockedSince.HasValue;
        public bool PasswordNeverExpires => (Uac & 0x10000) != 0;

        // Lu par les liaisons des tableaux.
        public string KindText => AdText.Kind(Kind, GroupType);
        public string StateText => Kind == AdKind.User || Kind == AdKind.Computer ? (Disabled ? "Désactivé" : Locked ? "Verrouillé" : "Actif") : "";
        public string LastLogonText => LastLogon.HasValue ? AdText.Date(LastLogon.Value, "d MMM yyyy") : "";
        public string Location => AdNames.Readable(Parent);
    }

    public sealed class AdGpo
    {
        public string Guid { get; set; }
        public string Name { get; set; }
        public string Dn { get; set; }
        public string WmiFilter { get; set; }
        public int Version { get; set; }
        public int Flags { get; set; }
        public DateTime? Changed { get; set; }
        public List<AdGpoLink> Links { get; set; } = new List<AdGpoLink>();

        public bool UserOff => (Flags & 1) != 0;
        public bool ComputerOff => (Flags & 2) != 0;
        public string StateText => UserOff && ComputerOff ? "Désactivée" : UserOff ? "Ordinateur seul" : ComputerOff ? "Utilisateur seul" : "Active";
        public string LinksText => Links.Count == 0 ? "Non liée" : Links.Count + " lien(s)";
        public string ChangedText => Changed.HasValue ? AdText.Date(Changed.Value, "d MMM yyyy HH:mm") : "";
    }

    public sealed class AdGpoLink
    {
        public string Target { get; set; }
        public string TargetDn { get; set; }
        public bool Disabled { get; set; }
        public bool Enforced { get; set; }
    }

    /// <summary>Un réglage lu dans SYSVOL, déjà mis en mots.</summary>
    public sealed class GpoSetting
    {
        public string Scope { get; set; }
        public string Area { get; set; }
        public string Name { get; set; }
        public string Value { get; set; }
    }

    /// <summary>Textes affichés : niveaux fonctionnels, types de groupes, approbations.</summary>
    internal static class AdText
    {
        // Vigie parle français : les dates aussi, quelle que soit la langue de Windows (un serveur est souvent installé en anglais).
        private static readonly System.Globalization.CultureInfo French = new System.Globalization.CultureInfo("fr-FR");

        public static string Date(DateTime d, string format) => d.ToString(format, French);

        public static string Level(int v)
        {
            switch (v)
            {
                case 0: return "Windows 2000";
                case 1: return "Windows Server 2003 intermédiaire";
                case 2: return "Windows Server 2003";
                case 3: return "Windows Server 2008";
                case 4: return "Windows Server 2008 R2";
                case 5: return "Windows Server 2012";
                case 6: return "Windows Server 2012 R2";
                case 7: return "Windows Server 2016";
                case 10: return "Windows Server 2025";
                default: return v < 0 ? "inconnu" : "niveau " + v;
            }
        }

        public static string Kind(AdKind k, int groupType)
        {
            switch (k)
            {
                case AdKind.User: return "Utilisateur";
                case AdKind.Computer: return "Ordinateur";
                case AdKind.Unit: return "Unité d'organisation";
                case AdKind.Container: return "Conteneur";
                case AdKind.Contact: return "Contact";
                case AdKind.Group:
                    var scope = (groupType & 0x4) != 0 ? "local" : (groupType & 0x8) != 0 ? "universel" : "global";
                    return ((groupType & unchecked((int)0x80000000)) != 0 ? "Groupe de sécurité " : "Liste de distribution ") + scope;
                default: return "Objet";
            }
        }

        public static string TrustDirection(int v) => v == 1 ? "Entrante" : v == 2 ? "Sortante" : v == 3 ? "Bidirectionnelle" : "Désactivée";

        public static string TrustType(int type, int attributes)
        {
            if ((attributes & 0x8) != 0)
            {
                return "Forêt";
            }
            if ((attributes & 0x20) != 0)
            {
                return "Intra-forêt";
            }
            return type == 3 ? "Kerberos (MIT)" : type == 2 ? "Domaine Active Directory" : "Domaine NT";
        }
    }

    /// <summary>
    /// Noms distinctifs, filtres LDAP et noms saisis. Tout ce qui entre dans une requête ou une création passe par ici :
    /// une valeur non échappée changerait le sens d'un filtre (injection LDAP) ou l'emplacement d'un objet.
    /// </summary>
    internal static class AdNames
    {
        private static readonly Regex Guid = new Regex(@"\A\{[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}\}\z");
        private static readonly Regex Dns = new Regex(@"\A(?=.{1,253}\z)([A-Za-z0-9]([A-Za-z0-9\-]{0,61}[A-Za-z0-9])?)(\.[A-Za-z0-9]([A-Za-z0-9\-]{0,61}[A-Za-z0-9])?)*\z");
        // sAMAccountName : 20 caractères, sans les caractères que Windows refuse.
        private static readonly Regex Sam = new Regex(@"\A[^""/\\\[\]:;|=,+*?<>@\s][^""/\\\[\]:;|=,+*?<>@]{0,19}\z");

        public static bool IsGpoGuid(string s) => s != null && Guid.IsMatch(s);
        public static bool IsDnsName(string s) => s != null && Dns.IsMatch(s);
        public static bool IsSam(string s) => s != null && Sam.IsMatch(s) && !s.EndsWith(".", StringComparison.Ordinal);

        /// <summary>Nom d'objet saisi (CN ou OU) : imprimable, 64 caractères au plus, ni espace en tête ni en fin.</summary>
        public static bool IsObjectName(string s)
        {
            if (string.IsNullOrEmpty(s) || s.Length > 64 || s.Trim() != s)
            {
                return false;
            }
            foreach (var c in s)
            {
                if (char.IsControl(c))
                {
                    return false;
                }
            }
            return true;
        }

        /// <summary>RFC 4515 : une valeur dans un filtre ne peut plus en ouvrir ou fermer un autre.</summary>
        public static string Filter(string value)
        {
            var sb = new StringBuilder(value.Length + 8);
            foreach (var c in value)
            {
                if (c == '\\' || c == '*' || c == '(' || c == ')' || c == '\0')
                {
                    sb.Append('\\').Append(((int)c).ToString("x2"));
                }
                else
                {
                    sb.Append(c);
                }
            }
            return sb.ToString();
        }

        /// <summary>RFC 4514 : valeur d'un RDN. Une virgule saisie ne crée pas un niveau de plus.</summary>
        public static string Rdn(string value)
        {
            var sb = new StringBuilder(value.Length + 8);
            for (var i = 0; i < value.Length; i++)
            {
                var c = value[i];
                if (c == ',' || c == '+' || c == '"' || c == '\\' || c == '<' || c == '>' || c == ';' || c == '='
                    || (i == 0 && (c == ' ' || c == '#')) || (i == value.Length - 1 && c == ' '))
                {
                    sb.Append('\\');
                }
                sb.Append(c);
            }
            return sb.ToString();
        }

        /// <summary>Découpe un DN en RDN en respectant les virgules échappées.</summary>
        public static List<string> Split(string dn)
        {
            var parts = new List<string>();
            if (string.IsNullOrEmpty(dn))
            {
                return parts;
            }
            var start = 0;
            for (var i = 0; i < dn.Length; i++)
            {
                if (dn[i] == '\\')
                {
                    i++;
                    continue;
                }
                if (dn[i] == ',')
                {
                    parts.Add(dn.Substring(start, i - start));
                    start = i + 1;
                }
            }
            parts.Add(dn.Substring(start));
            return parts;
        }

        public static string Parent(string dn)
        {
            var parts = Split(dn);
            return parts.Count < 2 ? "" : string.Join(",", parts.GetRange(1, parts.Count - 1));
        }

        /// <summary>Valeur du premier RDN, sans échappements : « CN=Dupont\, Jean,OU=… » donne « Dupont, Jean ».</summary>
        public static string Leaf(string dn)
        {
            var parts = Split(dn);
            if (parts.Count == 0)
            {
                return "";
            }
            var eq = parts[0].IndexOf('=');
            var v = eq < 0 ? parts[0] : parts[0].Substring(eq + 1);
            var sb = new StringBuilder(v.Length);
            for (var i = 0; i < v.Length; i++)
            {
                if (v[i] == '\\' && i + 1 < v.Length)
                {
                    i++;
                }
                sb.Append(v[i]);
            }
            return sb.ToString();
        }

        /// <summary>« OU=Paris,OU=Sites,DC=corp,DC=local » devient « corp.local › Sites › Paris ».</summary>
        public static string Readable(string dn)
        {
            var parts = Split(dn);
            var dc = new List<string>();
            var path = new List<string>();
            foreach (var p in parts)
            {
                if (p.StartsWith("DC=", StringComparison.OrdinalIgnoreCase))
                {
                    dc.Add(p.Substring(3));
                }
                else
                {
                    path.Insert(0, Leaf(p));
                }
            }
            path.Insert(0, string.Join(".", dc));
            return string.Join(" › ", path);
        }

        /// <summary>DNS d'un domaine depuis son DN : « DC=corp,DC=local » donne « corp.local ».</summary>
        public static string DnsOf(string dn)
        {
            var dc = new List<string>();
            foreach (var p in Split(dn))
            {
                if (p.StartsWith("DC=", StringComparison.OrdinalIgnoreCase))
                {
                    dc.Add(p.Substring(3));
                }
            }
            return string.Join(".", dc);
        }

        public static bool IsUnder(string dn, string container) =>
            dn.Length > container.Length && dn.EndsWith("," + container, StringComparison.OrdinalIgnoreCase);
    }
}
