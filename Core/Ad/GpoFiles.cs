using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;

namespace Vigie.Core.Ad
{
    /// <summary>
    /// Réglages d'une stratégie de groupe lus directement dans ses fichiers SYSVOL, sans module GroupPolicy ni RSAT :
    /// Registry.pol (modèles d'administration), GptTmpl.inf (sécurité) et scripts.ini (scripts d'ouverture et de démarrage).
    /// Ces fichiers viennent du réseau : tailles bornées, rien n'est exécuté ni interprété au-delà de la lecture.
    /// </summary>
    internal static class GpoFiles
    {
        private const int MaxFile = 8 * 1024 * 1024;

        public static List<GpoSetting> Read(string gpoFolder)
        {
            var list = new List<GpoSetting>();
            foreach (var (scope, folder) in new[] { ("Ordinateur", "Machine"), ("Utilisateur", "User") })
            {
                var root = Path.Combine(gpoFolder, folder);
                Registry(Path.Combine(root, "Registry.pol"), scope, list);
                Inf(Path.Combine(root, @"Microsoft\Windows NT\SecEdit\GptTmpl.inf"), scope, list);
                Scripts(Path.Combine(root, @"Scripts\scripts.ini"), scope, list);
                Scripts(Path.Combine(root, @"Scripts\psscripts.ini"), scope, list);
            }
            return list;
        }

        private static byte[] Load(string path)
        {
            if (!File.Exists(path))
            {
                return null;
            }
            if (new FileInfo(path).Length > MaxFile)
            {
                throw new InvalidDataException(Path.GetFileName(path) + " dépasse 8 Mo : lecture refusée.");
            }
            return File.ReadAllBytes(path);
        }

        /// <summary>Format PReg : en-tête « PReg » version 1, puis [clé;valeur;type;taille;données] en UTF-16.</summary>
        private static void Registry(string path, string scope, List<GpoSetting> into)
        {
            var b = Load(path);
            if (b == null || b.Length < 8 || BitConverter.ToUInt32(b, 0) != 0x67655250 || BitConverter.ToUInt32(b, 4) != 1)
            {
                return;
            }
            var i = 8;
            while (i + 2 <= b.Length)
            {
                if (Char(b, i) != '[')
                {
                    break;
                }
                i += 2;
                var key = Text(b, ref i);
                var value = Text(b, ref i);
                if (i + 10 > b.Length)
                {
                    break;
                }
                var type = BitConverter.ToUInt32(b, i);
                i += 4;
                if (Char(b, i) != ';')
                {
                    break;
                }
                i += 2;
                var size = BitConverter.ToUInt32(b, i);
                i += 4;
                if (Char(b, i) != ';')
                {
                    break;
                }
                i += 2;
                if (size > b.Length - i)
                {
                    break;
                }
                var data = Data(b, i, (int)size, type);
                i += (int)size;
                if (Char(b, i) != ']')
                {
                    break;
                }
                i += 2;

                // « **del. » et « **delvals. » sont des consignes de suppression, pas des valeurs.
                string name = value, shown = data;
                if (value.StartsWith("**delvals", StringComparison.OrdinalIgnoreCase))
                {
                    name = "(toutes les valeurs)";
                    shown = "supprimées";
                }
                else if (value.StartsWith("**del.", StringComparison.OrdinalIgnoreCase))
                {
                    name = value.Substring(6);
                    shown = "supprimée";
                }
                else if (value.StartsWith("**", StringComparison.Ordinal))
                {
                    continue;
                }
                into.Add(new GpoSetting { Scope = scope, Area = "Modèles d'administration", Name = key + " › " + name, Value = shown });
            }
        }

        private static char Char(byte[] b, int i) => i + 1 < b.Length ? (char)BitConverter.ToUInt16(b, i) : '\0';

        /// <summary>Chaîne UTF-16 terminée par NUL, suivie d'un « ; ».</summary>
        private static string Text(byte[] b, ref int i)
        {
            var sb = new StringBuilder();
            while (i + 1 < b.Length)
            {
                var c = Char(b, i);
                i += 2;
                if (c == '\0')
                {
                    break;
                }
                if (sb.Length < 1024)
                {
                    sb.Append(c);
                }
            }
            if (Char(b, i) == ';')
            {
                i += 2;
            }
            return sb.ToString();
        }

        private static string Data(byte[] b, int at, int size, uint type)
        {
            switch (type)
            {
                case 4 when size >= 4: return BitConverter.ToUInt32(b, at).ToString();
                case 11 when size >= 8: return BitConverter.ToUInt64(b, at).ToString();
                case 1:
                case 2:
                    return Encoding.Unicode.GetString(b, at, size).TrimEnd('\0');
                case 7:
                    return string.Join(" · ", Encoding.Unicode.GetString(b, at, size).Split(new[] { '\0' }, StringSplitOptions.RemoveEmptyEntries));
                default:
                    return size == 0 ? "" : size + " octet(s) binaires";
            }
        }

