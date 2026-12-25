using System;
using System.Collections.Generic;
using System.DirectoryServices;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Vigie.Core.Ad
{
    /// <summary>
    /// Une connexion à un domaine Active Directory, par LDAP signé et chiffré (Kerberos ou NTLM négocié, jamais de liaison simple
    /// en clair). Sans serveur ni compte, Vigie parle au domaine du poste avec la session Windows en cours.
    /// L'instance appartient à la page Domaine : le mot de passe ne vit qu'en mémoire, le temps de la connexion.
    /// Les appels ADSI sont bloquants : chaque méthode publique part sur un fil de travail.
    /// </summary>
    public sealed partial class AdSession : IDisposable
    {
        // Signature et chiffrement de chaque échange : un mot de passe réinitialisé ne traverse jamais le réseau en clair.
        private const AuthenticationTypes Auth = AuthenticationTypes.Secure | AuthenticationTypes.Signing | AuthenticationTypes.Sealing;
        // Un domaine plus grand se lit par recherche, pas en mémoire.
        private const int MaxObjects = 50000;
        private static readonly Regex GpLinkItem = new Regex(@"\[LDAP://cn=(\{[0-9a-f\-]{36}\}),cn=policies,cn=system,[^;\]]+;(\d+)\]", RegexOptions.IgnoreCase);

        private readonly string _server;
        private string _user, _password;

        public AdDomain Domain { get; private set; }
        public string Account => string.IsNullOrEmpty(_user) ? Environment.UserDomainName + "\\" + Environment.UserName : _user;
        public bool Explicit => !string.IsNullOrEmpty(_user);
        public bool Truncated { get; private set; }

        // Le serveur saisi reste celui de toutes les liaisons : un poste hors domaine ne résout pas forcément le nom DNS du contrôleur.
        // Sans saisie, le contrôleur qui a répondu en premier, pour que lectures et écritures voient le même état.
        private string Host => _server ?? Domain?.Server;

        private AdSession(string server, string user, string password)
        {
            _server = server;
            _user = user;
            _password = password;
        }

        /// <summary>Null et vide : le domaine du poste avec le compte en cours. Le serveur est un nom DNS ou une IPv4, rien d'autre.</summary>
        public static async Task<AdSession> Open(string server, string user, string password)
        {
            server = string.IsNullOrWhiteSpace(server) ? null : server.Trim();
            if (server != null && !AdNames.IsDnsName(server) && !IsIPv4(server))
            {
                throw new ArgumentException("Nom de serveur invalide : un nom DNS ou une adresse IP est attendu.");
            }
            if (!string.IsNullOrEmpty(user) && (user.Length > 256 || user.Any(char.IsControl)))
            {
                throw new ArgumentException("Nom de compte invalide.");
            }

            var s = new AdSession(server, string.IsNullOrEmpty(user) ? null : user, string.IsNullOrEmpty(user) ? null : password);
            try
            {
                await Task.Run(s.ReadDomain).ConfigureAwait(false);
                return s;
            }
            catch
            {
                s.Dispose();
                throw;
            }
        }

        /// <summary>IPv4 écrite en entier (quatre nombres) : IPAddress lit aussi « 10.1 » ou de l'IPv6, qui ne passent pas dans un chemin UNC.</summary>
        private static bool IsIPv4(string s) =>
            s != null && s.Count(c => c == '.') == 3 && IPAddress.TryParse(s, out var ip) && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork;

        public void Dispose()
        {
            // Une chaîne .NET ne s'efface pas : on lâche au moins la référence au plus tôt.
            _password = null;
            _user = null;
        }

        // ---------- Accès bas niveau ----------

        /// <summary>Chemin ADsPath : « / » est le séparateur d'ADSI, il s'échappe dans un DN.</summary>
        private string PathOf(string dn) => "LDAP://" + (Host != null ? Host + "/" : "") + (dn ?? "").Replace("/", "\\/");

        private DirectoryEntry Entry(string dn) => new DirectoryEntry(PathOf(dn), _user, _password, Auth);

        private List<ResultPropertyCollection> Search(string baseDn, string filter, SearchScope scope, params string[] props)
        {
            var list = new List<ResultPropertyCollection>();
            using (var root = Entry(baseDn))
            using (var s = new DirectorySearcher(root, filter, props, scope) { PageSize = 500, ServerTimeLimit = TimeSpan.FromSeconds(90), ClientTimeout = TimeSpan.FromSeconds(120) })
            using (var results = s.FindAll())
            {
                foreach (SearchResult r in results)
                {
                    if (list.Count >= MaxObjects)
                    {
                        Truncated = true;
                        break;
                    }
                    list.Add(r.Properties);
                }
            }
            return list;
        }

        private static string S(ResultPropertyCollection p, string name) => p != null && p.Contains(name) && p[name].Count > 0 ? Convert.ToString(p[name][0]) : null;

        private static int I(ResultPropertyCollection p, string name)
        {
            if (!p.Contains(name) || p[name].Count == 0)
            {
                return 0;
            }
            try
            {
                return Convert.ToInt32(p[name][0]);
            }
            catch (Exception ex) when (ex is FormatException || ex is OverflowException || ex is InvalidCastException)
            {
                return 0;
            }
        }

        private static long L(ResultPropertyCollection p, string name)
        {
            if (!p.Contains(name) || p[name].Count == 0)
            {
                return 0;
            }
            try
            {
                return Convert.ToInt64(p[name][0]);
            }
            catch (Exception ex) when (ex is FormatException || ex is OverflowException || ex is InvalidCastException)
            {
                return 0;
            }
        }

        private static DateTime? FileTime(long v) => v <= 0 || v == long.MaxValue ? (DateTime?)null : DateTime.FromFileTimeUtc(v).ToLocalTime();

        private static DateTime? Date(ResultPropertyCollection p, string name) => p.Contains(name) && p[name].Count > 0 && p[name][0] is DateTime d ? d.ToLocalTime() : (DateTime?)null;

        private static List<string> All(ResultPropertyCollection p, string name)
        {
            var list = new List<string>();
            if (p.Contains(name))
            {
                foreach (var v in p[name])
                {
                    list.Add(Convert.ToString(v));
                }
            }
            return list;
        }

        // ---------- Domaine, contrôleurs, sites ----------

        private void ReadDomain()
        {
            var d = new AdDomain();
            using (var root = new DirectoryEntry(PathOf("RootDSE"), _user, _password, Auth))
            {
                d.Dn = (string)root.Properties["defaultNamingContext"].Value;
                d.ConfigDn = (string)root.Properties["configurationNamingContext"].Value;
                d.SchemaDn = (string)root.Properties["schemaNamingContext"].Value;
                d.Forest = AdNames.DnsOf((string)root.Properties["rootDomainNamingContext"].Value);
                d.DomainLevel = int.TryParse(Convert.ToString(root.Properties["domainFunctionality"].Value), out var dl) ? dl : -1;
                d.ForestLevel = int.TryParse(Convert.ToString(root.Properties["forestFunctionality"].Value), out var fl) ? fl : -1;
                var host = Convert.ToString(root.Properties["dnsHostName"].Value);
                // Le contrôleur qui a répondu sert ensuite pour tout : lectures et écritures voient le même état.
                d.Server = AdNames.IsDnsName(host) ? host : _server;
            }
            if (string.IsNullOrEmpty(d.Dn))
            {
                throw new InvalidOperationException("Le serveur n'a pas annoncé de domaine.");
            }
            d.DnsName = AdNames.DnsOf(d.Dn);
            Domain = d;

            var dom = Search(d.Dn, "(objectClass=domainDNS)", SearchScope.Base, "maxPwdAge", "minPwdLength", "pwdHistoryLength", "pwdProperties",
                "lockoutThreshold", "lockoutDuration", "ms-DS-MachineAccountQuota", "whenCreated", "fSMORoleOwner").FirstOrDefault();
            if (dom != null)
            {
                d.MaxPasswordAge = TimeSpan.FromTicks(Math.Abs(L(dom, "maxpwdage")));
                d.LockoutDuration = TimeSpan.FromTicks(Math.Abs(L(dom, "lockoutduration")));
                d.MinPasswordLength = I(dom, "minpwdlength");
                d.PasswordHistory = I(dom, "pwdhistorylength");
                d.Complexity = (I(dom, "pwdproperties") & 1) != 0;
                d.LockoutThreshold = I(dom, "lockoutthreshold");
                d.MachineQuota = I(dom, "ms-ds-machineaccountquota");
                d.Created = Date(dom, "whencreated");
                d.PdcOwner = Owner(S(dom, "fsmoroleowner"));
            }

            d.RidOwner = OwnerOf("CN=RID Manager$,CN=System," + d.Dn);
            d.InfraOwner = OwnerOf("CN=Infrastructure," + d.Dn);
            d.SchemaOwner = OwnerOf(d.SchemaDn);
            d.NamingOwner = OwnerOf("CN=Partitions," + d.ConfigDn);

            var part = Search("CN=Partitions," + d.ConfigDn, "(&(objectClass=crossRef)(nCName=" + AdNames.Filter(d.Dn) + "))", SearchScope.OneLevel, "nETBIOSName").FirstOrDefault();
            d.NetBios = part != null ? S(part, "netbiosname") : null;

            ReadSites(d);
            ReadControllers(d);
            foreach (var t in Search("CN=System," + d.Dn, "(objectClass=trustedDomain)", SearchScope.OneLevel, "trustPartner", "trustDirection", "trustType", "trustAttributes"))
            {
                d.Trusts.Add(new AdTrust { Partner = S(t, "trustpartner"), Direction = AdText.TrustDirection(I(t, "trustdirection")), Type = AdText.TrustType(I(t, "trusttype"), I(t, "trustattributes")) });
            }
        }

        private string OwnerOf(string dn)
        {
            try
            {
                return Owner(S(Search(dn, "(objectClass=*)", SearchScope.Base, "fSMORoleOwner").FirstOrDefault(), "fsmoroleowner"));
            }
            catch (DirectoryServicesCOMException)
            {
                return null;
            }
        }

        /// <summary>Le propriétaire d'un rôle est l'objet « NTDS Settings » d'un serveur : son parent porte le nom du contrôleur.</summary>
        private static string Owner(string ntdsDn) => string.IsNullOrEmpty(ntdsDn) ? null : AdNames.Leaf(AdNames.Parent(ntdsDn));

        private void ReadSites(AdDomain d)
        {
            var sitesDn = "CN=Sites," + d.ConfigDn;
            foreach (var p in Search(sitesDn, "(objectClass=site)", SearchScope.OneLevel, "name", "distinguishedName"))
            {
                d.Sites.Add(new AdSite { Name = S(p, "name"), Dn = S(p, "distinguishedname") });
            }
            foreach (var p in Search("CN=Subnets," + sitesDn, "(objectClass=subnet)", SearchScope.OneLevel, "name", "siteObject"))
            {
                d.Sites.FirstOrDefault(s => string.Equals(s.Dn, S(p, "siteobject"), StringComparison.OrdinalIgnoreCase))?.Subnets.Add(S(p, "name"));
            }
            foreach (var p in Search("CN=Inter-Site Transports," + sitesDn, "(objectClass=siteLink)", SearchScope.Subtree, "name", "cost", "replInterval", "siteList"))
            {
                var text = S(p, "name") + " (coût " + I(p, "cost") + ", toutes les " + I(p, "replinterval") + " min)";
                foreach (var site in All(p, "sitelist"))
                {
                    d.Sites.FirstOrDefault(s => string.Equals(s.Dn, site, StringComparison.OrdinalIgnoreCase))?.Links.Add(text);
                }
            }
        }

        private void ReadControllers(AdDomain d)
        {
            // Les serveurs de la configuration portent le site et le catalogue global ; les comptes d'ordinateur, l'OS et le RODC.
            var gc = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in Search("CN=Sites," + d.ConfigDn, "(&(objectClass=nTDSDSA)(options:1.2.840.113556.1.4.803:=1))", SearchScope.Subtree, "distinguishedName"))
            {
                gc.Add(AdNames.Leaf(AdNames.Parent(S(p, "distinguishedname"))));
            }
            var siteOf = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in Search("CN=Sites," + d.ConfigDn, "(objectClass=server)", SearchScope.Subtree, "name", "distinguishedName"))
            {
                siteOf[S(p, "name") ?? ""] = AdNames.Leaf(AdNames.Parent(AdNames.Parent(S(p, "distinguishedname"))));
            }

            foreach (var p in Search(d.Dn, "(&(objectCategory=computer)(userAccountControl:1.2.840.113556.1.4.803:=8192))", SearchScope.Subtree,
                "name", "dNSHostName", "operatingSystem", "operatingSystemVersion", "userAccountControl"))
            {
                d.Controllers.Add(Controller(p, gc, siteOf, false));
            }
            foreach (var p in Search(d.Dn, "(&(objectCategory=computer)(userAccountControl:1.2.840.113556.1.4.803:=67108864))", SearchScope.Subtree,
                "name", "dNSHostName", "operatingSystem", "operatingSystemVersion", "userAccountControl"))
            {
                d.Controllers.Add(Controller(p, gc, siteOf, true));
            }

            foreach (var c in d.Controllers)
            {
                try
                {
                    if (AdNames.IsDnsName(c.DnsName))
                    {
                        c.Addresses = string.Join(", ", Dns.GetHostAddresses(c.DnsName).Select(a => a.ToString()));
                    }
                }
                catch (System.Net.Sockets.SocketException)
                {
                    // Poste hors du DNS du domaine : le contrôleur joint par son adresse IP garde au moins celle-ci.
                    c.Addresses = IsIPv4(_server) && string.Equals(c.DnsName, d.Server, StringComparison.OrdinalIgnoreCase) ? _server : "non résolu";
                }
            }
        }

        private static AdController Controller(ResultPropertyCollection p, HashSet<string> gc, Dictionary<string, string> siteOf, bool rodc)
        {
            var name = S(p, "name") ?? "";
            return new AdController
            {
                Name = name,
                DnsName = S(p, "dnshostname"),
                Os = (S(p, "operatingsystem") + " " + S(p, "operatingsystemversion")).Trim(),
                GlobalCatalog = gc.Contains(name),
                ReadOnly = rodc,
                Site = siteOf.TryGetValue(name, out var site) ? site : ""
            };
        }

        // ---------- Annuaire ----------

        /// <summary>Utilisateurs, groupes, ordinateurs, contacts, UO et conteneurs, comme les montre la console : sans les objets réservés aux experts.</summary>
        public Task<List<AdObject>> Objects() => Task.Run(() =>
        {
            Truncated = false;
            var lockout = Domain.LockoutDuration;
            var list = new List<AdObject>();
            foreach (var p in Search(Domain.Dn,
                "(&(!(showInAdvancedViewOnly=TRUE))(|(objectCategory=person)(objectCategory=group)(objectCategory=computer)(objectCategory=organizationalUnit)(objectClass=container)(objectClass=builtinDomain)))",
                SearchScope.Subtree, "objectClass", "distinguishedName", "name", "sAMAccountName", "userPrincipalName", "displayName", "description", "mail",
                "userAccountControl", "lockoutTime", "lastLogonTimestamp", "pwdLastSet", "whenCreated", "memberOf", "groupType", "member",
                "operatingSystem", "dNSHostName", "managedBy", "gPLink", "gPOptions"))
            {
                var dn = S(p, "distinguishedname");
                if (dn == null)
                {
                    continue;
                }
                var o = new AdObject
                {
                    Kind = KindOf(All(p, "objectclass")),
                    Dn = dn,
                    Parent = AdNames.Parent(dn),
                    Name = S(p, "name") ?? AdNames.Leaf(dn),
                    Sam = S(p, "samaccountname"),
                    Upn = S(p, "userprincipalname"),
                    DisplayName = S(p, "displayname"),
                    Description = S(p, "description"),
                    Mail = S(p, "mail"),
                    Uac = I(p, "useraccountcontrol"),
                    GroupType = I(p, "grouptype"),
                    Members = p.Contains("member") ? p["member"].Count : 0,
                    Os = S(p, "operatingsystem"),
                    DnsHost = S(p, "dnshostname"),
                    ManagedBy = S(p, "managedby"),
                    LastLogon = FileTime(L(p, "lastlogontimestamp")),
                    PasswordSet = FileTime(L(p, "pwdlastset")),
                    Created = Date(p, "whencreated"),
                    MemberOf = All(p, "memberof"),
                    GpLink = S(p, "gplink"),
                    BlockInheritance = (I(p, "gpoptions") & 1) != 0
                };
                // Un verrouillage expire seul après sa durée : au-delà, l'horodatage reste mais le compte est libre.
                var locked = FileTime(L(p, "lockouttime"));
                if (locked.HasValue && (lockout == TimeSpan.Zero || locked.Value + lockout > DateTime.Now))
                {
                    o.LockedSince = locked;
                }
                list.Add(o);
            }
            return list;
        });

        private static AdKind KindOf(List<string> classes)
        {
            if (classes.Contains("computer"))
            {
                return AdKind.Computer;
            }
            if (classes.Contains("group"))
            {
                return AdKind.Group;
            }
            if (classes.Contains("contact"))
            {
                return AdKind.Contact;
            }
            if (classes.Contains("user"))
            {
                return AdKind.User;
            }
            if (classes.Contains("organizationalUnit"))
            {
                return AdKind.Unit;
            }
            if (classes.Contains("container") || classes.Contains("builtinDomain"))
            {
                return AdKind.Container;
            }
            return AdKind.Other;
        }

        /// <summary>Membres directs d'un groupe. Le DN est échappé : il ne peut pas élargir le filtre.</summary>
        public Task<List<string>> MembersOf(string groupDn) => Task.Run(() =>
            Search(Domain.Dn, "(memberOf=" + AdNames.Filter(groupDn) + ")", SearchScope.Subtree, "distinguishedName")
                .Select(p => S(p, "distinguishedname")).Where(x => x != null).ToList());

        // ---------- Stratégies de groupe ----------

        public Task<List<AdGpo>> Policies(IEnumerable<AdObject> containers) => Task.Run(() =>
        {
            var gpos = new Dictionary<string, AdGpo>(StringComparer.OrdinalIgnoreCase);
            var filters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (var p in Search("CN=SOM,CN=WMIPolicy,CN=System," + Domain.Dn, "(objectClass=msWMI-Som)", SearchScope.OneLevel, "msWMI-ID", "msWMI-Name"))
                {
                    if (S(p, "mswmi-id") is string id)
                    {
                        filters[id] = S(p, "mswmi-name");
                    }
                }
            }
            catch (DirectoryServicesCOMException) { }

            foreach (var p in Search("CN=Policies,CN=System," + Domain.Dn, "(objectClass=groupPolicyContainer)", SearchScope.OneLevel,
                "name", "displayName", "distinguishedName", "versionNumber", "flags", "whenChanged", "gPCWQLFilter"))
            {
                var guid = S(p, "name");
                if (!AdNames.IsGpoGuid(guid))
                {
                    continue;
                }
                var wql = S(p, "gpcwqlfilter");
                var m = wql == null ? null : Regex.Match(wql, @"\{[0-9A-Fa-f\-]{36}\}");
                gpos[guid] = new AdGpo
                {
                    Guid = guid,
                    Name = S(p, "displayname") ?? guid,
                    Dn = S(p, "distinguishedname"),
                    Version = I(p, "versionnumber"),
                    Flags = I(p, "flags"),
                    Changed = Date(p, "whenchanged"),
                    WmiFilter = m != null && m.Success && filters.TryGetValue(m.Value, out var f) ? f : null
                };
            }

            // Liens : domaine et UO déjà lus, puis sites dans la configuration.
            var holders = containers.Where(c => !string.IsNullOrEmpty(c.GpLink)).Select(c => (c.Dn, c.GpLink)).ToList();
            var dom = Search(Domain.Dn, "(objectClass=*)", SearchScope.Base, "gPLink").FirstOrDefault();
            if (dom != null && S(dom, "gplink") is string dl)
            {
                holders.Add((Domain.Dn, dl));
            }
            foreach (var p in Search("CN=Sites," + Domain.ConfigDn, "(&(objectClass=site)(gPLink=*))", SearchScope.OneLevel, "distinguishedName", "gPLink"))
            {
                holders.Add((S(p, "distinguishedname"), S(p, "gplink")));
            }

            foreach (var (dn, link) in holders)
            {
                foreach (Match m in GpLinkItem.Matches(link))
                {
                    if (gpos.TryGetValue(m.Groups[1].Value, out var g))
                    {
                        var opt = int.Parse(m.Groups[2].Value);
                        g.Links.Add(new AdGpoLink { TargetDn = dn, Target = AdNames.Readable(dn), Disabled = (opt & 1) != 0, Enforced = (opt & 2) != 0 });
                    }
                }
            }
            return gpos.Values.OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        });

        /// <summary>Réglages d'une stratégie lus dans SYSVOL, sur le contrôleur connecté. Le chemin est construit, jamais repris de l'annuaire.</summary>
        public Task<List<GpoSetting>> PolicySettings(string guid) => Task.Run(() =>
        {
            // Host est un nom DNS ou une IPv4 contrôlés à l'ouverture, ou le nom annoncé par le contrôleur, revérifié ici.
            var host = Host;
            if (!AdNames.IsGpoGuid(guid) || !(AdNames.IsDnsName(host) || IsIPv4(host)) || !AdNames.IsDnsName(Domain.DnsName))
            {
                throw new ArgumentException("Stratégie ou domaine invalide.");
            }
            using (SmbShare.Open(@"\\" + host + @"\SYSVOL", _user, _password))
            {
                return GpoFiles.Read(@"\\" + host + @"\SYSVOL\" + Domain.DnsName + @"\Policies\" + guid);
            }
        });
    }
}
