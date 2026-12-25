using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.Win32;

namespace Vigie.Core.Code
{
    /// <summary>
    /// Un assistant de code en ligne de commande, connecté par le compte de l'utilisateur (abonnement) et non par une clé d'API.
    /// Vigie ne parle jamais aux services : il lance l'outil officiel dans un terminal, dans le dossier du projet.
    /// </summary>
    public sealed class AiAgent
    {
        public string Id, Name, Vendor, Account, Glyph;
        /// <summary>Noms de commande cherchés dans le PATH (sans extension).</summary>
        public string[] Commands = new string[0];
        /// <summary>Emplacements connus hors PATH (variables d'environnement développées).</summary>
        public string[] KnownPaths = new string[0];
        /// <summary>Installation : paquet npm, ou script PowerShell officiel quand l'outil n'a pas besoin de Node.</summary>
        public string NpmPackage, InstallScript, InstallSource;
        /// <summary>Arguments d'une connexion explicite au compte, si l'outil en a une hors session (codex login).</summary>
        public string LoginArgs;
        /// <summary>Ce qu'il faut faire pour se connecter avec son abonnement, en une phrase.</summary>
        public string LoginHint;
        /// <summary>Variables qui feraient passer l'outil par l'API facturée au lieu du compte : retirées au lancement.</summary>
        public string[] ApiVariables = new string[0];
        /// <summary>Ce qui part chez l'éditeur de l'outil et où régler l'usage de ces données.</summary>
        public string PrivacyHint;
        /// <summary>Variables qui coupent le trafic non essentiel (télémétrie, rapports d'erreurs) quand l'outil en a.</summary>
        public Dictionary<string, string> Quiet = new Dictionary<string, string>();
        /// <summary>Ligne de commande complète d'un assistant ajouté par l'utilisateur (sinon null).</summary>
        public string CustomCommand;

        public bool IsCustom => CustomCommand != null;
        public override string ToString() => Name;
    }

    /// <summary>Assistant ajouté à la main : nom et ligne de commande, gardés dans les réglages.</summary>
    public sealed class CustomAgentData
    {
        public string Name { get; set; }
        public string Command { get; set; }
    }

    public static class AiAgents
    {
        // Marqueurs posés par une session Claude Code parente : hérités, ils feraient refuser le démarrage d'une session imbriquée.
        private static readonly string[] Nested = { "CLAUDECODE", "CLAUDE_CODE_ENTRYPOINT", "CLAUDE_CODE_SSE_PORT" };

