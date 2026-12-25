using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Vigie.Core.Connect
{
    public enum AskKind { Secret, Confirm, Text }

    /// <summary>Ce qu'un ssh.exe donné a le droit de recevoir sans question : les secrets de sa session, chacun une seule fois.</summary>
    public sealed class AskContext
    {
        internal readonly string Token = Hex(32);
        public string Title;
        /// <summary>Session principale : une réponse tapée peut y être mémorisée, jamais dans un rebond.</summary>
        public ConnEntry Entry;
        /// <summary>« compte@hôte » → mot de passe. Un rebond n'a jamais celui de la cible : le prompt doit nommer la bonne machine.</summary>
        public readonly Dictionary<string, string> Passwords = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        /// <summary>Chemin de clé tel que ssh l'écrit → phrase secrète.</summary>
        public readonly Dictionary<string, string> Passphrases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        internal readonly HashSet<string> Used = new HashSet<string>();
        /// <summary>
        /// Chemin de clé → identité stable (la session). Une clé importée est écrite dans un fichier neuf à chaque connexion :
        /// sans cette identité, la phrase tapée pour le terminal ne retrouverait pas la clé de l'arborescence.
        /// </summary>
        public readonly Dictionary<string, string> KeyIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        // Réponses tapées par l'utilisateur, en mémoire seulement, rangées comme les secrets du coffre.
        private readonly Dictionary<string, string> _typedPasswords = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _typedPassphrases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Retient un secret tapé s'il répond à une question reconnue : phrase secrète d'une clé, ou mot de passe d'un compte@hôte.
        /// Un code à usage unique ou un PIN n'est jamais retenu.
        /// </summary>
        internal void Typed(string prompt, string answer)
        {
            const string key = "Enter passphrase for key '";
            string name;
            lock (Used)
            {
                if (prompt.StartsWith(key, StringComparison.OrdinalIgnoreCase) && (name = Between(prompt, key.Length, '\'')) != null)
                {
                    _typedPassphrases[KeyIds.TryGetValue(name, out var id) ? id : name] = answer;
                }
                else if ((name = Account(prompt)) != null)
                {
                    _typedPasswords[name] = answer;
                }
            }
        }

        /// <summary>
        /// Une autre connexion de la même session (l'arborescence à côté du terminal) reprend ce que l'utilisateur vient de taper,
        /// avec les mêmes règles : ancrage sur la question exacte, une seule fois.
        /// </summary>
        public void Inherit(AskContext from)
        {
            if (from == null)
            {
                return;
            }
            lock (from.Used)
            {
                foreach (var kv in from._typedPassphrases)
                {
                    Passphrases[kv.Key] = kv.Value;
                    foreach (var k in KeyIds.Where(k => k.Value == kv.Key))
                    {
                        Passphrases[k.Key] = kv.Value;
                    }
                }
                foreach (var kv in from._typedPasswords)
                {
                    Passwords[kv.Key] = kv.Value;
                }
            }
        }

        /// <summary>Fin de session : plus aucun secret en mémoire pour ce contexte.</summary>
        internal void Forget()
        {
            lock (Used)
            {
                _typedPassphrases.Clear();
                _typedPasswords.Clear();
                Passphrases.Clear();
                Passwords.Clear();
            }
        }

        // « compte@hôte's password: » ou « (compte@hôte) Password: » : seule la partie écrite par ssh désigne le compte.
        private static string Account(string prompt)
        {
            var at = prompt.IndexOf("'s password", StringComparison.OrdinalIgnoreCase);
            if (at > 0)
            {
                return IsAccount(prompt.Substring(0, at)) ? prompt.Substring(0, at) : null;
            }
            if (!prompt.StartsWith("(", StringComparison.Ordinal))
            {
                return null;
            }
            var name = Between(prompt, 1, ')');
            if (!IsAccount(name))
            {
                return null;
            }
            var rest = prompt.Substring(name.Length + 2).TrimStart();
            return rest.StartsWith("password", StringComparison.OrdinalIgnoreCase) ? name : null;
        }

        private static bool IsAccount(string s) => s != null && s.IndexOf('@') > 0 && s.IndexOf(' ') < 0;

        private static string Between(string s, int from, char end)
        {
            var i = s.IndexOf(end, from);
            return i > from ? s.Substring(from, i - from) : null;
        }

        private static string Hex(int bytes)
        {
            var b = new byte[bytes];
            using (var rng = RandomNumberGenerator.Create())
            {
                rng.GetBytes(b);
            }
            return string.Concat(b.Select(x => x.ToString("x2")));
        }
    }

    /// <summary>
    /// Relais SSH_ASKPASS. ssh.exe lance Vigie.exe avec la question en argument ; ce second Vigie la transmet par un tube nommé
    /// au Vigie principal, qui répond d'après le coffre ou en demandant à l'utilisateur. Rien ne passe par la ligne de commande,
    /// visible de tout processus, ni par un fichier.
    /// Le tube n'accepte que le compte courant et jamais le réseau ; un jeton aléatoire par session désigne le contexte,
    /// et un jeton inconnu ou retiré ne reçoit rien.
    /// </summary>
    public static class AskPass
    {
        public const string EnvPipe = "VIGIE_ASKPASS";
        private const int MaxPrompt = 2048, MaxAnswer = 8192;
        private static readonly string PipeName = "vigie-askpass-" + Guid.NewGuid().ToString("N");
        private static readonly ConcurrentDictionary<string, AskContext> Contexts = new ConcurrentDictionary<string, AskContext>();
        private static int _started;

        /// <summary>Question posée à l'utilisateur, sur le fil UI : (contexte, type, question) → réponse, ou null pour refuser.</summary>
        public static Func<AskContext, AskKind, string, Task<string>> UserSink;

        /// <summary>Variables d'environnement d'un ssh.exe rattaché à ce contexte.</summary>
        public static Dictionary<string, string> Environment(AskContext ctx)
        {
            Start();
            Contexts[ctx.Token] = ctx;
            return new Dictionary<string, string>
            {
                ["SSH_ASKPASS"] = System.Reflection.Assembly.GetEntryAssembly().Location,
                ["SSH_ASKPASS_REQUIRE"] = "force",
                ["DISPLAY"] = System.Environment.GetEnvironmentVariable("DISPLAY") ?? "localhost:0.0",
                [EnvPipe] = PipeName + "|" + ctx.Token,
            };
        }

        /// <summary>À la fin de la session : un ssh.exe retardataire, ou qui aurait copié le jeton, ne reçoit plus rien.</summary>
        public static void Revoke(AskContext ctx)
        {
            if (ctx != null)
            {
                Contexts.TryRemove(ctx.Token, out _);
            }
        }

        private static void Start()
        {
            if (Interlocked.Exchange(ref _started, 1) != 0)
            {
                return;
            }
            var t = new Thread(Serve) { IsBackground = true, Name = "askpass" };
            t.Start();
        }

        private static PipeSecurity Security()
        {
            var ps = new PipeSecurity();
            using var me = WindowsIdentity.GetCurrent();
            ps.SetAccessRuleProtection(true, false);
            ps.AddAccessRule(new PipeAccessRule(me.User, PipeAccessRights.ReadWrite | PipeAccessRights.CreateNewInstance, AccessControlType.Allow));
            // Un tube nommé s'ouvre aussi depuis le réseau : refus explicite, qui l'emporte sur toute autorisation.
            ps.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
            return ps;
        }

        private static void Serve()
        {
            var security = Security();
            while (true)
            {
                NamedPipeServerStream pipe;
                try
                {
                    pipe = new NamedPipeServerStream(PipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                        PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 4096, 4096, security);
                    pipe.WaitForConnection();
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    Journal.Note("Relais des mots de passe SSH arrêté", ex.Message, JournalLevel.Error);
                    return;
                }
                _ = Task.Run(() => Handle(pipe));
            }
        }

        private static async Task Handle(NamedPipeServerStream pipe)
        {
            using (pipe)
            {
                try
                {
                    var token = ReadString(pipe, 128);
                    var prompt = ReadString(pipe, MaxPrompt);
                    if (token == null || prompt == null || !Contexts.TryGetValue(token, out var ctx))
                    {
                        WriteAnswer(pipe, null);
                        return;
                    }
                    WriteAnswer(pipe, await Answer(ctx, prompt).ConfigureAwait(false));
                }
                catch (Exception ex) when (ex is IOException || ex is ObjectDisposedException || ex is InvalidOperationException) { }
            }
        }

        private static async Task<string> Answer(AskContext ctx, string prompt)
        {
            var clean = new string(prompt.Where(c => c >= 0x20 || c == '\n').ToArray()).Trim();
            var kind = Classify(clean);
            if (kind == AskKind.Secret)
            {
                var stored = Stored(ctx, clean);
                if (stored != null)
                {
                    return stored;
                }
            }
            var sink = UserSink;
            if (sink == null)
            {
                return null;
            }
            var d = System.Windows.Application.Current?.Dispatcher;
            if (d == null)
            {
                return null;
            }
            var task = await d.InvokeAsync(() => sink(ctx, kind, clean));
            var answer = await task.ConfigureAwait(false);
            if (kind == AskKind.Secret && !string.IsNullOrEmpty(answer))
            {
                ctx.Typed(clean, answer);
            }
            return answer;
        }

        internal static AskKind Classify(string prompt)
        {
            var p = prompt.ToLowerInvariant();
            if (p.Contains("(yes/no") || p.Contains("continue connecting"))
            {
                return AskKind.Confirm;
            }
            if (p.Contains("password") || p.Contains("passphrase") || p.Contains("pin for") || p.Contains("verification code") || p.Contains("mot de passe"))
            {
                return AskKind.Secret;
            }
            return AskKind.Text;
        }

        /// <summary>
        /// Secret du coffre, s'il désigne exactement ce que demande ssh : « compte@hôte's password » ou « (compte@hôte) Password »
        /// pour un mot de passe, « passphrase for key 'chemin' » pour une clé. Une seule fois chacun : un mot de passe refusé
        /// n'est pas resoumis en boucle jusqu'au blocage du compte, la question suivante va à l'utilisateur.
        /// </summary>
        private static string Stored(AskContext ctx, string prompt)
        {
            lock (ctx.Used)
            {
                foreach (var kv in ctx.Passphrases)
                {
                    // Question locale de ssh, jamais précédée d'un « (compte@hôte) » de serveur : sinon un serveur pourrait l'imiter.
                    if (!prompt.StartsWith("Enter passphrase for key '" + kv.Key + "'", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    return ctx.Used.Add("k:" + kv.Key) ? kv.Value : null;
                }
                // Ancré au début : ssh écrit « compte@hôte » en tête, le serveur ne contrôle que la suite. Un rebond hostile qui
                // glisserait « x@cible) » dans sa propre question ne recevrait donc pas le mot de passe de la cible.
                foreach (var kv in ctx.Passwords)
                {
                    if (!prompt.StartsWith(kv.Key + "'s password", StringComparison.OrdinalIgnoreCase)
                        && !prompt.StartsWith("(" + kv.Key + ")", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    return ctx.Used.Add("p:" + kv.Key) ? kv.Value : null;
                }
            }
            return null;
        }

        // ---------- Protocole du tube : longueur sur 4 octets puis UTF-8 ----------

        private static string ReadString(Stream s, int max)
        {
            var len = new byte[4];
            if (!ReadAll(s, len))
            {
                return null;
            }
            var n = BitConverter.ToInt32(len, 0);
            if (n < 0 || n > max * 4)
            {
                return null;
            }
            var b = new byte[n];
            return ReadAll(s, b) ? Encoding.UTF8.GetString(b) : null;
        }

        private static bool ReadAll(Stream s, byte[] b)
        {
            var at = 0;
            while (at < b.Length)
            {
                var n = s.Read(b, at, b.Length - at);
                if (n <= 0)
                {
                    return false;
                }
                at += n;
            }
            return true;
        }

        private static void WriteString(Stream s, string text)
        {
            var b = Encoding.UTF8.GetBytes(text);
            s.Write(BitConverter.GetBytes(b.Length), 0, 4);
            s.Write(b, 0, b.Length);
            Array.Clear(b, 0, b.Length);
        }

        private static void WriteAnswer(Stream s, string answer)
        {
            s.WriteByte((byte)(answer == null ? 0 : 1));
            if (answer != null)
            {
                WriteString(s, answer);
            }
            s.Flush();
        }

        // ---------- Côté ssh.exe : Vigie.exe lancé comme SSH_ASKPASS ----------

        /// <summary>Vrai si ce processus a été lancé par ssh.exe pour une question. Vérifié avant toute initialisation de Vigie.</summary>
        public static bool IsClientCall => !string.IsNullOrEmpty(System.Environment.GetEnvironmentVariable(EnvPipe));

        /// <summary>Transmet la question, écrit la réponse sur la sortie standard. Code 0 si répondu, 1 sinon (ssh abandonne).</summary>
        public static int RunClient(string[] args)
        {
            var spec = System.Environment.GetEnvironmentVariable(EnvPipe) ?? "";
            var bar = spec.IndexOf('|');
            if (bar <= 0)
            {
                return 1;
            }
            var name = spec.Substring(0, bar);
            var token = spec.Substring(bar + 1);
            if (!name.StartsWith("vigie-askpass-", StringComparison.Ordinal) || name.Length > 64 || token.Length != 64)
            {
                return 1;
            }
            var prompt = string.Join(" ", args ?? new string[0]);
            if (prompt.Length > MaxPrompt)
            {
                prompt = prompt.Substring(0, MaxPrompt);
            }
            try
            {
                using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.None, TokenImpersonationLevel.Identification);
                // L'utilisateur peut mettre du temps à répondre : ssh attend, le relais aussi.
                pipe.Connect(5000);
                WriteString(pipe, token);
                WriteString(pipe, prompt);
                pipe.Flush();
                var ok = pipe.ReadByte();
                if (ok != 1)
                {
                    return 1;
                }
                var answer = ReadString(pipe, MaxAnswer);
                if (answer == null)
                {
                    return 1;
                }
                using var stdout = Console.OpenStandardOutput();
                var bytes = Encoding.UTF8.GetBytes(answer + "\n");
                stdout.Write(bytes, 0, bytes.Length);
                stdout.Flush();
                Array.Clear(bytes, 0, bytes.Length);
                return 0;
            }
            catch (Exception ex) when (ex is IOException || ex is TimeoutException || ex is UnauthorizedAccessException)
            {
                return 1;
            }
        }
    }
}
