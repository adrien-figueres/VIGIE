using System;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Vigie.Core.Virt
{
    /// <summary>
    /// Une clé SSH par VM, jamais celle de l'utilisateur : la perdre n'ouvre qu'une machine. ssh.exe exige un fichier en clair,
    /// d'où un droit d'accès limité au compte courant et le refus des volumes qui ne savent pas le porter.
    /// </summary>
    public static class VmKeys
    {
        private const string Comment = "vigie";
        private const string Limits = "no-agent-forwarding,no-port-forwarding,no-X11-forwarding";
        private static readonly Regex PublicRx = new Regex(@"^ssh-ed25519 [A-Za-z0-9+/]+={0,2} " + Comment + @"\z", RegexOptions.Compiled);

        private static string Folder => Path.Combine(Settings.DataDir, "cles-vm");
        private static string FileOf(Guid vm) => Path.Combine(Folder, vm.ToString("N"));
        private static string HostKeyOf(Guid vm) => FileOf(vm) + ".hote";
        private static string KeyGen => Sh.System32(@"OpenSSH\ssh-keygen.exe");

        /// <summary>Chemin de la clé privée de cette VM, ou null si elle n'en a pas encore.</summary>
        public static string Find(Guid vm)
        {
            if (!Settings.Writable)
            {
                return null;
            }
            var file = FileOf(vm);
            return File.Exists(file) ? file : null;
        }

        /// <summary>
        /// Options ssh de cette VM, ou null si elle n'a pas de clé. Une VM dont Vigie a choisi la clé d'hôte est reconnue par son identifiant :
        /// son empreinte est connue avant la première connexion et ne dépend pas de l'adresse que lui donne le DHCP.
        /// </summary>
        public static string Options(Guid vm)
        {
            var key = Find(vm);
            if (key == null)
            {
                return null;
            }
            var options = "-o IdentitiesOnly=yes -i \"" + key.Replace('\\', '/').Replace("%", "%%") + "\""; // ssh développe les % de ce chemin
            return File.Exists(HostKeyOf(vm) + ".pub") ? options + " -o HostKeyAlias=vm-" + vm.ToString("N") : options;
        }

        /// <summary>Crée la clé au besoin et retourne sa partie publique, seule à sortir de ce poste.</summary>
        public static async Task<string> Ensure(Guid vm)
        {
            if (!Settings.Writable)
            {
                throw new ArgumentException("Le dossier de Vigie n'est pas modifiable, ou le mode Fantôme est actif : aucune clé ne peut être gardée.");
            }
            if (!CanProtect())
            {
                throw new ArgumentException("Le dossier de Vigie doit être sur un volume NTFS ou ReFS local pour protéger la clé.");
            }
            if (!File.Exists(KeyGen))
            {
                throw new ArgumentException("Client OpenSSH absent de Windows.");
            }

            var file = FileOf(vm);
            var pub = file + ".pub";
            try
            {
                if (!File.Exists(file) || !File.Exists(pub))
                {
                    Forget(vm);
                    Seal();
                    var r = await Sh.Run(KeyGen, "-q -t ed25519 -N \"\" -C " + Comment + " -f \"" + file + "\"");
                    if (!r.Ok)
                    {
                        throw new IOException(r.Err);
                    }
                }
                Lock(file);
                var line = File.ReadAllText(pub).Trim();
                if (!PublicRx.IsMatch(line))
                {
                    throw new IOException("Clé publique inattendue.");
                }
                return line;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidOperationException || ex is PrivilegeNotHeldException)
            {
                Journal.Note("Clé SSH de VM impossible à créer", ex.Message, JournalLevel.Error);
                Forget(vm);
                throw new ArgumentException("La clé SSH n'a pas pu être créée, voir la Boîte noire.");
            }
        }

        /// <summary>
        /// Clé d'hôte choisie ici pour que la VM soit identifiée dès sa première réponse. La partie privée ne reste pas sur ce poste,
        /// elle part dans le disque de premier démarrage ; la partie publique entre dans les empreintes connues.
        /// </summary>
        public static async Task<(string Private, string Public)> NewHostKey(Guid vm)
        {
            var file = HostKeyOf(vm);
            try
            {
                Seal();
                var r = await Sh.Run(KeyGen, "-q -t ed25519 -N \"\" -C " + Comment + " -f \"" + file + "\"");
                if (!r.Ok)
                {
                    throw new IOException(r.Err);
                }
                var line = File.ReadAllText(file + ".pub").Trim();
                if (!PublicRx.IsMatch(line))
                {
                    throw new IOException("Clé publique inattendue.");
                }
                File.AppendAllText(DockerProbe.KnownHosts(), "vm-" + vm.ToString("N") + " " + line.Substring(0, line.LastIndexOf(' ')) + "\n");
                return (File.ReadAllText(file), line);
            }
            finally
            {
                if (File.Exists(file))
                {
                    File.Delete(file);
                }
            }
        }

        /// <summary>Le dossier des clés, puis ce qui en hérite, n'est lisible que par le compte courant et le système.</summary>
        private static void Seal()
        {
            Directory.CreateDirectory(Folder);
            Directory.SetAccessControl(Folder, SealedFolder());
        }

        internal static DirectorySecurity SealedFolder()
        {
            var acl = new DirectorySecurity();
            Allow(acl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit);
            return acl;
        }

        /// <summary>Le système doit garder l'accès : c'est lui qui, pour Hyper-V, donne à la VM le droit de lire ce fichier.</summary>
        internal static FileSecurity SealedFile()
        {
            var acl = new FileSecurity();
            Allow(acl, InheritanceFlags.None);
            return acl;
        }

        private static void Allow(FileSystemSecurity acl, InheritanceFlags inherit)
        {
            using var id = WindowsIdentity.GetCurrent();
            acl.SetAccessRuleProtection(true, false);
            foreach (var who in new IdentityReference[] { id.User, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null) })
            {
                acl.AddAccessRule(new FileSystemAccessRule(who, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            }
        }

        private static bool CanProtect()
        {
            try
            {
                var d = new DriveInfo(Path.GetPathRoot(Settings.DataDir));
                return d.IsReady && d.DriveType == DriveType.Fixed && (d.DriveFormat == "NTFS" || d.DriveFormat == "ReFS");
            }
            catch (Exception ex) when (ex is ArgumentException || ex is IOException)
            {
                return false;
            }
        }

        private static void Lock(string file)
        {
            using var id = WindowsIdentity.GetCurrent();
            var acl = new FileSecurity();
            acl.SetAccessRuleProtection(true, false);
            acl.AddAccessRule(new FileSystemAccessRule(id.User, FileSystemRights.FullControl, AccessControlType.Allow));
            File.SetAccessControl(file, acl);
        }

        public static void Forget(Guid vm)
        {
            try
            {
                File.Delete(FileOf(vm));
                File.Delete(FileOf(vm) + ".pub");
                File.Delete(HostKeyOf(vm) + ".pub");
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
        }

        /// <summary>Ligne d'authorized_keys. Les options interdisent à une clé volée de servir de tunnel vers d'autres machines.</summary>
        public static string Authorized(string publicKey)
        {
            if (publicKey == null || !PublicRx.IsMatch(publicKey))
            {
                throw new ArgumentException("Clé publique refusée.");
            }
            return Limits + " " + publicKey;
        }

        /// <summary>Ajoute la clé au compte, sans doublon.</summary>
        public static string InstallScript(string publicKey)
        {
            var line = Authorized(publicKey);
            return "umask 077\n" +
                "mkdir -p ~/.ssh\n" +
                "f=~/.ssh/authorized_keys\n" +
                "touch \"$f\"\n" +
                "chmod 700 ~/.ssh\n" +
                "chmod 600 \"$f\"\n" +
                // Sans saut de ligne final, la clé se collerait à la précédente et les rendrait toutes deux inutilisables.
                "grep -qxF '" + line + "' \"$f\" || { [ -z \"$(tail -c1 \"$f\")\" ] || echo >> \"$f\"; echo '" + line + "' >> \"$f\"; }\n" +
                "echo 'Clé de Vigie installée.'\n";
        }
    }
}