        public static readonly IReadOnlyList<AiAgent> Builtin = new[]
        {
            new AiAgent
            {
                Id = "claude", Name = "Claude Code", Vendor = "Anthropic", Account = "Abonnement Claude Pro ou Max", Glyph = "",
                Commands = new[] { "claude" },
                KnownPaths = new[] { @"%USERPROFILE%\.local\bin\claude.exe", @"%APPDATA%\npm\claude.cmd", @"%LOCALAPPDATA%\Microsoft\WinGet\Links\claude.exe" },
                InstallScript = "irm https://claude.ai/install.ps1 | iex", InstallSource = "installateur officiel claude.ai (sans Node.js)",
                LoginHint = "Au premier lancement, choisissez « Claude account with subscription » puis validez dans le navigateur. /login change de compte.",
                ApiVariables = new[] { "ANTHROPIC_API_KEY", "ANTHROPIC_AUTH_TOKEN" },
                PrivacyHint = "Envoyé à Anthropic : vos messages, les fichiers que l'assistant lit et la sortie des commandes qu'il lance. Usage pour l'entraînement : claude.ai › Paramètres › Confidentialité.",
                Quiet = new Dictionary<string, string> { ["CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC"] = "1" }
            },
            new AiAgent
            {
                Id = "codex", Name = "Codex", Vendor = "OpenAI", Account = "Compte ChatGPT Plus, Pro, Business ou Edu", Glyph = "",
                Commands = new[] { "codex" },
                KnownPaths = new[] { @"%APPDATA%\npm\codex.cmd", @"%LOCALAPPDATA%\Microsoft\WinGet\Links\codex.exe", @"%USERPROFILE%\.local\bin\codex.exe" },
                NpmPackage = "@openai/codex",
                LoginArgs = "login",
                LoginHint = "« Se connecter » ouvre le navigateur sur « Sign in with ChatGPT » : l'usage est compté sur votre forfait ChatGPT.",
                ApiVariables = new[] { "OPENAI_API_KEY", "CODEX_API_KEY" },
                PrivacyHint = "Envoyé à OpenAI : vos messages, les fichiers lus et la sortie des commandes. Usage pour l'entraînement : chatgpt.com › Paramètres › Contrôle des données › « Améliorer le modèle pour tous »."
            },
            new AiAgent
            {
                Id = "gemini", Name = "Gemini CLI", Vendor = "Google", Account = "Compte Google, gratuit ou Google AI Pro / Ultra", Glyph = "",
                Commands = new[] { "gemini" },
                KnownPaths = new[] { @"%APPDATA%\npm\gemini.cmd" },
                NpmPackage = "@google/gemini-cli",
                LoginHint = "Au premier lancement, choisissez « Login with Google ». /auth change de mode de connexion.",
                ApiVariables = new[] { "GEMINI_API_KEY", "GOOGLE_API_KEY", "GOOGLE_GENAI_USE_VERTEXAI" },
                PrivacyHint = "Envoyé à Google : vos messages, les fichiers lus et la sortie des commandes. Avec un compte gratuit, Google peut s'en servir pour améliorer ses produits : la commande /privacy affiche l'avis et votre choix."
            },
            new AiAgent
            {
                Id = "copilot", Name = "GitHub Copilot CLI", Vendor = "GitHub", Account = "Abonnement GitHub Copilot", Glyph = "",
                Commands = new[] { "copilot" },
                KnownPaths = new[] { @"%APPDATA%\npm\copilot.cmd" },
                NpmPackage = "@github/copilot",
                LoginHint = "Dans la session, tapez /login et validez le code sur github.com.",
                PrivacyHint = "Envoyé à GitHub (Microsoft) : vos messages, les fichiers lus et la sortie des commandes. Réglages : github.com › Settings › Copilot."
            },
            new AiAgent
            {
                Id = "qwen", Name = "Qwen Code", Vendor = "Alibaba", Account = "Compte Qwen (connexion OAuth gratuite)", Glyph = "",
                Commands = new[] { "qwen" },
                KnownPaths = new[] { @"%APPDATA%\npm\qwen.cmd" },
                NpmPackage = "@qwen-code/qwen-code",
                LoginHint = "Au premier lancement, choisissez « Qwen OAuth ». /auth change de mode de connexion.",
                ApiVariables = new[] { "OPENAI_API_KEY", "OPENAI_BASE_URL", "OPENAI_MODEL" },
                PrivacyHint = "Envoyé à Alibaba Cloud : vos messages, les fichiers lus et la sortie des commandes. Lisez les conditions du service Qwen avant d'ouvrir un projet sensible."
            },
        };

        /// <summary>Assistants fournis puis ceux ajoutés par l'utilisateur.</summary>
        public static List<AiAgent> All()
        {
            var list = Builtin.ToList();
            var i = 0;
            foreach (var c in Settings.Current.CodeAgents ?? new List<CustomAgentData>())
            {
                if (string.IsNullOrWhiteSpace(c?.Name) || string.IsNullOrWhiteSpace(c.Command))
                {
                    continue;
                }
                list.Add(new AiAgent { Id = "custom" + i++, Name = c.Name.Trim(), Vendor = "Personnalisé", Account = "Commande ajoutée à la main", Glyph = "", CustomCommand = c.Command.Trim(), LoginHint = "Commande lancée telle quelle dans le dossier du projet." });
            }
            return list;
        }

        // ---------- Recherche des exécutables ----------