        /// <summary>GptTmpl.inf : fichier INI en UTF-16. Les SID des droits sont traduits en noms quand Windows les connaît.</summary>
        private static void Inf(string path, string scope, List<GpoSetting> into)
        {
            var b = Load(path);
            if (b == null)
            {
                return;
            }
            var text = b.Length >= 2 && b[0] == 0xFF && b[1] == 0xFE ? Encoding.Unicode.GetString(b, 2, b.Length - 2) : Encoding.UTF8.GetString(b);
            string section = null;
            foreach (var raw in text.Split('\n'))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith(";", StringComparison.Ordinal))
                {
                    continue;
                }
                if (line.StartsWith("[", StringComparison.Ordinal))
                {
                    section = line.Trim('[', ']');
                    continue;
                }
                if (section == null || section == "Unicode" || section == "Version")
                {
                    continue;
                }
                var eq = line.IndexOf('=');
                if (eq < 0)
                {
                    continue;
                }
                var name = line.Substring(0, eq).Trim();
                var value = line.Substring(eq + 1).Trim();
                if (section == "Privilege Rights" || section == "Group Membership")
                {
                    value = Sids(value);
                }
                into.Add(new GpoSetting { Scope = scope, Area = "Sécurité · " + SectionName(section), Name = name, Value = value });
            }
        }

        private static string SectionName(string s)
        {
            switch (s)
            {
                case "System Access": return "comptes et mots de passe";
                case "Event Audit": return "audit";
                case "Privilege Rights": return "droits utilisateur";
                case "Registry Values": return "options de sécurité";
                case "Group Membership": return "groupes restreints";
                case "Service General Setting": return "services";
                case "File Security": return "fichiers";
                case "Registry Keys": return "clés de registre";
                default: return s;
            }
        }

        private static string Sids(string list)
        {
            var parts = list.Split(',');
            for (var i = 0; i < parts.Length; i++)
            {
                var p = parts[i].Trim();
                if (!p.StartsWith("*S-", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                try
                {
                    parts[i] = new SecurityIdentifier(p.Substring(1)).Translate(typeof(NTAccount)).Value;
                }
                catch (Exception ex) when (ex is ArgumentException || ex is IdentityNotMappedException || ex is SystemException)
                {
                    parts[i] = p.Substring(1);
                }
            }
            return string.Join(", ", parts);
        }

        private static void Scripts(string path, string scope, List<GpoSetting> into)
        {
            var b = Load(path);
            if (b == null)
            {
                return;
            }
            var text = b.Length >= 2 && b[0] == 0xFF && b[1] == 0xFE ? Encoding.Unicode.GetString(b, 2, b.Length - 2) : Encoding.Default.GetString(b);
            string section = null;
            GpoSetting last = null;
            foreach (var raw in text.Split('\n'))
            {
                var line = raw.Trim();
                if (line.StartsWith("[", StringComparison.Ordinal))
                {
                    section = line.Trim('[', ']');
                    last = null;
                    continue;
                }
                var eq = line.IndexOf('=');
                if (section == null || eq < 0)
                {
                    continue;
                }
                var name = line.Substring(0, eq);
                var value = line.Substring(eq + 1);
                // Chaque script tient sur deux lignes : NCmdLine puis NParameters, ses arguments.
                if (name.EndsWith("CmdLine", StringComparison.OrdinalIgnoreCase))
                {
                    last = new GpoSetting { Scope = scope, Area = "Scripts · " + section, Name = "Script " + name.Substring(0, name.Length - 7), Value = value };
                    into.Add(last);
                }
                else if (last != null && value.Length > 0 && name.EndsWith("Parameters", StringComparison.OrdinalIgnoreCase)
                    && last.Name == "Script " + name.Substring(0, name.Length - 10))
                {
                    last.Value += " " + value;
                }
            }
        }
    }

    /// <summary>
    /// Connexion SMB authentifiée au partage SYSVOL quand Vigie parle au domaine avec un autre compte que la session.
    /// La connexion n'est pas mémorisée par Windows (pas de CONNECT_UPDATE_PROFILE) et se ferme à la fin de la lecture.
    /// </summary>
    internal sealed class SmbShare : IDisposable
    {
        private readonly string _share;

        private SmbShare(string share) => _share = share;

        public static SmbShare Open(string share, string user, string password)
        {
            if (string.IsNullOrEmpty(user))
            {
                return new SmbShare(null);
            }
            var res = new NetResource { Type = 1, RemoteName = share };
            var code = WNetAddConnection2(res, password, user, 0);
            // 1219 : déjà connecté à ce serveur avec ce compte ou un autre ; Windows réutilise alors la connexion existante.
            // 5 alors que le compte est bon : Windows durcit SYSVOL et NETLOGON (authentification mutuelle Kerberos), impossible avec un
            // contrôleur joint par son adresse IP ou hors du DNS du domaine. Vigie ne contourne pas cette protection, il l'explique.
            if (code == 5)
            {
                throw new IOException("Windows refuse SYSVOL sans authentification Kerberos : c'est sa protection contre un faux contrôleur. "
                    + "Joignez le contrôleur par son nom DNS depuis un poste qui utilise le DNS du domaine, ou lancez Vigie sur un serveur du domaine.");
            }
            if (code != 0 && code != 1219)
            {
                throw new IOException("Accès au partage SYSVOL refusé (code " + code + ").");
            }
            return new SmbShare(code == 0 ? share : null);
        }

        public void Dispose()
        {
            if (_share != null)
            {
                WNetCancelConnection2(_share, 0, true);
            }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private sealed class NetResource
        {
            public int Scope, Type, DisplayType, Usage;
            public string LocalName, RemoteName, Comment, Provider;
        }

        [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
        private static extern int WNetAddConnection2(NetResource resource, string password, string user, int flags);

        [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
        private static extern int WNetCancelConnection2(string name, int flags, bool force);
    }
}
