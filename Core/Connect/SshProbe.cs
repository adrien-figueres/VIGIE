using System;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Vigie.Core.Connect
{
    /// <summary>
    /// Demande à un serveur SSH quelles méthodes d'authentification il accepte, sans rien lui envoyer d'autre : ssh tente la
    /// méthode « none », le serveur répond par sa liste. Aucun secret, aucune clé, aucun agent ; la configuration de l'utilisateur
    /// est ignorée (-F NUL) pour qu'aucun ProxyCommand ne s'exécute. L'empreinte n'est pas vérifiée ni retenue : la réponse
    /// est indicative, la vraie connexion la vérifiera.
    /// </summary>
    public static class SshProbe
    {
        public sealed class Result
        {
            /// <summary>Noms OpenSSH : publickey, password, keyboard-interactive, none…</summary>
            public string[] Methods = new string[0];
            public string Error;
        }

        private static readonly Regex Denied = new Regex(@"Permission denied \(([^)]*)\)", RegexOptions.CultureInvariant);

        public static async Task<Result> Methods(string host, int port, string user)
        {
            if (!SshLaunch.Available)
            {
                return new Result { Error = "Client OpenSSH absent de Windows." };
            }
            user = user ?? "";
            if (!ConnCheck.IsHost(host) || !ConnCheck.IsPort(port) || (user.Length > 0 && !ConnCheck.IsUser(user)))
            {
                return new Result { Error = "Renseignez un hôte et un port valides." };
            }
            var args = "-F NUL -T -o BatchMode=yes -o PreferredAuthentications=none -o ConnectTimeout=6"
                + " -o StrictHostKeyChecking=no -o UserKnownHostsFile=NUL -o GlobalKnownHostsFile=NUL -o IdentityAgent=none -o LogLevel=ERROR"
                + " -p " + port + (user.Length > 0 ? " -l " + user : "") + " -- " + host + " exit";
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            var r = await Sh.Run(SshLaunch.Exe, args, null, cts.Token, Encoding.UTF8).ConfigureAwait(false);
            if (r.Canceled)
            {
                return new Result { Error = "Pas de réponse du serveur." };
            }
            if (r.Ok)
            {
                return new Result { Methods = new[] { "none" } };
            }
            var m = Denied.Match(r.Err);
            if (m.Success)
            {
                return new Result { Methods = m.Groups[1].Value.Split(',').Select(x => x.Trim()).Where(x => x.Length > 0).ToArray() };
            }
            return new Result { Error = Explain(r.Err) };
        }

        private static string Explain(string err)
        {
            var e = err ?? "";
            if (e.IndexOf("Could not resolve hostname", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return "Nom d'hôte inconnu.";
            }
            if (e.IndexOf("Connection refused", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return "Connexion refusée : aucun serveur SSH sur ce port.";
            }
            if (e.IndexOf("timed out", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return "Pas de réponse : adresse, port ou pare-feu.";
            }
            if (e.IndexOf("kex_exchange_identification", StringComparison.OrdinalIgnoreCase) >= 0 || e.IndexOf("Connection closed", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return "Le service a coupé la connexion : ce n'est peut-être pas un serveur SSH.";
            }
            var line = e.Split('\n').Select(x => x.Trim()).FirstOrDefault(x => x.Length > 0) ?? "Échec de la détection.";
            return line.Length > 160 ? line.Substring(0, 160) + "…" : line;
        }
    }
}
