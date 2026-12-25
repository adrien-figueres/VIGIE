using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Vigie.Core.Virt;

namespace Vigie.Core.Connect
{
    /// <summary>
    /// Sessions confiées à un programme externe : mstsc, une visionneuse VNC, un serveur X, le navigateur.
    /// Aucun secret ne passe sur une ligne de commande, lisible par tout processus du poste : il voyage dans un fichier
    /// du dossier scellé de Vigie, effacé quelques secondes après le lancement.
    /// </summary>
    public static class ExternalLaunch
    {
        private const int ForgetAfterMs = 15000;

        /// <summary>
        /// Précision sur le dernier lancement réussi (mot de passe non prérempli, par exemple), ou null.
        /// À lire sur le fil UI juste après l'appel, pour un Toast d'information.
        /// </summary>
        public static string LastNote { get; private set; }

        private static string RunFolder => Path.Combine(Settings.DataDir, "connexions", "run");

        // ---------- RDP ----------

        public static async Task<string> Rdp(ConnEntry e, string host, int port, bool tunneled)
        {
            LastNote = null;
            if (!ConnCheck.IsHost(host) || !ConnCheck.IsPort(port))
            {
                return "Hôte ou port refusé.";
            }
            var user = e.User;
            var domain = e.Opt("domain");
            if (user.Length > 0 && !ConnCheck.IsUser(user))
            {
                return "Compte refusé.";
            }
            if (domain.Length > 0 && !ConnCheck.IsDomain(domain))
            {
                return "Domaine refusé.";
            }
            var gateway = e.Opt("gateway");
            if (gateway.Length > 0 && !ConnCheck.IsHost(gateway))
            {
                return "Passerelle refusée : nom DNS ou adresse IP.";
            }
            var mstsc = Sh.System32("mstsc.exe");
            if (!File.Exists(mstsc))
            {
                return "Client Bureau à distance absent de Windows.";
            }

            var screen = e.Opt("screen", "window");
            var width = e.Int("width", 1600);
            var height = e.Int("height", 900);
            var password = e.Secret(ConnKeys.Password);
            var address = Authority(host, port);

            if (!Settings.Writable)
            {
                // Sans dossier scellé, pas de fichier : la ligne de commande ne porte que des réglages, jamais le mot de passe.
                var args = "/v:" + address + (screen == "full" ? " /f" : screen == "multi" ? " /multimon" : " /w:" + width + " /h:" + height)
                    + (e.Flag("admin") ? " /admin" : "");
                if (password != null)
                {
                    LastNote = "Mode Fantôme ou dossier en lecture seule : mstsc demandera le mot de passe.";
                }
                return Start(mstsc, args);
            }

            var sb = new StringBuilder();
            void Line(string s) => sb.Append(s).Append("\r\n");
            Line("full address:s:" + address);
            if (user.Length > 0)
            {
                Line("username:s:" + (domain.Length > 0 ? domain + "\\" + user : user));
            }
            Line("screen mode id:i:" + (screen == "window" ? 1 : 2));
            Line("use multimon:i:" + (screen == "multi" ? 1 : 0));
            Line("desktopwidth:i:" + width);
            Line("desktopheight:i:" + height);
            Line("smart sizing:i:1");
            if (gateway.Length > 0)
            {
                Line("gatewayhostname:s:" + gateway);
                Line("gatewayusagemethod:i:1");
                Line("gatewayprofileusagemethod:i:1");
            }
            else
            {
                Line("gatewayusagemethod:i:0");
            }
            Line("redirectclipboard:i:" + (e.Flag("clipboard") ? 1 : 0));
            Line("drivestoredirect:s:" + (e.Flag("drives") ? "*" : ""));
            Line("redirectprinters:i:" + (e.Flag("printers") ? 1 : 0));
            Line("redirectsmartcards:i:0");
            Line("redirectcomports:i:0");
            Line("redirectposdevices:i:0");
            var audio = e.Opt("audio", "local");
            Line("audiomode:i:" + (audio == "remote" ? 1 : audio == "none" ? 2 : 0));
            Line("enablecredsspsupport:i:" + (e.Flag("nla") ? 1 : 0));
            // Niveau 2 même sans NLA : un serveur dont l'identité n'est pas prouvée déclenche un avertissement, jamais une connexion muette.
            // À travers un tunnel, le certificat ne porte pas le nom 127.0.0.1 : l'avertissement attendu est alors celui du nom.
            Line("authentication level:i:2");
            if (password != null)
            {
                byte[] plain = null;
                try
                {
                    plain = Encoding.Unicode.GetBytes(password);
                    // mstsc relit ce bloc DPAPI pour le même compte Windows : il ne vaut rien ailleurs.
                    var blob = ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser);
                    Line("password 51:b:" + string.Concat(blob.Select(b => b.ToString("X2"))));
                    Line("prompt for credentials:i:0");
                }
                catch (CryptographicException)
                {
                    LastNote = "Le mot de passe n'a pas pu être chiffré : mstsc le demandera.";
                }
                finally
                {
                    if (plain != null)
                    {
                        Array.Clear(plain, 0, plain.Length);
                    }
                }
            }

