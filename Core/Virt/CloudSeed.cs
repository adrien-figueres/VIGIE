using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Security.AccessControl;
using System.Text;
using System.Text.RegularExpressions;

namespace Vigie.Core.Virt
{
    /// <summary>
    /// Disque de premier démarrage lu par cloud-init (source NoCloud) : un ISO nommé cidata avec user-data et meta-data.
    /// Il porte la clé privée d'hôte de la VM, et il est retiré dès que la VM a répondu.
    /// </summary>
    public static class CloudSeed
    {
        public const string Account = "vigie";
        public const string FileName = "premier-demarrage.iso";
        public const string DoneFile = "/etc/cloud/cloud-init.disabled";
        private const int JolietAndIso = 3; // FsiFileSystemISO9660 | FsiFileSystemJoliet

        private static readonly Regex PublicKeyRx = new Regex(@"^ssh-ed25519 [A-Za-z0-9+/]+={0,2}( \S+)?\z", RegexOptions.Compiled);
        private static readonly Regex KeyboardRx = new Regex(@"\A[a-z]{2}\z", RegexOptions.Compiled);
        private static readonly Regex PrivateKeyRx = new Regex(@"\A-----BEGIN OPENSSH PRIVATE KEY-----\n[A-Za-z0-9+/=\n]+-----END OPENSSH PRIVATE KEY-----\n?\z", RegexOptions.Compiled);

        /// <summary>Un nom de machine valable, quel que soit le nom libre de la VM.</summary>
        public static string HostName(string vmName)
        {
            var name = Regex.Replace((vmName ?? "").ToLowerInvariant(), "[^a-z0-9-]+", "-").Trim('-');
            if (name.Length > 40)
            {
                name = name.Substring(0, 40).Trim('-');
            }
            return name.Length == 0 ? "vm" : name;
        }

        /// <summary>Compte sans mot de passe, connexion par clé seulement : aucun mot de passe par défaut n'existe dans la VM.</summary>
        /// <param name="keyboard">Disposition XKB de la console (« fr »), ou null pour garder celle de l'image, QWERTY US.</param>
        public static string UserData(string vmName, string accountKeyLine, string hostPrivate, string hostPublic, string keyboard = null)
        {
            if (keyboard != null && !KeyboardRx.IsMatch(keyboard))
            {
                throw new ArgumentException("Disposition de clavier refusée.");
            }
            hostPrivate = (hostPrivate ?? "").Replace("\r", "");
            if (!PrivateKeyRx.IsMatch(hostPrivate) || !PublicKeyRx.IsMatch(hostPublic ?? "") || (accountKeyLine ?? "").IndexOfAny(new[] { '"', '\n', '\r', '\\' }) >= 0)
            {
                throw new ArgumentException("Clé refusée pour le premier démarrage.");
            }

            var b = new StringBuilder();
            b.Append("#cloud-config\n");
            b.Append("hostname: ").Append(HostName(vmName)).Append('\n');
            b.Append("manage_etc_hosts: true\n");
            b.Append("ssh_pwauth: false\n");
            b.Append("disable_root: true\n");
            b.Append("users:\n");
            b.Append("  - name: ").Append(Account).Append('\n');
            b.Append("    gecos: Compte de pilotage Vigie\n");
            b.Append("    shell: /bin/bash\n");
            b.Append("    lock_passwd: true\n");
            b.Append("    sudo: ALL=(ALL) NOPASSWD:ALL\n");
            b.Append("    ssh_authorized_keys:\n");
            b.Append("      - \"").Append(accountKeyLine).Append("\"\n");
            b.Append("ssh_deletekeys: true\n");
            b.Append("ssh_genkeytypes: []\n");
            b.Append("ssh_keys:\n");
            b.Append("  ed25519_private: |\n");
            foreach (var line in hostPrivate.TrimEnd('\n').Split('\n'))
            {
                b.Append("    ").Append(line).Append('\n');
            }
            b.Append("  ed25519_public: ").Append(hostPublic).Append('\n');
            // Sans son disque, cloud-init croirait à une nouvelle machine et remplacerait la clé d'hôte. Ce fichier est aussi le signal que le premier démarrage est fini.
            if (keyboard != null)
            {
                // Module keyboard pour Debian et Ubuntu (/etc/default/keyboard) ; localectl règle aussi la console texte d'Alma et Rocky.
                b.Append("keyboard:\n");
                b.Append("  layout: ").Append(keyboard).Append('\n');
            }
            b.Append("runcmd:\n");
            if (keyboard != null)
            {
                b.Append("  - [sh, -c, \"localectl set-keymap ").Append(keyboard).Append(" 2>/dev/null || true; command -v setupcon >/dev/null && setupcon -k --force 2>/dev/null || true\"]\n");
            }
            b.Append("  - touch ").Append(DoneFile).Append('\n');
            b.Append("  - sync\n");
            return b.ToString();
        }

