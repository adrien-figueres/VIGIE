using System;
using System.DirectoryServices;
using System.Reflection;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading.Tasks;

namespace Vigie.Core.Ad
{
    public enum GroupScope { Global, DomainLocal, Universal }

    /// <summary>
    /// Écritures dans l'annuaire. Chaque DN vient d'une lecture de l'annuaire, chaque nom saisi est contrôlé puis échappé,
    /// et chaque modification est tracée dans la Boîte noire. La confirmation reste à l'interface.
    /// </summary>
    public sealed partial class AdSession
    {
        private const int UacDisabled = 0x2, UacNormal = 0x200;

        // Attributs qu'on peut éditer à la main : texte libre, sans effet sur la sécurité du compte.
        private static readonly string[] Editable = { "description", "displayName", "mail", "telephoneNumber", "title", "department", "company", "physicalDeliveryOfficeName" };

        public static bool IsEditable(string attribute) => Array.IndexOf(Editable, attribute) >= 0;

        public Task CreateUser(string parentDn, string name, string sam, string given, string surname, string password, bool mustChange) => Write("Compte " + sam + " créé", () =>
        {
            if (!AdNames.IsObjectName(name))
            {
                throw new ArgumentException("Nom complet invalide (64 caractères au plus, sans caractère de contrôle).");
            }
            if (!AdNames.IsSam(sam))
            {
                throw new ArgumentException("Identifiant invalide : 20 caractères au plus, sans espace ni \" / \\ [ ] : ; | = , + * ? < > @.");
            }
            if (string.IsNullOrEmpty(password))
            {
                throw new ArgumentException("Un mot de passe initial est nécessaire.");
            }

            using (var parent = Entry(parentDn))
            using (var u = parent.Children.Add("CN=" + AdNames.Rdn(name), "user"))
            {
                u.Properties["sAMAccountName"].Value = sam;
                u.Properties["userPrincipalName"].Value = sam + "@" + Domain.DnsName;
                u.Properties["displayName"].Value = name;
                if (!string.IsNullOrWhiteSpace(given))
                {
                    u.Properties["givenName"].Value = given.Trim();
                }
                if (!string.IsNullOrWhiteSpace(surname))
                {
                    u.Properties["sn"].Value = surname.Trim();
                }
                u.CommitChanges();
                // Créé désactivé par l'annuaire : il ne s'active qu'avec son mot de passe. Si la stratégie le refuse, le compte est retiré.
                try
                {
                    u.Invoke("SetPassword", password);
                    u.Properties["userAccountControl"].Value = UacNormal;
                    if (mustChange)
                    {
                        u.Properties["pwdLastSet"].Value = 0;
                    }
                    u.CommitChanges();
                }
                catch
                {
                    parent.Children.Remove(u);
                    throw;
                }
            }
        });

        public Task ResetPassword(AdObject user, string password, bool mustChange) => Write("Mot de passe de " + user.Sam + " réinitialisé", () =>
        {
            if (string.IsNullOrEmpty(password))
            {
                throw new ArgumentException("Mot de passe vide.");
            }
            using (var u = Entry(user.Dn))
            {
                u.Invoke("SetPassword", password);
                u.Properties["pwdLastSet"].Value = mustChange ? 0 : -1;
                u.CommitChanges();
            }
        });

        public Task SetEnabled(AdObject account, bool enabled) => Write((enabled ? "Compte activé : " : "Compte désactivé : ") + account.Name, () =>
        {
            using (var e = Entry(account.Dn))
            {
                var uac = (int)e.Properties["userAccountControl"].Value;
                e.Properties["userAccountControl"].Value = enabled ? uac & ~UacDisabled : uac | UacDisabled;
                e.CommitChanges();
            }
        });

        public Task Unlock(AdObject user) => Write("Compte déverrouillé : " + user.Name, () =>
        {
            using (var e = Entry(user.Dn))
            {
                e.Properties["lockoutTime"].Value = 0;
                e.CommitChanges();
            }
        });