            string file;
            try
            {
                file = await WriteSealed(".rdp", Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes(sb.ToString())).ToArray());
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidOperationException)
            {
                Journal.Note("Fichier RDP impossible à écrire", ex.Message, JournalLevel.Error);
                return "Le fichier de connexion n'a pas pu être écrit, voir la Boîte noire.";
            }
            if (!tunneled && !e.Flag("nla") && LastNote == null)
            {
                LastNote = "NLA désactivée : l'écran d'ouverture de session est exposé avant toute identification.";
            }
            var error = Start(mstsc, "\"" + file + "\"" + (e.Flag("admin") ? " /admin" : ""));
            ForgetLater(file);
            return error;
        }

        // ---------- VNC ----------

        private enum VncViewer { Tiger, Tight, Real, Ultra }

        public static string FindVncViewer() => FindVnc()?.Path;

        private static (string Path, VncViewer Kind)? FindVnc()
        {
            foreach (var root in ProgramRoots())
            {
                foreach (var (rel, kind) in new[]
                {
                    (@"TigerVNC\vncviewer.exe", VncViewer.Tiger),
                    (@"TightVNC\tvnviewer.exe", VncViewer.Tight),
                    (@"RealVNC\VNC Viewer\vncviewer.exe", VncViewer.Real),
                    (@"uvnc bvba\UltraVNC\vncviewer.exe", VncViewer.Ultra),
                    (@"UltraVNC\vncviewer.exe", VncViewer.Ultra),
                })
                {
                    var p = Path.Combine(root, rel);
                    if (File.Exists(p))
                    {
                        return (p, kind);
                    }
                }
            }
            return null;
        }

        private static VncViewer KindOf(string exe)
        {
            var name = Path.GetFileName(exe).ToLowerInvariant();
            if (name == "tvnviewer.exe")
            {
                return VncViewer.Tight;
            }
            if (exe.IndexOf("RealVNC", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return VncViewer.Real;
            }
            if (exe.IndexOf("UltraVNC", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return VncViewer.Ultra;
            }
            return VncViewer.Tiger;
        }

        public static async Task<string> Vnc(ConnEntry e, string host, int port, bool tunneled)
        {
            LastNote = null;
            if (!ConnCheck.IsHost(host) || !ConnCheck.IsPort(port))
            {
                return "Hôte ou port refusé.";
            }
            (string Path, VncViewer Kind)? viewer;
            var chosen = e.Opt("viewer");
            if (chosen.Length > 0)
            {
                if (!IsExe(chosen))
                {
                    return "Visionneuse refusée : chemin absolu d'un .exe existant.";
                }
                viewer = (chosen, KindOf(chosen));
            }
            else
            {
                viewer = FindVnc();
            }
            if (viewer == null)
            {
                return "Aucune visionneuse VNC trouvée. Installez TigerVNC, ou indiquez la visionneuse dans la session.";
            }

            var (exe, kind) = viewer.Value;
            // host::port désigne un port TCP, et non un numéro d'écran, chez les quatre visionneuses.
            var target = (host.IndexOf(':') >= 0 ? "[" + host + "]" : host) + "::" + port;
            var viewOnly = e.Flag("viewonly");
            var password = e.Secret(ConnKeys.Password);
            string args, file = null;
            switch (kind)
            {
                case VncViewer.Tight:
                    args = target + (viewOnly ? " -viewonly=yes" : "");
                    break;
                case VncViewer.Real:
                    args = target + (viewOnly ? " -ViewOnly=1" : "");
                    break;
                case VncViewer.Ultra:
                    args = target + (viewOnly ? " /viewonly" : "");
                    break;
                default:
                    args = (viewOnly ? "-ViewOnly " : "") + target;
                    break;
            }

            if (password != null)
            {
                if (kind == VncViewer.Tiger && Settings.Writable)
                {
                    try
                    {
                        file = await WriteSealed(".vnc", VncObfuscate(password));
                    }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidOperationException || ex is CryptographicException)
                    {
                        Journal.Note("Mot de passe VNC impossible à préparer", ex.Message, JournalLevel.Error);
                    }
                    if (file != null)
                    {
                        args = "-passwd \"" + file + "\" " + args;
                    }
                }
                if (file == null)
                {
                    LastNote = "La visionneuse demandera le mot de passe : Vigie ne le passe jamais en ligne de commande.";
                }
            }
            if (!tunneled && LastNote == null)
            {
                LastNote = "VNC ne chiffre pas le trafic : préférez un tunnel SSH.";
            }

            var error = Start(exe, args);
            if (file != null)
            {
                ForgetLater(file);
            }
            return error;
        }

        /// <summary>
        /// Format historique des fichiers de mot de passe VNC : DES-ECB à clé fixe, connue de tous. C'est un masquage, pas un chiffrement,
        /// d'où la durée de vie de quelques secondes du fichier et son dossier réservé au compte.
        /// </summary>
        private static byte[] VncObfuscate(string password)
        {
            var key = new byte[] { 23, 82, 107, 6, 35, 78, 88, 7 }.Select(Reverse).ToArray();
            var plain = new byte[8];
            var raw = Encoding.ASCII.GetBytes(password);
            Array.Copy(raw, plain, Math.Min(8, raw.Length));
            Array.Clear(raw, 0, raw.Length);
            try
            {
                using var des = new DESCryptoServiceProvider { Mode = CipherMode.ECB, Padding = PaddingMode.None };
                using var enc = des.CreateEncryptor(key, null);
                return enc.TransformFinalBlock(plain, 0, 8);
            }
            finally
            {
                Array.Clear(plain, 0, plain.Length);
            }
        }

        private static byte Reverse(byte b)
        {
            byte r = 0;
            for (var i = 0; i < 8; i++)
            {
                r = (byte)((r << 1) | (b & 1));
                b >>= 1;
            }
            return r;
        }

        // ---------- XDMCP ----------

        public static string FindXServer()
        {
            foreach (var root in ProgramRoots())
            {
                foreach (var rel in new[] { @"VcXsrv\vcxsrv.exe", @"Xming\Xming.exe" })
                {
                    var p = Path.Combine(root, rel);
                    if (File.Exists(p))
                    {
                        return p;
                    }
                }
            }
            return null;
        }

        public static Task<string> Xdmcp(ConnEntry e)
        {
            LastNote = null;
            var mode = e.Opt("mode", "query");
            var host = e.Host;
            if (mode != "broadcast" && !ConnCheck.IsHost(host))
            {
                return Task.FromResult("Hôte refusé : nom DNS ou adresse IP.");
            }
            if (mode != "query" && mode != "indirect" && mode != "broadcast")
            {
                return Task.FromResult("Mode XDMCP inconnu.");
            }
            var display = e.Int("display", 1);
            if (display < 0 || display > 63)
            {
                return Task.FromResult("Écran X entre 0 et 63.");
            }
            var port = e.Port;
            if (!ConnCheck.IsPort(port))
            {
                return Task.FromResult("Port refusé.");
            }

            var chosen = e.Opt("xserver");
            string exe;
            if (chosen.Length > 0)
            {
                if (!IsExe(chosen))
                {
                    return Task.FromResult("Serveur X refusé : chemin absolu d'un .exe existant.");
                }
                exe = chosen;
            }
            else
            {
                exe = FindXServer();
            }
            if (exe == null)
            {
                return Task.FromResult("Aucun serveur X trouvé. Installez VcXsrv, ou indiquez le serveur X dans la session.");
            }

            var args = ":" + display + (mode == "broadcast" ? " -broadcast" : " -" + mode + " " + host) + (port != 177 ? " -port " + port : "");
            LastNote = "XDMCP circule en clair, en UDP : à réserver à un réseau de confiance.";
            return Task.FromResult(Start(exe, args));
        }

        // ---------- Navigateur ----------

        /// <param name="overrideHostPort">« hôte:port » local d'un tunnel, qui remplace l'autorité de l'adresse ; null sinon.</param>
        public static Task<string> Browser(ConnEntry e, string overrideHostPort)
        {
            LastNote = null;
            if (!Uri.TryCreate(e.Opt("url").Trim(), UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                return Task.FromResult("Adresse refusée : http:// ou https:// seulement.");
            }
            if (!string.IsNullOrEmpty(overrideHostPort))
            {
                var cut = overrideHostPort.LastIndexOf(':');
                if (cut <= 0 || !int.TryParse(overrideHostPort.Substring(cut + 1), out var p) || !ConnCheck.IsPort(p))
                {
                    return Task.FromResult("Tunnel refusé.");
                }
                var h = overrideHostPort.Substring(0, cut).Trim('[', ']');
                if (!ConnCheck.IsHost(h))
                {
                    return Task.FromResult("Tunnel refusé.");
                }
                uri = new UriBuilder(uri) { Host = h, Port = p }.Uri;
            }
            else if (uri.Scheme == Uri.UriSchemeHttp)
            {
                LastNote = "Adresse en http:// : ce qui est saisi sur la page circule en clair.";
            }

            // Revérifiée après reconstruction : seule une URI http(s) part vers ShellExecute, jamais un chemin ni un autre protocole.
            if (!uri.IsAbsoluteUri || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) || uri.IsFile || uri.IsUnc)
            {
                return Task.FromResult("Adresse refusée.");
            }
            try
            {
                Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true })?.Dispose();
                return Task.FromResult<string>(null);
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception || ex is InvalidOperationException)
            {
                Journal.Note("Navigateur impossible à ouvrir", ex.Message, JournalLevel.Error);
                return Task.FromResult("Le navigateur n'a pas pu s'ouvrir.");
            }
        }

        // ---------- Commun ----------

        /// <summary>Efface les fichiers d'un lancement que Vigie, fermée trop tôt, n'a pas pu retirer.</summary>
        public static void CleanLeftovers()
        {
            try
            {
                if (!Directory.Exists(RunFolder))
                {
                    return;
                }
                foreach (var f in Directory.GetFiles(RunFolder))
                {
                    TryDelete(f);
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
        }

        private static async Task<string> WriteSealed(string extension, byte[] content)
        {
            CleanLeftovers();
            Directory.CreateDirectory(RunFolder);
            Directory.SetAccessControl(RunFolder, VmKeys.SealedFolder());
            var file = Path.Combine(RunFolder, Guid.NewGuid().ToString("N") + extension);
            try
            {
                // Le droit d'accès est posé à la création : le fichier n'est jamais lisible par un autre compte, même un instant.
                using var fs = new FileStream(file, FileMode.CreateNew, FileSystemRights.Write, FileShare.None, 4096, FileOptions.None, VmKeys.SealedFile());
                await fs.WriteAsync(content, 0, content.Length);
            }
            finally
            {
                Array.Clear(content, 0, content.Length);
            }
            return file;
        }

        private static void ForgetLater(string file) => _ = Task.Delay(ForgetAfterMs).ContinueWith(_ => TryDelete(file), TaskScheduler.Default);

        private static void TryDelete(string file)
        {
            try
            {
                File.Delete(file);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
        }

        private static string Start(string exe, string args)
        {
            try
            {
                Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = false, WorkingDirectory = Environment.SystemDirectory })?.Dispose();
                return null;
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception || ex is InvalidOperationException || ex is IOException)
            {
                Journal.Note("Lancement impossible : " + Path.GetFileName(exe), ex.Message, JournalLevel.Error);
                return "Le programme n'a pas pu démarrer, voir la Boîte noire.";
            }
        }

        private static string Authority(string host, int port) =>
            (IPAddress.TryParse(host, out var ip) && ip.AddressFamily == AddressFamily.InterNetworkV6 ? "[" + host + "]" : host) + ":" + port;

        private static bool IsExe(string path) =>
            path.IndexOf('"') < 0 && Path.IsPathRooted(path) && !path.StartsWith(@"\\", StringComparison.Ordinal)
            && path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(path);

        private static string[] ProgramRoots() => new[]
        {
            Environment.GetEnvironmentVariable("ProgramW6432"),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
        }.Where(d => !string.IsNullOrEmpty(d)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }
}