        public static string MetaData(Guid vm, string vmName) => "instance-id: " + vm.ToString("N") + "\nlocal-hostname: " + HostName(vmName) + "\n";

        /// <summary>Écrit l'ISO avec le moteur de gravure de Windows. Le dossier intermédiaire, qui contient la clé d'hôte, ne survit pas à l'appel.</summary>
        public static void Write(string iso, string userData, string metaData) =>
            WriteImage(iso, "cidata", new System.Collections.Generic.Dictionary<string, string> { ["user-data"] = userData, ["meta-data"] = metaData });

        /// <summary>ISO fermé aux autres comptes, avec ces fichiers à sa racine. Sert aussi au fichier de réponse d'une installation de Windows.</summary>
        public static void WriteImage(string iso, string volume, System.Collections.Generic.IDictionary<string, string> files)
        {
            var work = iso + ".tmp";
            Directory.CreateDirectory(work, VmKeys.SealedFolder());
            try
            {
                foreach (var f in files)
                {
                    if (f.Key.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                    {
                        throw new ArgumentException("Nom de fichier refusé.");
                    }
                    File.WriteAllText(Path.Combine(work, f.Key), f.Value, new UTF8Encoding(false));
                }
                var image = Activator.CreateInstance(Type.GetTypeFromProgID("IMAPI2FS.MsftFileSystemImage", true));
                Set(image, "FileSystemsToCreate", JolietAndIso);
                Set(image, "VolumeName", volume);
                Call(Get(image, "Root"), "AddTree", work, false);
                var result = Call(image, "CreateResultImage");
                var stream = (IStream)Get(result, "ImageStream");
                using var output = new FileStream(iso, FileMode.CreateNew, FileSystemRights.Write, FileShare.None, 1 << 16, FileOptions.None, VmKeys.SealedFile());
                var buffer = new byte[1 << 16];
                var read = Marshal.AllocCoTaskMem(4);
                try
                {
                    while (true)
                    {
                        stream.Read(buffer, buffer.Length, read);
                        var n = Marshal.ReadInt32(read);
                        if (n <= 0)
                        {
                            break;
                        }
                        output.Write(buffer, 0, n);
                    }
                }
                finally
                {
                    Marshal.FreeCoTaskMem(read);
                }
            }
            catch (Exception ex) when (ex is TargetInvocationException || ex is COMException)
            {
                throw new IOException("Le disque de premier démarrage n'a pas pu être écrit : " + (ex.InnerException ?? ex).Message);
            }
            finally
            {
                try
                {
                    Directory.Delete(work, true);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    Journal.Note("Dossier de premier démarrage à effacer", work, JournalLevel.Warning);
                }
            }
        }

        private static object Get(object o, string name) => o.GetType().InvokeMember(name, BindingFlags.GetProperty, null, o, null);
        private static void Set(object o, string name, object value) => o.GetType().InvokeMember(name, BindingFlags.SetProperty, null, o, new[] { value });
        private static object Call(object o, string name, params object[] args) => o.GetType().InvokeMember(name, BindingFlags.InvokeMethod, null, o, args);
    }
}
