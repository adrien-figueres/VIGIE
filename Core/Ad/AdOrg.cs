using System;
using System.Collections.Generic;
using System.Linq;

namespace Vigie.Core.Ad
{
    /// <summary>Pourquoi un poste est rangé sous un utilisateur.</summary>
    public enum PcLink { Owner, Session, Name }

    public sealed class OrgPc
    {
        public AdObject Pc;
        public PcLink Link;
        public string Host => string.IsNullOrEmpty(Pc.DnsHost) ? Pc.Name : Pc.DnsHost;
        public string LinkText => Link == PcLink.Owner ? "attribué (géré par)" : Link == PcLink.Session ? "session ouverte en ce moment" : "déduit du nom du poste";
    }

    public sealed class OrgGroup
    {
        /// <summary>Null pour le regroupement « Utilisateurs du domaine » (aucun groupe en dehors du groupe principal).</summary>
        public AdObject Group;
        public string Title;
        public bool BuiltIn;
        public List<AdObject> Users = new List<AdObject>();
    }

    /// <summary>
    /// L'organisation du domaine telle que la montre l'accueil : contrôleurs, puis groupes, leurs utilisateurs et les postes de chacun.
    /// L'annuaire ne relie pas un poste à une personne : on prend l'attribut « géré par » du poste, sinon la session ouverte
    /// dessus, sinon un nom de poste qui contient l'identifiant (PC-JDUPONT). Ce qui reste est montré à part, sans propriétaire.
    /// </summary>
    public sealed class AdOrg
    {
        private const int ServerTrust = 0x2000;

        public List<AdObject> Controllers = new List<AdObject>();
        public List<OrgGroup> Groups = new List<OrgGroup>();
        public List<AdObject> Users = new List<AdObject>();
        public List<AdObject> Computers = new List<AdObject>();
        public List<OrgPc> Orphans = new List<OrgPc>();
        public Dictionary<string, List<OrgPc>> PcsOf = new Dictionary<string, List<OrgPc>>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, AdObject> OwnerOf = new Dictionary<string, AdObject>(StringComparer.OrdinalIgnoreCase);

        public IReadOnlyList<OrgPc> Pcs(AdObject user) => user != null && PcsOf.TryGetValue(user.Dn, out var l) ? l : (IReadOnlyList<OrgPc>)new OrgPc[0];

        public static string HostOf(AdObject pc) => string.IsNullOrEmpty(pc.DnsHost) ? pc.Name : pc.DnsHost;

        /// <param name="sessionOf">Compte ouvert sur un poste, ou null : vient de <see cref="AdPresence"/>.</param>
        public static AdOrg Build(AdDomain domain, IReadOnlyList<AdObject> objects, bool withDisabled, Func<AdObject, string> sessionOf)
        {
            var org = new AdOrg();
            var builtin = "CN=Builtin," + domain.Dn;
            var defaultUsers = "CN=Users," + domain.Dn;

            org.Users = objects.Where(o => o.Kind == AdKind.User && (withDisabled || !o.Disabled))
                .OrderBy(o => o.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
            var computers = objects.Where(o => o.Kind == AdKind.Computer).ToList();
            org.Controllers = computers.Where(c => (c.Uac & ServerTrust) != 0).ToList();
            org.Computers = computers.Where(c => (c.Uac & ServerTrust) == 0 && (withDisabled || !c.Disabled))
                .OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase).ToList();

            // Les postes : géré par, puis session ouverte, puis nom.
            var byDn = org.Users.ToDictionary(u => u.Dn, StringComparer.OrdinalIgnoreCase);
            var bySam = new Dictionary<string, AdObject>(StringComparer.OrdinalIgnoreCase);
            foreach (var u in org.Users)
            {
                if (!string.IsNullOrEmpty(u.Sam) && !bySam.ContainsKey(u.Sam))
                {
                    bySam[u.Sam] = u;
                }
            }
            var named = org.Users.Where(u => u.Sam != null && u.Sam.Length >= 4).OrderByDescending(u => u.Sam.Length).ToList();

            foreach (var pc in org.Computers)
            {
                AdObject owner = null;
                var link = PcLink.Owner;
                if (pc.ManagedBy != null)
                {
                    byDn.TryGetValue(pc.ManagedBy, out owner);
                }
                if (owner == null)
                {
                    var sam = AdPresence.SessionSam(sessionOf?.Invoke(pc));
                    if (sam != null && bySam.TryGetValue(sam, out owner))
                    {
                        link = PcLink.Session;
                    }
                }
                if (owner == null)
                {
                    owner = named.FirstOrDefault(u => pc.Name.IndexOf(u.Sam, StringComparison.OrdinalIgnoreCase) >= 0);
                    link = PcLink.Name;
                }

                var entry = new OrgPc { Pc = pc, Link = link };
                if (owner == null)
                {
                    org.Orphans.Add(entry);
                    continue;
                }
                org.OwnerOf[pc.Dn] = owner;
                if (!org.PcsOf.TryGetValue(owner.Dn, out var list))
                {
                    org.PcsOf[owner.Dn] = list = new List<OrgPc>();
                }
                list.Add(entry);
            }

            // Les groupes qui contiennent au moins un des utilisateurs montrés, hors groupes locaux intégrés (Builtin).
            var groups = objects.Where(o => o.Kind == AdKind.Group && !AdNames.IsUnder(o.Dn, builtin))
                .ToDictionary(g => g.Dn, StringComparer.OrdinalIgnoreCase);
            var members = new Dictionary<string, OrgGroup>(StringComparer.OrdinalIgnoreCase);
            var loose = new OrgGroup { Title = "Utilisateurs du domaine" };
            foreach (var u in org.Users)
            {
                var any = false;
                foreach (var g in u.MemberOf)
                {
                    if (!groups.TryGetValue(g, out var group))
                    {
                        continue;
                    }
                    any = true;
                    if (!members.TryGetValue(g, out var og))
                    {
                        members[g] = og = new OrgGroup { Group = group, Title = group.Name, BuiltIn = AdNames.IsUnder(group.Dn, defaultUsers) };
                    }
                    og.Users.Add(u);
                }
                if (!any)
                {
                    loose.Users.Add(u);
                }
            }

            // Les groupes créés par l'administrateur d'abord, les groupes par défaut du conteneur Users ensuite.
            org.Groups = members.Values
                .OrderBy(g => g.BuiltIn)
                .ThenBy(g => g.Title, StringComparer.CurrentCultureIgnoreCase).ToList();
            if (loose.Users.Count > 0)
            {
                org.Groups.Add(loose);
            }
            return org;
        }
    }
}
