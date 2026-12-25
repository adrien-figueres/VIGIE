using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Vigie.Core.Sched
{
    public enum TplFieldKind { Folder, File, Text, Url, Choice }

    public sealed class TplField
    {
        public string Key, Label, Help, Default = "";
        public TplFieldKind Kind;
        public string[] Choices, Values;    // Choice : libellés montrés, valeurs gardées
        public string Filter;               // File : filtre de la boîte de dialogue
    }

    /// <summary>Ce qu'un modèle produit à partir des champs remplis.</summary>
    public sealed class TplResult
    {
        public ActSpec Action;
        public string Error;
        /// <summary>Fichier réellement exécuté quand le programme n'est qu'un interpréteur (script) : contrôlé comme lui.</summary>
        public string Payload;
        public static TplResult Fail(string e) => new TplResult { Error = e };
    }

    public sealed class SchedTemplate
    {
        public string Id, Group, Title, Desc, Glyph, Warning;
        public string Job;                                  // travail Vigie, sinon null
        public RunAs RunAs = RunAs.User;
        public TplField[] Fields = new TplField[0];
        public Func<TrigSpec> Trigger;
        public Func<IDictionary<string, string>, TplResult> Build;
        public Action<TaskSpec> Tune;
        public Risk Risk = Risk.Safe;
        /// <summary>Message à confirmer en rouge avant d'enregistrer, selon les champs remplis ; null si rien à craindre.</summary>
        public Func<IDictionary<string, string>, string> Confirm;

        public bool NeedsAdmin => RunAs != RunAs.User;

        public TaskSpec NewSpec()
        {
            var first = Desc.IndexOf(". ", StringComparison.Ordinal);
            var t = new TaskSpec { Name = Title, Description = (first > 0 ? Desc.Substring(0, first + 1) : Desc) + " Créée par Vigie.", RunAs = RunAs };
            t.Triggers.Add(Trigger());
            Tune?.Invoke(t);
            return t;
        }

        public Dictionary<string, string> Defaults() => Fields.ToDictionary(f => f.Key, f => f.Default);
    }

    /// <summary>
    /// Tâches préconfigurées. Un champ saisi n'entre jamais tel quel dans une commande : chemins contrôlés puis mis entre guillemets,
    /// textes passés à PowerShell entre apostrophes doublées, et script PowerShell transmis encodé (-EncodedCommand).
    /// </summary>
    public static class SchedTemplates
    {
        private static string Sys(string exe) => @"%SystemRoot%\System32\" + exe;
        private const string PowerShell = @"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe";

        public static ActSpec Ps(string script) => new ActSpec
        {
            Program = PowerShell,
            Args = "-NoProfile -NonInteractive -WindowStyle Hidden -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes(script))
        };

        /// <summary>Chaîne PowerShell littérale. Les apostrophes typographiques valent aussi délimiteur pour PowerShell : elles sont doublées comme l'apostrophe droite.</summary>
        public static string PsQuote(string s)
        {
            var b = new StringBuilder("'");
            foreach (var c in s)
            {
                if (c == '\'' || c == '‘' || c == '’' || c == '‚' || c == '‛')
                {
                    b.Append(c);
                }
                b.Append(c);
            }
            return b.Append('\'').ToString();
        }

        /// <summary>Lit le script encodé d'une action PowerShell, pour l'afficher. Null si l'action n'en est pas une.</summary>
        public static string DecodePs(ActSpec a)
        {
            var i = a.Args.IndexOf("-EncodedCommand ", StringComparison.OrdinalIgnoreCase);
            if (i < 0)
            {
                return null;
            }
            try
            {
                return Encoding.Unicode.GetString(Convert.FromBase64String(a.Args.Substring(i + 16).Trim().Split(' ')[0]));
            }
            catch (FormatException)
            {
                return null;
            }
        }

        private static DateTime At(int h, int m = 0)
        {
            var d = DateTime.Today.AddHours(h).AddMinutes(m);
            return d <= DateTime.Now ? d.AddDays(1) : d;
        }

        private static Func<TrigSpec> Daily(int h, int m = 0) => () => new TrigSpec { Kind = TrigKind.Daily, Start = At(h, m) };
        private static Func<TrigSpec> Weekly(int h, params DayOfWeek[] days) => () => new TrigSpec { Kind = TrigKind.Weekly, Start = At(h), Days = days.Aggregate(0, (a, d) => a | 1 << (int)d) };
        private static Func<TrigSpec> Monthly(int day, int h) => () => new TrigSpec { Kind = TrigKind.Monthly, Start = At(h), MonthDays = 1 << (day - 1) };
        private static Func<TrigSpec> Once() => () => new TrigSpec { Kind = TrigKind.Once, Start = DateTime.Today.AddHours(DateTime.Now.Hour + 1) };

        // Une action d'alimentation manquée ne doit jamais se rattraper au réveil ou au démarrage suivant : le PC s'éteindrait aussitôt allumé.
        private static void PowerAction(TaskSpec t)
        {
            t.StartWhenAvailable = false;
            t.AcOnly = false;
            t.StopOnBattery = false;
            t.TimeLimit = TimeSpan.FromHours(1);
        }
        private static void Maintenance(TaskSpec t)
        {
            t.StartWhenAvailable = true;
            t.AcOnly = false;
            t.StopOnBattery = false;
        }

        private static readonly TplField Warn = new TplField
        {
            Key = "delay", Label = "Prévenir avant", Kind = TplFieldKind.Choice, Default = "300",
            Choices = new[] { "1 minute", "5 minutes", "10 minutes", "Sans délai" }, Values = new[] { "60", "300", "600", "0" },
            Help = "Windows affiche un avertissement ; « shutdown /a » dans une invite de commandes annule l'arrêt pendant ce délai."
        };

        private static TplResult Shutdown(string mode, IDictionary<string, string> v, string verb)
        {
            var d = int.TryParse(v.TryGetValue("delay", out var s) ? s : "300", out var n) && n >= 0 && n <= 600 ? n : 300;
            var args = mode + " /t " + d;
            if (d > 0)
            {
                args += " /c \"" + verb + " planifié par Vigie dans " + (d >= 60 ? d / 60 + " min" : d + " s") + ". Pour l'annuler : shutdown /a\"";
            }
            return new TplResult { Action = new ActSpec { Program = Sys("shutdown.exe"), Args = args } };
        }

        private static string V(IDictionary<string, string> v, string k) => v.TryGetValue(k, out var s) ? (s ?? "").Trim() : "";

        /// <summary>Dossier sans barre finale, sauf à la racine d'un lecteur : « D: » seul désignerait le dossier courant de D.</summary>
        private static string Dir(string p)
        {
            p = p.TrimEnd('\\');
            return p.Length == 2 && p[1] == ':' ? p + "\\" : p;
        }

        private const string BackupLog = "_vigie-sauvegarde.log";

        private static string MirrorRisk(IDictionary<string, string> v)
        {
            if (V(v, "mode") != "mirror")
            {
                return null;
            }
            var dst = Dir(V(v, "dst"));
            try
            {
                if (!Directory.Exists(dst) || !Directory.EnumerateFileSystemEntries(dst).Any() || File.Exists(Path.Combine(dst, BackupLog)))
                {
                    return null;
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException)
            {
                return null;
            }
            return "La destination " + dst + " contient déjà des fichiers et n'a jamais reçu de sauvegarde Vigie. En mode miroir, tout ce qui n'est pas dans la source y sera supprimé dès le premier passage.";
        }

        private static TplField VigieNotify => new TplField
        {
            Key = "notify", Label = "À la fin", Kind = TplFieldKind.Choice, Default = "1",
            Choices = new[] { "Bulle de notification", "Rien, consulter l'historique" }, Values = new[] { "1", "0" },
            Help = "Le résultat est toujours gardé dans l'onglet Historique Vigie, avec la trace complète."
        };

        private static SchedTemplate Job(string id, Func<TrigSpec> trigger)
        {
            var j = VigieJobs.Find(id);
            return new SchedTemplate
            {
                Id = "vigie-" + id, Group = "Vigie", Job = id, Glyph = j.Glyph, Title = j.Title,
                Desc = j.Desc + (j.AdminNote != null ? " " + j.AdminNote : ""),
                Fields = new[] { VigieNotify },
                Trigger = trigger,
                Tune = Maintenance,
                Build = v => new TplResult { Action = VigieJobs.Action(id, V(v, "notify") != "0") }
            };
        }

        public static readonly string[] Groups = { "Alimentation", "Entretien", "Sauvegarde", "Lancement", "Vigie" };

        public static readonly IReadOnlyList<SchedTemplate> All = new[]
        {
            // ---------- Alimentation ----------
            new SchedTemplate { Id = "shutdown", Group = "Alimentation", Glyph = "", Title = "Éteindre le PC",
                Desc = "Arrêt complet à l'heure dite, avec un avertissement à l'écran. Les programmes ouverts sont fermés de force : enregistrez avant.",
                Fields = new[] { Warn }, Trigger = Daily(23), Tune = PowerAction, Risk = Risk.Caution,
                Build = v => Shutdown("/s", v, "Arrêt") },
            new SchedTemplate { Id = "restart", Group = "Alimentation", Glyph = "", Title = "Redémarrer le PC",
                Desc = "Redémarrage à l'heure dite, utile pour finir des mises à jour la nuit. Les programmes ouverts sont fermés de force.",
                Fields = new[] { Warn }, Trigger = Weekly(4, DayOfWeek.Sunday), Tune = PowerAction, Risk = Risk.Caution,
                Build = v => Shutdown("/r", v, "Redémarrage") },
            new SchedTemplate { Id = "hibernate", Group = "Alimentation", Glyph = "", Title = "Veille prolongée",
                Desc = "Enregistre la session sur le disque puis éteint : tout se retrouve au rallumage. Exige la veille prolongée activée (powercfg /h on).",
                Trigger = Daily(0, 30), Tune = PowerAction,
                Build = v => new TplResult { Action = new ActSpec { Program = Sys("shutdown.exe"), Args = "/h" } } },
            new SchedTemplate { Id = "sleep", Group = "Alimentation", Glyph = "", Title = "Mettre en veille",
                Desc = "Mise en veille classique : le PC reste alimenté et repart en quelques secondes.",
                Trigger = Daily(23, 30), Tune = PowerAction,
                Build = v => new TplResult { Action = Ps("Add-Type -AssemblyName System.Windows.Forms\n[void][System.Windows.Forms.Application]::SetSuspendState([System.Windows.Forms.PowerState]::Suspend, $false, $false)") } },
            new SchedTemplate { Id = "wake", Group = "Alimentation", Glyph = "", Title = "Sortir de veille",
                Desc = "Réveille le PC à l'heure dite, par exemple avant d'arriver au bureau. Exige « Autoriser les minuteurs de réveil » dans les options d'alimentation ; le PC se rendort ensuite selon son délai habituel.",
                Trigger = Weekly(7, DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday),
                Tune = t =>
                {
                    PowerAction(t);
                    t.WakeToRun = true;
                },
                Build = v => new TplResult { Action = new ActSpec { Program = Sys("cmd.exe"), Args = "/d /c exit 0" } } },
            new SchedTemplate { Id = "logoff", Group = "Alimentation", Glyph = "", Title = "Fermer la session",
                Desc = "Déconnecte la session à l'heure dite, par exemple pour limiter le temps d'écran.",
                Warning = "Fermeture immédiate, sans avertissement : un document non enregistré est perdu.", Risk = Risk.Caution,
                Trigger = Daily(22), Tune = PowerAction,
                Build = v => new TplResult { Action = new ActSpec { Program = Sys("shutdown.exe"), Args = "/l" } } },
            new SchedTemplate { Id = "lock", Group = "Alimentation", Glyph = "", Title = "Verrouiller la session",
                Desc = "Verrouille l'écran à l'heure dite. Les programmes continuent de tourner.",
                Trigger = Daily(12, 30), Tune = PowerAction,
                Build = v => new TplResult { Action = new ActSpec { Program = Sys("rundll32.exe"), Args = "user32.dll,LockWorkStation" } } },

            // ---------- Entretien ----------
            new SchedTemplate { Id = "recycle", Group = "Entretien", Glyph = "", Title = "Vider la Corbeille",
                Desc = "Vide la Corbeille de ce compte sur tous les lecteurs.",
                Warning = "Irréversible : ce qui est dans la Corbeille au moment de la tâche est supprimé définitivement.", Risk = Risk.Caution,
                Trigger = Monthly(1, 10), Tune = Maintenance,
                Build = v => new TplResult { Action = Ps("Clear-RecycleBin -Force -ErrorAction SilentlyContinue") } },
            new SchedTemplate { Id = "winget", Group = "Entretien", Glyph = "", Title = "Mettre à jour les applications",
                Desc = "winget met à jour les applications qu'il connaît, en silence. Certaines demandent tout de même une confirmation d'élévation.",
                Warning = "Les conditions des sources et des paquets mis à jour sont acceptées en votre nom (--accept-package-agreements).",
                Trigger = Weekly(12, DayOfWeek.Wednesday), Tune = t =>
                {
                    Maintenance(t);
                    t.NetworkOnly = true;
                    t.TimeLimit = TimeSpan.FromHours(2);
                },
                Build = v => new TplResult { Action = new ActSpec { Program = @"%LOCALAPPDATA%\Microsoft\WindowsApps\winget.exe",
                    Args = "upgrade --all --silent --accept-source-agreements --accept-package-agreements --disable-interactivity" } } },
            new SchedTemplate { Id = "defender-sig", Group = "Entretien", Glyph = "", Title = "Signatures de Defender",
                Desc = "Télécharge les dernières définitions de Microsoft Defender, en plus de la mise à jour automatique de Windows.",
                Trigger = Daily(9), Tune = t =>
                {
                    Maintenance(t);
                    t.NetworkOnly = true;
                },
                Build = v => new TplResult { Action = new ActSpec { Program = @"%ProgramFiles%\Windows Defender\MpCmdRun.exe", Args = "-SignatureUpdate" } } },
            new SchedTemplate { Id = "dns", Group = "Entretien", Glyph = "", Title = "Vider le cache DNS",
                Desc = "Oublie les adresses mémorisées des sites : utile quand un site a changé de serveur ou après un changement de réseau.",
                Trigger = Weekly(8, DayOfWeek.Monday), Tune = Maintenance,
                Build = v => new TplResult { Action = new ActSpec { Program = Sys("ipconfig.exe"), Args = "/flushdns" } } },
            new SchedTemplate { Id = "restore-point", Group = "Entretien", Glyph = "", Title = "Point de restauration",
                Desc = "Crée un point de restauration du système. Windows en refuse un second dans les 24 heures, et la protection du système doit être active sur C:.",
                RunAs = RunAs.System, Trigger = Weekly(10, DayOfWeek.Monday), Tune = Maintenance,
                Build = v => new TplResult { Action = Ps("Checkpoint-Computer -Description 'Point planifié par Vigie' -RestorePointType MODIFY_SETTINGS -ErrorAction Stop") } },

            // ---------- Sauvegarde ----------
            new SchedTemplate { Id = "backup", Group = "Sauvegarde", Glyph = "", Title = "Copier un dossier",
                Desc = "Robocopy copie ce qui est nouveau ou modifié vers la destination (disque externe, NAS…). Une trace s'ajoute dans la destination, fichier _vigie-sauvegarde.log.",
                Fields = new[]
                {
                    new TplField { Key = "src", Label = "Dossier à sauvegarder", Kind = TplFieldKind.Folder },
                    new TplField { Key = "dst", Label = "Destination", Kind = TplFieldKind.Folder, Help = "Un autre disque de préférence : une copie sur le même disque ne protège pas d'une panne." },
                    new TplField { Key = "mode", Label = "Mode", Kind = TplFieldKind.Choice, Default = "copy",
                        Choices = new[] { "Copie : ajoute et met à jour, ne supprime rien", "Miroir : supprime aussi ce qui a disparu de la source" }, Values = new[] { "copy", "mirror" },
                        Help = "Miroir : un fichier effacé par erreur dans la source l'est aussi dans la sauvegarde au passage suivant." },
                },
                Trigger = Daily(20), Tune = t =>
                {
                    Maintenance(t);
                    t.TimeLimit = TimeSpan.FromHours(12);
                }, Confirm = MirrorRisk,
                Build = v =>
                {
                    if (SchedText.CheckFolder(V(v, "src"), "le dossier à sauvegarder") is string e1)
                    {
                        return TplResult.Fail(e1);
                    }
                    if (SchedText.CheckFolder(V(v, "dst"), "la destination") is string e2)
                    {
                        return TplResult.Fail(e2);
                    }
                    var src = Dir(V(v, "src"));
                    var dst = Dir(V(v, "dst"));
                    if (src.EndsWith("\\", StringComparison.Ordinal))
                    {
                        return TplResult.Fail("Choisissez un dossier, pas un lecteur entier.");
                    }
                    if (string.Equals(src, dst.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase) || dst.StartsWith(src + "\\", StringComparison.OrdinalIgnoreCase) || src.StartsWith(dst.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))
                    {
                        return TplResult.Fail("Source et destination ne doivent pas être l'une dans l'autre.");
                    }
                    const string log = BackupLog;
                    var mode = V(v, "mode") == "mirror" ? "/MIR" : "/E";
                    // /XJ : ne jamais suivre une jonction (boucles, autres disques) ; /XF protège la trace du miroir.
                    var args = SchedText.Quote(src) + " " + SchedText.Quote(dst) + " " + mode + " /XJ /R:2 /W:10 /NP /NDL /COPY:DAT /DCOPY:DAT /XF " + log + " /LOG+:" + SchedText.Quote(Path.Combine(dst, log));
                    return new TplResult { Action = new ActSpec { Program = Sys("Robocopy.exe"), Args = args } };
                } },
            new SchedTemplate { Id = "backup-zip", Group = "Sauvegarde", Glyph = "", Title = "Archive datée d'un dossier",
                Desc = "Compresse le dossier dans un .zip daté et ne garde que les plus récents. PowerShell 5.1 refuse un fichier de plus de 2 Go dans l'archive.",
                Fields = new[]
                {
                    new TplField { Key = "src", Label = "Dossier à archiver", Kind = TplFieldKind.Folder },
                    new TplField { Key = "dst", Label = "Ranger les archives dans", Kind = TplFieldKind.Folder },
                    new TplField { Key = "keep", Label = "Archives gardées", Kind = TplFieldKind.Choice, Default = "10",
                        Choices = new[] { "5", "10", "30", "Toutes" }, Values = new[] { "5", "10", "30", "0" },
                        Help = "Seules les archives nommées par cette tâche (dossier-AAAAMMJJ-HHMM.zip) sont supprimées au-delà." },
                },
                Trigger = Weekly(18, DayOfWeek.Friday), Tune = t =>
                {
                    Maintenance(t);
                    t.TimeLimit = TimeSpan.FromHours(6);
                },
                Build = v =>
                {
                    if (SchedText.CheckFolder(V(v, "src"), "le dossier à archiver") is string e1)
                    {
                        return TplResult.Fail(e1);
                    }
                    if (SchedText.CheckFolder(V(v, "dst"), "le dossier des archives") is string e2)
                    {
                        return TplResult.Fail(e2);
                    }
                    var src = Dir(V(v, "src"));
                    var dst = Dir(V(v, "dst"));
                    if (src.EndsWith("\\", StringComparison.Ordinal))
                    {
                        return TplResult.Fail("Choisissez un dossier, pas un lecteur entier.");
                    }
                    if (string.Equals(src, dst.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase) || dst.StartsWith(src + "\\", StringComparison.OrdinalIgnoreCase))
                    {
                        return TplResult.Fail("Les archives ne peuvent pas être rangées dans le dossier archivé.");
                    }
                    var keep = int.TryParse(V(v, "keep"), out var k) && k >= 0 && k <= 1000 ? k : 10;
                    var script = "$ErrorActionPreference = 'Stop'\n"
                        + "$src = " + PsQuote(src) + "\n$dst = " + PsQuote(dst) + "\n$keep = " + keep + "\n"
                        + "$prefix = (Split-Path -LiteralPath $src -Leaf) + '-'\n"
                        + "New-Item -ItemType Directory -Force -Path $dst | Out-Null\n"
                        + "Compress-Archive -LiteralPath $src -DestinationPath (Join-Path $dst ($prefix + (Get-Date -Format 'yyyyMMdd-HHmm') + '.zip')) -CompressionLevel Optimal -Force\n"
                        + "if ($keep -gt 0) { Get-ChildItem -LiteralPath $dst -File | Where-Object { $_.Name.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase) -and $_.Name.EndsWith('.zip') -and $_.Name.Length -eq $prefix.Length + 17 } | Sort-Object Name -Descending | Select-Object -Skip $keep | Remove-Item -Force }";
                    return new TplResult { Action = Ps(script) };
                } },

            // ---------- Lancement ----------
            new SchedTemplate { Id = "program", Group = "Lancement", Glyph = "", Title = "Lancer un programme",
                Desc = "Ouvre un programme à l'heure dite, dans votre session.",
                Fields = new[]
                {
                    new TplField { Key = "exe", Label = "Programme", Kind = TplFieldKind.File, Filter = "Programmes (*.exe)|*.exe" },
                    new TplField { Key = "args", Label = "Arguments", Kind = TplFieldKind.Text, Help = "Facultatif. Passés tels quels au programme." },
                },
                Trigger = Once(),
                Build = v =>
                {
                    var exe = V(v, "exe");
                    if (exe.Length == 0)
                    {
                        return TplResult.Fail("Choisissez le programme.");
                    }
                    if (exe.IndexOf('"') >= 0 || !Path.IsPathRooted(exe))
                    {
                        return TplResult.Fail("Indiquez le chemin complet du programme, sans guillemet.");
                    }
                    if (V(v, "args").Any(char.IsControl))
                    {
                        return TplResult.Fail("Les arguments tiennent sur une ligne.");
                    }
                    return new TplResult { Action = new ActSpec { Program = exe, Args = V(v, "args"), WorkDir = Path.GetDirectoryName(exe) ?? "" }, Payload = exe };
                } },
            new SchedTemplate { Id = "script", Group = "Lancement", Glyph = "", Title = "Lancer un script",
                Desc = "Un script .ps1, .bat ou .cmd. PowerShell tourne en RemoteSigned : un script téléchargé non signé est refusé.",
                Fields = new[] { new TplField { Key = "file", Label = "Script", Kind = TplFieldKind.File, Filter = "Scripts (*.ps1;*.bat;*.cmd)|*.ps1;*.bat;*.cmd" } },
                Trigger = Once(), Tune = Maintenance,
                Build = v =>
                {
                    var f = V(v, "file");
                    if (f.Length == 0 || !Path.IsPathRooted(f))
                    {
                        return TplResult.Fail("Choisissez le script (chemin complet).");
                    }
                    // cmd développerait % et interpréterait ^ même entre guillemets.
                    if (f.IndexOfAny(new[] { '"', '%', '^', '!' }) >= 0 || f.Any(char.IsControl))
                    {
                        return TplResult.Fail("Le chemin du script ne peut contenir ni guillemet, ni %, ^ ou !.");
                    }
                    var ext = Path.GetExtension(f).ToLowerInvariant();
                    var dir = Path.GetDirectoryName(f) ?? "";
                    if (ext == ".ps1")
                    {
                        return new TplResult { Payload = f, Action = new ActSpec { Program = PowerShell, Args = "-NoProfile -NonInteractive -ExecutionPolicy RemoteSigned -File " + SchedText.Quote(f), WorkDir = dir } };
                    }
                    if (ext == ".bat" || ext == ".cmd")
                    {
                        return new TplResult { Payload = f, Action = new ActSpec { Program = Sys("cmd.exe"), Args = "/d /c \"" + SchedText.Quote(f) + "\"", WorkDir = dir } };
                    }
                    return TplResult.Fail("Script .ps1, .bat ou .cmd seulement.");
                } },
            new SchedTemplate { Id = "url", Group = "Lancement", Glyph = "", Title = "Ouvrir une page web",
                Desc = "Ouvre une adresse dans le navigateur par défaut : réunion en ligne, pointage, radio…",
                Fields = new[] { new TplField { Key = "url", Label = "Adresse", Kind = TplFieldKind.Url, Default = "https://" } },
                Trigger = Once(),
                Build = v =>
                {
                    var u = V(v, "url");
                    if (!Uri.TryCreate(u, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp || string.IsNullOrEmpty(uri.Host))
                    {
                        return TplResult.Fail("Adresse web complète attendue, en https:// ou http://.");
                    }
                    // Explorer reçoit l'adresse normalisée : ni espace ni guillemet ne peut en sortir.
                    var safe = uri.AbsoluteUri;
                    if (safe.IndexOfAny(new[] { '"', ' ' }) >= 0)
                    {
                        return TplResult.Fail("Adresse refusée.");
                    }
                    return new TplResult { Action = new ActSpec { Program = @"%SystemRoot%\explorer.exe", Args = SchedText.Quote(safe) } };
                } },
            new SchedTemplate { Id = "reminder", Group = "Lancement", Glyph = "", Title = "Afficher un rappel",
                Desc = "Une fenêtre de message s'ouvre à l'heure dite, au premier plan.",
                Fields = new[] { new TplField { Key = "text", Label = "Message", Kind = TplFieldKind.Text, Default = "Pensez à faire une pause." } },
                Trigger = Once(),
                Build = v =>
                {
                    var text = V(v, "text");
                    if (text.Length == 0)
                    {
                        return TplResult.Fail("Écrivez le message du rappel.");
                    }
                    if (text.Length > 500)
                    {
                        return TplResult.Fail("Message trop long (500 caractères au plus).");
                    }
                    return new TplResult { Action = Ps("Add-Type -AssemblyName PresentationFramework\n[void][System.Windows.MessageBox]::Show(" + PsQuote(text) + ", 'Rappel de Vigie', 'OK', 'Information', 'OK', 'DefaultDesktopOnly')") };
                } },

            // ---------- Vigie ----------
            Job("nettoyage", Weekly(11, DayOfWeek.Sunday)),
            Job("antivirus", Weekly(13, DayOfWeek.Wednesday)),
            Job("audit", Monthly(1, 10)),
            Job("sante", Weekly(9, DayOfWeek.Monday)),
        };

        public static SchedTemplate Find(string id) => All.FirstOrDefault(t => t.Id == id);
    }
}