        /// <summary>
        /// PATH à jour : celui de Vigie, complété par ceux de la machine et de l'utilisateur relus dans le registre,
        /// pour qu'un outil installé pendant que Vigie tourne soit trouvé sans relancer Vigie.
        /// </summary>
        public static string FreshPath()
        {
            var parts = new List<string>();
            void Add(string value)
            {
                foreach (var p in (value ?? "").Split(';'))
                {
                    var d = Environment.ExpandEnvironmentVariables(p.Trim().Trim('"'));
                    // Un dossier relatif (« . ») ferait chercher dans le projet ouvert : jamais.
                    if (d.Length == 0 || d.IndexOfAny(Path.GetInvalidPathChars()) >= 0 || !Path.IsPathRooted(d))
                    {
                        continue;
                    }
                    if (!parts.Any(x => x.Equals(d, StringComparison.OrdinalIgnoreCase)))
                    {
                        parts.Add(d);
                    }
                }
            }
            Add(Environment.GetEnvironmentVariable("PATH"));
            try
            {
                Add(Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\Session Manager\Environment", "Path", "") as string);
            }
            catch { }
            try
            {
                Add(Registry.GetValue(@"HKEY_CURRENT_USER\Environment", "Path", "") as string);
            }
            catch { }
            return string.Join(";", parts);
        }

        /// <summary>Chemin absolu de la commande (exe, cmd ou bat), ou null. Jamais le dossier courant ni le projet.</summary>
        public static string Which(string command, string path = null)
        {
            if (string.IsNullOrWhiteSpace(command) || command.IndexOfAny(new[] { '\\', '/', ':', '"' }) >= 0)
            {
                return null;
            }
            foreach (var dir in (path ?? FreshPath()).Split(';'))
            {
                if (dir.Length == 0)
                {
                    continue;
                }
                foreach (var ext in new[] { ".exe", ".cmd", ".bat" })
                {
                    try
                    {
                        var full = Path.Combine(dir, command + ext);
                        if (File.Exists(full))
                        {
                            return full;
                        }
                    }
                    catch (ArgumentException) { }
                }
            }
            return null;
        }

        public static string Locate(AiAgent a)
        {
            if (a.IsCustom)
            {
                return null;
            }
            var path = FreshPath();
            foreach (var c in a.Commands)
            {
                var hit = Which(c, path);
                if (hit != null)
                {
                    return hit;
                }
            }
            return a.KnownPaths.Select(Environment.ExpandEnvironmentVariables).FirstOrDefault(File.Exists);
        }

        public static string Npm() => Which("npm") ?? new[] { @"%ProgramFiles%\nodejs\npm.cmd" }.Select(Environment.ExpandEnvironmentVariables).FirstOrDefault(File.Exists);

        // ---------- Lancement ----------

        /// <summary>Environnement de l'outil : PATH à jour, marqueurs de session imbriquée retirés, clés d'API retirées si demandé.</summary>
        public static Dictionary<string, string> ChildEnv(AiAgent a, bool accountOnly, bool quiet)
        {
            var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["PATH"] = FreshPath() };
            foreach (var n in Nested)
            {
                env[n] = null;
            }
            if (accountOnly)
            {
                foreach (var n in a.ApiVariables)
                {
                    env[n] = null;
                }
            }
            if (quiet)
            {
                foreach (var kv in a.Quiet)
                {
                    env[kv.Key] = kv.Value;
                }
            }
            // Couleurs et largeur : les outils détectent un vrai terminal par ces variables.
            env["TERM"] = "xterm-256color";
            env["COLORTERM"] = "truecolor";
            return env;
        }

        /// <summary>Exécutable et arguments à donner à la pseudo-console. Un .cmd (paquet npm) passe par cmd.exe, sans AutoRun.</summary>
        public static (string exe, string args) Launch(string target, string args)
        {
            var ext = Path.GetExtension(target).ToLowerInvariant();
            if (ext == ".cmd" || ext == ".bat")
            {
                return (Sh.System32("cmd.exe"), "/d /s /c \"\"" + target + "\"" + (string.IsNullOrEmpty(args) ? "" : " " + args) + "\"");
            }
            return (target, args ?? "");
        }

        /// <summary>Ligne de commande d'un assistant personnalisé, interprétée par cmd.exe comme si l'utilisateur la tapait.</summary>
        public static (string exe, string args) LaunchCustom(string line) => (Sh.System32("cmd.exe"), "/d /s /k \"" + line + "\"");

