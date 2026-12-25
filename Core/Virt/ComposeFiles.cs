using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Vigie.Core.Virt
{
    /// <summary>
    /// Fichiers d'un projet Compose et son lancement sur une machine. Le .env et le dossier secrets/ ne sont lisibles que par le compte courant
    /// et le système ; le modèle gardé par Vigie (vigie-projet.json) ne contient aucun secret.
    /// </summary>
    public static class ComposeFiles
    {
        public const string ModelFile = "vigie-projet.json";
        private static readonly string[] ComposeNames = { "compose.yaml", "compose.yml", "docker-compose.yml", "docker-compose.yaml" };

        private static string ListPath => Path.Combine(Settings.DataDir, "projets-compose.json");

        // ---------- Projets connus ----------

        public static List<string> Known()
        {
            try
            {
                if (!File.Exists(ListPath))
                {
                    return new List<string>();
                }
                return (Json.Read<List<string>>(File.ReadAllText(ListPath)) ?? new List<string>()).Where(f => f != null).Select(f => f.TrimEnd('\\')).Where(HyperV.IsSafePath).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is InvalidOperationException)
            {
                return new List<string>();
            }
        }

        private static void SaveList(List<string> list)
        {
            if (!Settings.Writable)
            {
                return;
            }
            try
            {
                Directory.CreateDirectory(Settings.DataDir);
                File.WriteAllText(ListPath, Json.Write(list));
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
        }

        public static void Remember(string folder)
        {
            var list = Known();
            if (!list.Contains(folder, StringComparer.OrdinalIgnoreCase))
            {
                list.Add(folder);
            }
            SaveList(list);
        }

        public static void Forget(string folder) => SaveList(Known().Where(f => !string.Equals(f, folder, StringComparison.OrdinalIgnoreCase)).ToList());

        public static string DefaultFolder(string name) => Path.Combine(Hangar.Folder, "Projets", name);

        // ---------- Lecture ----------

        public static string ComposePath(string folder) => ComposeNames.Select(n => Path.Combine(folder, n)).FirstOrDefault(File.Exists);

        public static ComposeProject LoadModel(string folder)
        {
            try
            {
                var file = Path.Combine(folder, ModelFile);
                if (!File.Exists(file))
                {
                    return null;
                }
                var p = Json.Read<ComposeProject>(File.ReadAllText(file));
                if (p == null || !ComposeKit.IsValidName(p.Name))
                {
                    return null;
                }
                p.Services = (p.Services ?? new List<ComposeService>()).Where(s => s != null && ComposeKit.IsValidName(s.Name) && ComposeKit.Template(s.Template) != null).ToList();
                return p;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is InvalidOperationException)
            {
                return null;
            }
        }

        public static Dictionary<string, string> LoadEnv(string folder)
        {
            try
            {
                var file = Path.Combine(folder, ".env");
                return File.Exists(file) ? ComposeKit.ParseEnv(File.ReadAllText(file)) : new Dictionary<string, string>();
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                return new Dictionary<string, string>();
            }
        }

        /// <summary>Ports TCP déjà en écoute sur l'hôte, y compris ceux publiés par Docker Desktop.</summary>
        public static HashSet<int> ListeningPorts()
        {
            try
            {
                return new HashSet<int>(IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Select(e => e.Port));
            }
            catch (NetworkInformationException)
            {
                return new HashSet<int>();
            }
        }

        public static string Read(string file)
        {
            try
            {
                return file != null && File.Exists(file) ? File.ReadAllText(file) : null;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                return null;
            }
        }

        // ---------- Écriture ----------

        /// <summary>Écrit tous les fichiers du projet. Les dossiers montés (site, src, app) sont créés vides s'ils manquent, jamais vidés.</summary>
        public static void Save(string folder, ComposeProject p, Dictionary<string, string> env)
        {
            if (!HyperV.IsSafePath(folder))
            {
                throw new ArgumentException("Dossier refusé : chemin local complet, sans guillemet ni caractère spécial.");
            }
            // Un dossier créé par Vigie est fermé aux autres comptes : à la racine d'un disque, il hériterait de « Utilisateurs authentifiés : modifier »,
            // et un autre compte pourrait réécrire le fichier Compose que Docker exécute avec des droits d'administrateur.
            if (!Directory.Exists(folder))
            {
                var parent = Path.GetDirectoryName(folder);
                if (parent != null)
                {
                    Directory.CreateDirectory(parent);
                }
                Directory.CreateDirectory(folder, VmKeys.SealedFolder());
            }
            Refuse(folder);
            File.WriteAllText(Path.Combine(folder, "docker-compose.yml"), ComposeKit.Compose(p), new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(folder, "Makefile"), ComposeKit.Makefile(p).Replace("\r\n", "\n"), new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(folder, ".env.example"), ComposeKit.EnvFile(p, env, true), new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(folder, ModelFile), Json.Write(p), new UTF8Encoding(false));
            EnsureIgnored(folder);
            SaveEnv(folder, p, env);

            foreach (var t in p.Services.Select(s => ComposeKit.Template(s.Template)).Where(t => t != null))
            {
                foreach (var v in t.Volumes.Where(v => v.StartsWith("./", StringComparison.Ordinal)))
                {
                    var dir = Path.Combine(folder, v.Substring(2).Split(':')[0]);
                    if (Directory.Exists(dir))
                    {
                        continue;
                    }
                    Directory.CreateDirectory(dir);
                    if (t.Id == "nginx")
                    {
                        File.WriteAllText(Path.Combine(dir, "index.html"), "<!doctype html><meta charset=\"utf-8\"><title>" + p.Name + "</title><h1>" + p.Name + "</h1><p>Servi par Nginx, projet créé par Vigie.</p>\n", new UTF8Encoding(false));
                    }
                }
            }
        }

        /// <summary>Le .env et les fichiers de secrets naissent fermés : jamais un instant lisibles par les autres comptes.</summary>
        public static void SaveEnv(string folder, ComposeProject p, Dictionary<string, string> env)
        {
            var file = Path.Combine(folder, ".env");
            WriteSealed(file, p != null ? ComposeKit.EnvFile(p, env, false) : string.Concat(env.Where(e => ComposeKit.IsValidKey(e.Key)).Select(e => e.Key + "=" + ComposeKit.Quote(ComposeKit.Clean(e.Value)) + "\n")));
            if (p == null)
            {
                return;
            }
            var secrets = ComposeKit.SecretFiles(p);
            if (secrets.Count == 0)
            {
                return;
            }
            var dir = Path.Combine(folder, "secrets");
            if (!Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir, VmKeys.SealedFolder());
            }
            Refuse(dir);
            Directory.SetAccessControl(dir, VmKeys.SealedFolder());
            foreach (var s in secrets)
            {
                WriteSealed(Path.Combine(dir, s.Key + ".txt"), env.TryGetValue(s.Value, out var v) ? ComposeKit.Clean(v) : "");
            }
        }

        /// <summary>
        /// Le fichier est recréé avec son ACL dès sa création : un ancien fichier pourrait être tenu ouvert par un autre compte, qui lirait ensuite
        /// les nouveaux secrets. CreateNew échoue si quelqu'un l'a recréé entre-temps.
        /// </summary>
        private static void WriteSealed(string file, string text)
        {
            if (File.Exists(file))
            {
                Refuse(file);
                File.Delete(file);
            }
            var bytes = new UTF8Encoding(false).GetBytes(text.Replace("\r\n", "\n"));
            using var fs = new FileStream(file, FileMode.CreateNew, FileSystemRights.WriteData | FileSystemRights.Synchronize, FileShare.None, 4096, FileOptions.None, VmKeys.SealedFile());
            fs.Write(bytes, 0, bytes.Length);
        }

        /// <summary>Un lien ou une jonction posé à la place d'un fichier ou d'un dossier du projet enverrait les secrets ailleurs.</summary>
        private static void Refuse(string path)
        {
            if ((File.Exists(path) || Directory.Exists(path)) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            {
                throw new IOException("Lien ou jonction refusé : " + path);
            }
        }

        /// <summary>Comptes autres que soi, le système et les administrateurs qui peuvent modifier ce fichier ou ce dossier, ou une liste vide.</summary>
        public static List<string> OtherWriters(string path)
        {
            const FileSystemRights write = FileSystemRights.WriteData | FileSystemRights.AppendData | FileSystemRights.Delete | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;
            var list = new List<string>();
            try
            {
                FileSystemSecurity acl = File.Exists(path) ? (FileSystemSecurity)File.GetAccessControl(path) : Directory.Exists(path) ? Directory.GetAccessControl(path) : null;
                if (acl == null)
                {
                    return list;
                }
                using var me = WindowsIdentity.GetCurrent();
                var ok = new HashSet<string> { me.User.Value, "S-1-5-18", "S-1-5-32-544", "S-1-3-0", "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464" };
                foreach (FileSystemAccessRule r in acl.GetAccessRules(true, true, typeof(SecurityIdentifier)))
                {
                    if (r.AccessControlType != AccessControlType.Allow || (r.FileSystemRights & write) == 0 || ok.Contains(r.IdentityReference.Value))
                    {
                        continue;
                    }
                    if (r.PropagationFlags.HasFlag(PropagationFlags.InheritOnly))
                    {
                        continue;
                    }
                    try
                    {
                        list.Add(r.IdentityReference.Translate(typeof(NTAccount)).Value);
                    }
                    catch (IdentityNotMappedException)
                    {
                        list.Add(r.IdentityReference.Value);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is PrivilegeNotHeldException) { }
            return list.Distinct().ToList();
        }

        public static void Seal(string file) => File.SetAccessControl(file, VmKeys.SealedFile());

        /// <summary>Comptes autres que soi, le système et les administrateurs qui peuvent lire ce fichier, ou une liste vide.</summary>
        public static List<string> OtherReaders(string file)
        {
            var list = new List<string>();
            try
            {
                if (!File.Exists(file))
                {
                    return list;
                }
                using var me = WindowsIdentity.GetCurrent();
                var ok = new HashSet<string> { me.User.Value, "S-1-5-18", "S-1-5-32-544" };
                foreach (FileSystemAccessRule r in File.GetAccessControl(file).GetAccessRules(true, true, typeof(SecurityIdentifier)))
                {
                    if (r.AccessControlType != AccessControlType.Allow || (r.FileSystemRights & FileSystemRights.ReadData) == 0)
                    {
                        continue;
                    }
                    var sid = r.IdentityReference.Value;
                    if (ok.Contains(sid))
                    {
                        continue;
                    }
                    try
                    {
                        list.Add(r.IdentityReference.Translate(typeof(NTAccount)).Value);
                    }
                    catch (IdentityNotMappedException)
                    {
                        list.Add(sid);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is PrivilegeNotHeldException) { }
            return list.Distinct().ToList();
        }

        /// <summary>Ajoute au .gitignore les lignes manquantes, sans toucher au reste.</summary>
        public static void EnsureIgnored(string folder)
        {
            var file = Path.Combine(folder, ".gitignore");
            var text = File.Exists(file) ? File.ReadAllText(file) : "";
            var lines = text.Replace("\r", "").Split('\n').Select(l => l.Trim()).ToList();
            var missing = ComposeKit.GitIgnore.Split('\n').Where(l => l.Length > 0 && !l.StartsWith("#", StringComparison.Ordinal) && !lines.Contains(l) && !lines.Contains("/" + l)).ToList();
            if (missing.Count == 0)
            {
                return;
            }
            var add = (text.Length > 0 && !text.EndsWith("\n", StringComparison.Ordinal) ? "\n" : "") + (text.Length == 0 ? "# Secrets : jamais dans un dépôt.\n" : "") + string.Join("\n", missing) + "\n";
            File.AppendAllText(file, add, new UTF8Encoding(false));
        }

        public static bool Ignored(string folder)
        {
            var text = Read(Path.Combine(folder, ".gitignore")) ?? "";
            return text.Replace("\r", "").Split('\n').Select(l => l.Trim()).Any(l => l == ".env" || l == "/.env" || l == "*.env" || l == ".env*");
        }

        private static readonly Regex InlineRx = new Regex(@"^[ \t]*-?[ \t]*([A-Za-z0-9_]*(PASS|SECRET|TOKEN|KEY)[A-Za-z0-9_]*)[ \t]*[:=][ \t]*(\S.*?)[ \t]*$", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Multiline);

        /// <summary>Secrets écrits en clair dans un fichier Compose : toute valeur qui n'est ni une variable ni un chemin de secret.</summary>
        public static List<string> InlineSecrets(string compose)
        {
            var list = new List<string>();
            foreach (Match m in InlineRx.Matches(compose ?? ""))
            {
                var key = m.Groups[1].Value;
                var value = m.Groups[3].Value.Trim('"', '\'');
                if (key.EndsWith("_FILE", StringComparison.OrdinalIgnoreCase) || value.StartsWith("$", StringComparison.Ordinal) || value.StartsWith("/run/secrets", StringComparison.Ordinal) || value.StartsWith("./secrets", StringComparison.Ordinal) || value == "{}")
                {
                    continue;
                }
                list.Add(key);
            }
            return list.Distinct().ToList();
        }

        // ---------- Lancement ----------

        public static readonly string[] Verbs = { "up", "down", "pull", "config", "ps", "restart" };

        private static string Args(string verb) => verb switch
        {
            "up" => "up -d --remove-orphans",
            "config" => "config --quiet",
            "ps" => "ps",
            _ => verb
        };

        private static string RemoteDir(string name) => "vigie-projets/" + name;

        /// <summary>Lance une commande Compose sur la machine choisie. Pour une VM, le dossier est d'abord copié par SSH (tar), .env et secrets refermés à l'arrivée.</summary>
        public static async Task<ShResult> Run(EngineRef target, string folder, string name, string verb, Action<string> onLine, CancellationToken ct)
        {
            if (!Verbs.Contains(verb))
            {
                throw new ArgumentException("Commande refusée.");
            }
            if (!HyperV.IsSafePath(folder))
            {
                throw new ArgumentException("Dossier refusé.");
            }
            if (!ComposeKit.IsValidName(name))
            {
                throw new ArgumentException("Nom de projet refusé.");
            }
            var compose = ComposePath(folder) ?? throw new ArgumentException("Aucun fichier Compose dans ce dossier.");

            switch (target.Kind)
            {
                case EngineKind.Host:
                    var exe = DockerProbe.HostExe() ?? throw new ArgumentException("Docker introuvable sur l'hôte.");
                    return await Sh.Run(exe, "compose -p " + name + " --project-directory \"" + folder + "\" -f \"" + compose + "\" " + Args(verb), onLine, ct, new UTF8Encoding(false));

                case EngineKind.Wsl:
                    // wslpath suit le point de montage réglé dans la distribution, /mnt par défaut.
                    var script = DockerMap.Prelude + "cd \"$(wslpath -u '" + folder + "')\" || exit 1\n$D compose -p " + name + " -f " + Path.GetFileName(compose) + " " + Args(verb) + " 2>&1\n";
                    return await DockerMap.Shell(target, script, 0, ct, onLine);

                default:
                    // En mode Fantôme, aucune empreinte n'est gardée : la VM ne peut pas être reconnue, rien ne lui est envoyé.
                    if (!Settings.Writable)
                    {
                        throw new ArgumentException("Mode Fantôme : l'empreinte de la VM ne peut pas être vérifiée, Vigie ne lui envoie pas le projet.");
                    }
                    if (verb != "down" && verb != "ps")
                    {
                        onLine?.Invoke("Copie du projet vers " + target.Name + "…");
                        var copied = await Upload(target, folder, name, ct);
                        if (!copied.Ok)
                        {
                            return copied;
                        }
                    }
                    var remote = DockerMap.Prelude + "cd " + RemoteDir(name) + " || exit 1\nchmod 600 .env 2>/dev/null; chmod -R go-rwx secrets 2>/dev/null\n$D compose -p " + name + " -f " + Path.GetFileName(compose) + " " + Args(verb) + " 2>&1\n";
                    return await DockerMap.Shell(target, remote, 0, ct, onLine);
            }
        }

        /// <summary>tar de Windows vers tar de la VM, par l'entrée de ssh : aucune limite de taille, aucun fichier temporaire. Sauvegardes, .git et node_modules restent sur le poste.</summary>
        private static Task<ShResult> Upload(EngineRef target, string folder, string name, CancellationToken ct) => Task.Run(() =>
        {
            var result = new ShResult();
            var tar = Sh.System32("tar.exe");
            if (!File.Exists(tar))
            {
                result.Code = 1;
                result.Err = "tar.exe absent de Windows (Windows 10 1803 ou plus récent requis).";
                return result;
            }
            // umask 077 dès la réception : .env et secrets/ ne sont jamais lisibles par les autres comptes de la VM, même si la suite échoue.
            var dir = RemoteDir(name);
            var sshArgs = DockerProbe.PinnedArgs(target.Ip, target.User, "umask 077; mkdir -p " + dir + " && chmod 700 vigie-projets " + dir + " && tar -xf - -C " + dir + " && chmod -R go-rwx " + dir, VmKeys.Options(target.Vm));

            Process Start(string exe, string args, bool input) => Process.Start(new ProcessStartInfo(exe, args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Environment.SystemDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = input
            });

            using var pack = Start(tar, "-c -f - --exclude=./sauvegardes --exclude=./.git --exclude=./node_modules --exclude=./app/node_modules -C \"" + folder + "\" .", false);
            using var ssh = Start(DockerProbe.SshExe, sshArgs, true);
            var err = ssh.StandardError.ReadToEndAsync();
            var packErr = pack.StandardError.ReadToEndAsync();
            using (ct.Register(() =>
            {
                try
                {
                    pack.Kill();
                    ssh.Kill();
                }
                catch (InvalidOperationException) { }
            }))
            {
                try
                {
                    pack.StandardOutput.BaseStream.CopyTo(ssh.StandardInput.BaseStream);
                }
                catch (IOException) { }
                try
                {
                    ssh.StandardInput.Close();
                }
                catch (IOException) { }
                pack.WaitForExit();
                ssh.WaitForExit();
            }
            result.Code = pack.ExitCode != 0 ? pack.ExitCode : ssh.ExitCode;
            result.Err = packErr.Result + err.Result;
            result.Canceled = ct.IsCancellationRequested;
            return result;
        });
    }
}