        public Task CreateGroup(string parentDn, string name, GroupScope scope, bool security) => Write("Groupe " + name + " créé", () =>
        {
            if (!AdNames.IsObjectName(name) || !AdNames.IsSam(name))
            {
                throw new ArgumentException("Nom de groupe invalide : 20 caractères au plus, sans caractère réservé.");
            }
            var type = scope == GroupScope.Global ? 0x2 : scope == GroupScope.DomainLocal ? 0x4 : 0x8;
            if (security)
            {
                type |= unchecked((int)0x80000000);
            }
            using (var parent = Entry(parentDn))
            using (var g = parent.Children.Add("CN=" + AdNames.Rdn(name), "group"))
            {
                g.Properties["sAMAccountName"].Value = name;
                g.Properties["groupType"].Value = type;
                g.CommitChanges();
            }
        });

        /// <summary>
        /// Comme la console : une UO neuve est protégée contre la suppression accidentelle. Windows pose deux refus pour Tout le monde,
        /// « supprimer » et « supprimer l'arborescence » sur l'UO, « supprimer des enfants » sur son parent ; la case de la console
        /// et le module ActiveDirectory ne reconnaissent la protection, et ne savent la retirer, que si les deux sont là.
        /// Seule la DACL est écrite : ni propriétaire ni audit ne sont touchés.
        /// </summary>
        public Task CreateUnit(string parentDn, string name, bool protect) => Write("Unité d'organisation " + name + " créée", () =>
        {
            if (!AdNames.IsObjectName(name))
            {
                throw new ArgumentException("Nom d'unité d'organisation invalide.");
            }
            var everyone = new SecurityIdentifier(WellKnownSidType.WorldSid, null);
            using (var parent = Entry(parentDn))
            using (var ou = parent.Children.Add("OU=" + AdNames.Rdn(name), "organizationalUnit"))
            {
                ou.CommitChanges();
                if (!protect)
                {
                    return;
                }
                ou.Options.SecurityMasks = SecurityMasks.Dacl;
                ou.ObjectSecurity.AddAccessRule(new ActiveDirectoryAccessRule(everyone, ActiveDirectoryRights.Delete | ActiveDirectoryRights.DeleteTree, AccessControlType.Deny));
                ou.CommitChanges();
                parent.Options.SecurityMasks = SecurityMasks.Dacl;
                parent.RefreshCache(new[] { "nTSecurityDescriptor" });
                parent.ObjectSecurity.AddAccessRule(new ActiveDirectoryAccessRule(everyone, ActiveDirectoryRights.DeleteChild, AccessControlType.Deny));
                parent.CommitChanges();
            }
        });

        public Task AddMember(AdObject group, string memberDn) => Write("Ajout dans " + group.Name + " : " + AdNames.Leaf(memberDn), () =>
        {
            using (var g = Entry(group.Dn))
            {
                g.Properties["member"].Add(memberDn);
                g.CommitChanges();
            }
        });

        public Task RemoveMember(AdObject group, string memberDn) => Write("Retrait de " + group.Name + " : " + AdNames.Leaf(memberDn), () =>
        {
            using (var g = Entry(group.Dn))
            {
                g.Properties["member"].Remove(memberDn);
                g.CommitChanges();
            }
        });

        public Task Move(AdObject o, string newParentDn) => Write(o.Name + " déplacé vers " + AdNames.Readable(newParentDn), () =>
        {
            using (var e = Entry(o.Dn))
            using (var target = Entry(newParentDn))
            {
                e.MoveTo(target);
            }
        });

        public Task Rename(AdObject o, string newName) => Write(o.Name + " renommé en " + newName, () =>
        {
            if (!AdNames.IsObjectName(newName))
            {
                throw new ArgumentException("Nouveau nom invalide.");
            }
            var prefix = o.Kind == AdKind.Unit ? "OU=" : "CN=";
            using (var e = Entry(o.Dn))
            {
                e.Rename(prefix + AdNames.Rdn(newName));
            }
        });

        /// <summary>Un objet seul : une UO qui contient encore quelque chose est refusée par l'annuaire, jamais vidée en cascade.</summary>
        public Task Delete(AdObject o) => Write(o.Name + " supprimé", () =>
        {
            using (var e = Entry(o.Dn))
            using (var parent = e.Parent)
            {
                parent.Children.Remove(e);
            }
        });