        /// <summary>
        /// Script de désinstallation, choisi d'après l'endroit où l'agent a été trouvé : paquet npm global, ou installateur
        /// officiel de Claude Code. Null quand Vigie ne sait pas le retirer proprement ; <paramref name="summary"/> dit alors pourquoi.
        /// Les réglages et la connexion de l'agent (dossier de configuration dans le profil) ne sont pas touchés.
        /// </summary>
        public static string UninstallScript(AiAgent a, string located, out string summary, out bool appsSettings)
        {
            summary = null;
            appsSettings = false;
            if (a.IsCustom || string.IsNullOrEmpty(located))
            {
                return null;
            }
            string full;
            try
            {
                full = Path.GetFullPath(located);
            }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException)
            {
                summary = "Emplacement illisible : " + located;
                return null;
            }
            string Q(string s) => "'" + s.Replace("'", "''") + "'";
            bool Under(string dir) => full.StartsWith(Environment.ExpandEnvironmentVariables(dir).TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
            var sb = new StringBuilder();
            sb.AppendLine("$ErrorActionPreference = 'Stop'");

            var package = a.NpmPackage ?? (a.Id == "claude" ? "@anthropic-ai/claude-code" : null);
            if (package != null && Under(@"%APPDATA%\npm"))
            {
                var npm = Npm();
                if (npm == null)
                {
                    summary = a.Name + " vient de npm, mais npm est introuvable : impossible de le désinstaller d'ici.";
                    return null;
                }
                sb.AppendLine("& " + Q(npm) + " uninstall -g " + package);
                summary = "npm uninstall -g " + package + "\n(paquet npm global ; vos réglages et votre connexion restent dans votre profil)";
                return sb.ToString();
            }
            if (a.Id == "claude" && full.Equals(Environment.ExpandEnvironmentVariables(@"%USERPROFILE%\.local\bin\claude.exe"), StringComparison.OrdinalIgnoreCase))
            {
                var versions = Environment.ExpandEnvironmentVariables(@"%USERPROFILE%\.local\share\claude");
                sb.AppendLine("Remove-Item -LiteralPath " + Q(full) + " -Force");
                sb.AppendLine("if (Test-Path -LiteralPath " + Q(versions) + ") { Remove-Item -LiteralPath " + Q(versions) + " -Recurse -Force }");
                sb.AppendLine("Write-Host 'Claude Code est désinstallé.'");
                summary = "Suppression de " + full + "\net de " + versions + "\n(installateur officiel ; vos réglages et votre connexion restent dans %USERPROFILE%\\.claude)";
                return sb.ToString();
            }
            if (Under(@"%LOCALAPPDATA%\Microsoft\WinGet") || Under(@"%ProgramFiles%") || Under(@"%ProgramFiles(x86)%"))
            {
                summary = a.Name + " a été installé comme une application (" + full + ") : désinstallez-le depuis Paramètres › Applications.";
                appsSettings = true;
                return null;
            }
            summary = a.Name + " a été installé hors de Vigie (" + full + ") : désinstallez-le avec l'outil qui l'a installé.";
            return null;
        }

        /// <summary>Script d'installation montré tel quel avant d'être lancé : Node.js d'abord s'il manque, puis le paquet.</summary>
        public static string InstallScript(AiAgent a, out string summary)
        {
            var sb = new StringBuilder();
            sb.AppendLine("$ErrorActionPreference = 'Stop'");
            if (a.InstallScript != null)
            {
                summary = a.InstallScript + "\n(" + a.InstallSource + ")";
                sb.AppendLine(a.InstallScript);
            }
            else
            {
                var lines = new List<string>();
                if (Npm() == null)
                {
                    lines.Add("winget install -e --id OpenJS.NodeJS.LTS");
                    sb.AppendLine("winget install -e --id OpenJS.NodeJS.LTS --silent --accept-package-agreements --accept-source-agreements");
                    sb.AppendLine("$env:Path = [Environment]::GetEnvironmentVariable('Path','Machine') + ';' + [Environment]::GetEnvironmentVariable('Path','User')");
                }
                lines.Add("npm install -g " + a.NpmPackage);
                sb.AppendLine("npm install -g " + a.NpmPackage);
                summary = string.Join("\n", lines) + "\n(paquet officiel " + a.Vendor + " sur npmjs.com" + (lines.Count > 1 ? ", Node.js LTS par winget" : "") + ")";
            }
            sb.AppendLine("Write-Host ''");
            sb.AppendLine("Write-Host 'Installation terminée. Fermez cet onglet puis lancez " + a.Name.Replace("'", "''") + ".' -ForegroundColor Green");
            return sb.ToString();
        }

        /// <summary>Mention d'un fichier comprise par les assistants : @chemin relatif au projet, entre guillemets s'il a des espaces.</summary>
        public static string Mention(string root, string file)
        {
            var rel = file;
            if (!string.IsNullOrEmpty(root) && file.StartsWith(root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))
            {
                rel = file.Substring(root.TrimEnd('\\').Length + 1);
            }
            rel = rel.Replace('\\', '/');
            return rel.IndexOf(' ') >= 0 ? "@\"" + rel + "\"" : "@" + rel;
        }
    }
}