        public Task SetAttribute(AdObject o, string attribute, string value) => Write(o.Name + " : " + attribute + " modifié", () =>
        {
            if (!IsEditable(attribute))
            {
                throw new ArgumentException("Attribut non modifiable depuis Vigie.");
            }
            if (value != null && value.Length > 1024)
            {
                throw new ArgumentException("Valeur trop longue.");
            }
            using (var e = Entry(o.Dn))
            {
                if (string.IsNullOrWhiteSpace(value))
                {
                    e.Properties[attribute].Clear();
                }
                else
                {
                    e.Properties[attribute].Value = value.Trim();
                }
                e.CommitChanges();
            }
        });

        /// <summary>
        /// Attribue un poste à un utilisateur par l'attribut « géré par » (managedBy) de l'ordinateur ; null retire l'attribution.
        /// Les deux objets viennent de l'annuaire déjà lu, jamais d'une saisie : seul un DN d'utilisateur existant est écrit.
        /// </summary>
        public Task SetOwner(AdObject computer, AdObject user) => Write(computer.Name + (user == null ? " : attribution retirée" : " attribué à " + user.Name), () =>
        {
            if (computer?.Kind != AdKind.Computer)
            {
                throw new ArgumentException("Seul un ordinateur s'attribue.");
            }
            if (user != null && user.Kind != AdKind.User)
            {
                throw new ArgumentException("Un poste s'attribue à un utilisateur.");
            }
            using (var e = Entry(computer.Dn))
            {
                if (user == null)
                {
                    e.Properties["managedBy"].Clear();
                }
                else
                {
                    e.Properties["managedBy"].Value = user.Dn;
                }
                e.CommitChanges();
            }
        });

        /// <summary>Exécute sur un fil de travail, trace le résultat et rend une erreur lisible.</summary>
        private Task Write(string title, Action change) => Task.Run(() =>
        {
            try
            {
                change();
                Journal.Note("Active Directory · " + title, "Contrôleur " + Domain.Server + ", compte " + Account, JournalLevel.Success);
            }
            catch (Exception ex) when (ex is DirectoryServicesCOMException || ex is System.Runtime.InteropServices.COMException
                || ex is TargetInvocationException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is InvalidOperationException)
            {
                var message = Explain(ex);
                Journal.Note("Active Directory · échec : " + title, message, JournalLevel.Error);
                throw new InvalidOperationException(message, ex);
            }
        });

        /// <summary>Les erreurs ADSI arrivent enveloppées et en anglais : on en tire une phrase utile.</summary>
        internal static string Explain(Exception ex)
        {
            var inner = ex is TargetInvocationException t && t.InnerException != null ? t.InnerException : ex;
            if (inner is ArgumentException)
            {
                return inner.Message;
            }
            // ADSI rend parfois le refus d'accès sous cette forme plutôt qu'en COMException.
            var code = inner is System.Runtime.InteropServices.COMException com ? com.ErrorCode : inner is UnauthorizedAccessException ? unchecked((int)0x80070005) : 0;
            switch (code)
            {
                case unchecked((int)0x80070005): return "Accès refusé : ce compte n'a pas le droit de faire cette modification, ou l'objet est protégé contre la suppression accidentelle.";
                case unchecked((int)0x8007052D):
                case unchecked((int)0x800708C5): return "Le mot de passe ne respecte pas la stratégie du domaine (longueur, complexité ou historique).";
                case unchecked((int)0x80071392): return "Un objet de ce nom existe déjà à cet endroit.";
                case unchecked((int)0x80072015): return "Cet objet contient encore d'autres objets : videz-le d'abord.";
                case unchecked((int)0x80072030): return "L'objet n'existe plus : actualisez l'annuaire.";
                case unchecked((int)0x8007203A): return "Le contrôleur de domaine ne répond pas.";
                case unchecked((int)0x8007052E): return "Compte ou mot de passe incorrect.";
                case unchecked((int)0x80072035): return "Le contrôleur refuse cette opération (objet protégé ou contrainte de l'annuaire).";
            }
            return (inner as DirectoryServicesCOMException)?.ExtendedErrorMessage ?? inner.Message;
        }
    }
}
