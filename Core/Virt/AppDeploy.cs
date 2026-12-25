using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Vigie.Core.Virt
{
    public enum StepState { Pending, Running, Done, Failed }

    public sealed class DeployStep
    {
        public string Title, Detail;
        public StepState State;
        public double Progress = -1;
        public DateTime? Started, Ended;

        public TimeSpan? Elapsed => Started == null ? (TimeSpan?)null : (Ended ?? DateTime.Now) - Started.Value;
    }

    public sealed class DeployCredential
    {
        public string Label, Value;
        public bool Secret;
    }

    /// <summary>Ce que l'utilisateur a choisi dans l'assistant, déjà contrôlé par <see cref="AppDeploy.Check"/> avant tout geste.</summary>
    public sealed class AppPlan
    {
        public AppEntry App;
        public string Name;

        /// <summary>Machine où lancer le projet Compose ; null : une VM dédiée est créée.</summary>
        public EngineRef Engine;
        public int Port;
        public bool Lan;
        public int Cores, MemoryGb, DiskGb, MemMb;
        public double Cpus;
        public Guid? Switch;
        public string VmFolder, User, Password, Email, Zone = "Europe/Paris", Image, Iso;
        public bool Eula;
        public Dictionary<string, string> Options = new Dictionary<string, string>();

        public bool NewVm => Engine == null;
    }

    /// <summary>Un déploiement en cours ou fini : ses étapes, son journal et, à la fin, l'adresse et les accès.</summary>
    public sealed class DeployRun
    {
        private readonly SynchronizationContext _ui = SynchronizationContext.Current ?? new SynchronizationContext();
        private int _current = -1;

        public AppPlan Plan { get; }
        public List<DeployStep> Steps { get; } = new List<DeployStep>();
        public JournalEntry Entry { get; internal set; }
        public CancellationToken Token => Entry.Cancel.Token;

        public bool Finished { get; private set; }
        public bool Ok { get; private set; }
        public string Error { get; private set; }
        public string Address { get; internal set; }
        public string Folder { get; internal set; }
        public Guid? Vm { get; internal set; }
        public List<DeployCredential> Credentials { get; } = new List<DeployCredential>();
        public DateTime Started { get; } = DateTime.Now;

        /// <summary>Toujours levé sur le fil de l'interface.</summary>
        public event Action Changed;
        /// <summary>Ligne du journal, levée sur le fil qui l'a produite.</summary>
        public event Action<string> Line;

        internal DeployRun(AppPlan plan, IEnumerable<string> steps)
        {
            Plan = plan;
            Steps.AddRange(steps.Select(t => new DeployStep { Title = t }));
        }

        private void Post(Action a) => _ui.Post(_ =>
        {
            a();
            Changed?.Invoke();
        }, null);

        internal void Log(string line)
        {
            Entry?.Append(line);
            Line?.Invoke(line);
        }

        /// <summary>Termine l'étape en cours et passe à la suivante.</summary>
        internal void Next(string detail = null) => GoTo(_current + 1, detail);

        /// <summary>Saute à une étape : celles d'avant sont faites. Revenir en arrière est ignoré (journal relu après une reconnexion).</summary>
        internal void GoTo(int index, string detail = null) => Post(() =>
        {
            if (index <= _current || index >= Steps.Count)
            {
                return;
            }
            var now = DateTime.Now;
            for (var i = Math.Max(_current, 0); i < index; i++)
            {
                Steps[i].State = StepState.Done;
                Steps[i].Started ??= now;
                Steps[i].Ended ??= now;
                Steps[i].Progress = -1;
            }
            _current = index;
            Steps[index].State = StepState.Running;
            Steps[index].Started = now;
            if (detail != null)
            {
                Steps[index].Detail = detail;
            }
        });

        internal void Report(double progress, string detail = null) => Post(() =>
        {
            if (_current < 0)
            {
                return;
            }
            Steps[_current].Progress = progress;
            if (detail != null)
            {
                Steps[_current].Detail = detail;
            }
        });

        internal void Finish(bool ok, string error) => Post(() =>
        {
            var now = DateTime.Now;
            if (ok)
            {
                foreach (var s in Steps.Where(s => s.State != StepState.Done))
                {
                    s.State = StepState.Done;
                    s.Started ??= now;
                    s.Ended = now;
                    s.Progress = -1;
                }
            }
            else if (_current >= 0)
            {
                Steps[_current].State = StepState.Failed;
                Steps[_current].Ended = now;
                Steps[_current].Detail = error;
            }
            Finished = true;
            Ok = ok;
            Error = error;
        });
    }

    /// <summary>Échec expliqué à l'utilisateur, sans pile d'appels.</summary>
    public sealed class DeployFailed : Exception
    {
        public DeployFailed(string message) : base(message) { }
    }

    /// <summary>
    /// Déploiement d'une application du catalogue, comme chez un hébergeur : projet Compose sur une machine existante, ou VM dédiée créée
    /// depuis une image cloud vérifiée, puis l'installateur de l'éditeur ou Windows Server installé sans surveillance.
    /// </summary>
    public static class AppDeploy
    {
        private const int FirstBootSeconds = 600;
        private static readonly Regex StepRx = new Regex(@"^::vigie-step (\d{1,2})\s*$", RegexOptions.Compiled);
        private static readonly Regex ExitRx = new Regex(@"^::vigie-exit (\d{1,3})\s*$", RegexOptions.Compiled);

        // ---------- Contrôle ----------

        /// <summary>Raison de refuser le plan, ou null. Aucune valeur saisie n'atteint un script ou un fichier sans passer par ici.</summary>
        public static string Check(AppPlan p, ICollection<string> vmNames, ICollection<int> busyPorts)
        {
            var a = p.App;
            if (a.Kind == AppKind.Compose && !p.NewVm)
            {
                if (!ComposeKit.IsValidName(p.Name))
                {
                    return "Nom refusé : minuscules, chiffres, tiret et souligné, 41 signes au plus.";
                }
                if (ComposeFiles.ComposePath(ComposeFiles.DefaultFolder(p.Name)) != null)
                {
                    return "Un projet porte déjà ce nom : choisissez-en un autre.";
                }
            }
            else
            {
                if (!HyperV.IsValidLabel(p.Name) || p.Name.EndsWith(".", StringComparison.Ordinal) || p.Name.EndsWith(" ", StringComparison.Ordinal))
                {
                    return "Nom refusé : lettres, chiffres, espace, point, tiret et souligné uniquement.";
                }
                if (a.Kind == AppKind.Compose && !ComposeKit.IsValidName(p.Name))
                {
                    return "Nom refusé : minuscules, chiffres, tiret et souligné, il sert aussi au projet.";
                }
                if (vmNames.Contains(p.Name, StringComparer.OrdinalIgnoreCase))
                {
                    return "Une VM porte déjà ce nom.";
                }
                var bad = HyperV.CheckFolder(p.VmFolder);
                if (bad != null)
                {
                    return bad;
                }
                if (HyperV.DiskExists(p.VmFolder, p.Name))
                {
                    return "Ce dossier contient déjà le disque d'une VM de ce nom.";
                }
                if (p.Cores < 1 || p.Cores > Environment.ProcessorCount)
                {
                    return "Processeurs : entre 1 et " + Environment.ProcessorCount + ".";
                }
                if (p.MemoryGb < 1 || p.MemoryGb > 256)
                {
                    return "Mémoire : entre 1 et 256 Go.";
                }
                if (p.DiskGb < Math.Min(a.DiskGb, 20) || p.DiskGb > 2000)
                {
                    return "Disque : entre " + Math.Min(a.DiskGb, 20) + " et 2000 Go.";
                }
                if (p.Switch == null)
                {
                    return "La VM a besoin d'un réseau : Vigie s'y connecte pour l'installer.";
                }
            }

            if (a.Kind == AppKind.Compose)
            {
                if (a.AccessPort > 0 && (p.Port < 1 || p.Port > 65535))
                {
                    return "Port refusé.";
                }
                if (!p.NewVm && p.Engine.Kind == EngineKind.Host && a.AccessPort > 0 && busyPorts.Contains(p.Port))
                {
                    return "Le port " + p.Port + " est déjà pris sur cette machine.";
                }
                if (!string.IsNullOrEmpty(p.Image) && !ComposeKit.IsValidImage(p.Image))
                {
                    return "Image refusée : nom d'image Docker et étiquette, par exemple n8nio/n8n:1.80.0.";
                }
                if (p.MemMb < 64)
                {
                    return "Mémoire du conteneur : 64 Mo au moins.";
                }
            }
            if (!ComposeKit.IsValidZone(p.Zone))
            {
                return "Fuseau horaire refusé, exemple : Europe/Paris.";
            }
            if (a.AskUser && !AppCatalog.UserRx.IsMatch(p.User ?? ""))
            {
                return "Compte refusé : minuscules, chiffres, point, tiret, 2 à 32 signes, commençant par une lettre.";
            }
            if (a.AskPass && !AppCatalog.PasswordRx.IsMatch(p.Password ?? ""))
            {
                return "Mot de passe refusé : 12 à 64 signes, lettres, chiffres et ! # % + - = _ . @ seulement.";
            }
            if (a.AskPass && a.Kind == AppKind.WindowsAd && !(p.Password.Any(char.IsUpper) && p.Password.Any(char.IsLower) && p.Password.Any(char.IsDigit)))
            {
                return "Windows exige majuscules, minuscules et chiffres dans le mot de passe.";
            }
            if (a.AskEmail && !AppCatalog.EmailRx.IsMatch(p.Email ?? ""))
            {
                return "Adresse e-mail refusée.";
            }
            if (a.Eula != null && !p.Eula)
            {
                return "Cochez l'acceptation des conditions de l'éditeur.";
            }

            foreach (var o in a.Options)
            {
                p.Options.TryGetValue(o.Key, out var v);
                v ??= o.Default;
                if (o.Kind == AppOptKind.Number && (!int.TryParse(v, out var n) || n < 0 || n > 10000))
                {
                    return o.Label + " : nombre attendu.";
                }
                // Un choix ne peut valoir qu'une entrée de la liste écrite dans le code : son libellé peut porter accents et parenthèses.
                // Header() revérifie de toute façon chaque valeur avant de l'écrire dans un script.
                if (o.Kind == AppOptKind.Choice)
                {
                    if (!o.Choices.Contains(v))
                    {
                        return o.Label + " : choix refusé.";
                    }
                    continue;
                }
                if (!AppCatalog.IsShellValue(v))
                {
                    return o.Label + " : caractère refusé.";
                }
            }
            if (a.Kind == AppKind.WindowsAd)
            {
                var iso = p.Iso ?? "";
                if (!iso.EndsWith(".iso", StringComparison.OrdinalIgnoreCase) || !File.Exists(iso))
                {
                    return "Choisissez l'ISO de Windows Server téléchargé chez Microsoft.";
                }
                if (!HyperV.IsSafePath(iso))
                {
                    return "Chemin de l'ISO refusé : il contient un caractère spécial.";
                }
                if (!AppCatalog.DomainRx.IsMatch(Opt(p, "DOMAIN")))
                {
                    return "Domaine refusé : nom DNS en minuscules, au moins deux parties, par exemple lab.local.";
                }
                if (!Regex.IsMatch(Opt(p, "NETBIOS"), @"^[A-Z0-9][A-Z0-9\-]{0,14}\z"))
                {
                    return "Nom NetBIOS refusé : majuscules, chiffres et tiret, 15 signes au plus.";
                }
                if (!Regex.IsMatch(Opt(p, "COMPUTER"), @"^[A-Za-z0-9][A-Za-z0-9\-]{0,14}\z") || Regex.IsMatch(Opt(p, "COMPUTER"), @"^\d+\z"))
                {
                    return "Nom du serveur refusé : lettres, chiffres et tiret, 15 signes au plus.";
                }
            }
            if (a.Id == "cpanel" && (!AppCatalog.DomainRx.IsMatch(Opt(p, "FQDN")) || Opt(p, "FQDN").Count(c => c == '.') < 2))
            {
                return "Nom complet refusé : un sous-domaine, par exemple serveur.mondomaine.fr.";
            }
            return null;
        }

        private static string Opt(AppPlan p, string key) =>
            p.Options.TryGetValue(key, out var v) && v != null ? v : p.App.Options.FirstOrDefault(o => o.Key == key)?.Default ?? "";

        // ---------- Préparation ----------

        public static DeployRun Prepare(AppPlan p)
        {
            var a = p.App;
            var steps = new List<string> { "Vérification" };
            switch (a.Kind)
            {
                case AppKind.Compose when !p.NewVm:
                    steps.AddRange(new[] { "Écriture du projet et des secrets", "Téléchargement des images", "Démarrage des services" });
                    break;
                case AppKind.Compose:
                    steps.AddRange(new[] { "Image Ubuntu officielle", "Création de la VM", "Premier démarrage", "Installation de Docker", "Envoi du projet et des images", "Démarrage des services" });
                    break;
                case AppKind.VmScript:
                    steps.AddRange(new[] { "Image " + Os(a).Title.Split('(')[0].Trim() + " officielle", "Création de la VM", "Premier démarrage" });
                    steps.AddRange(a.Steps);
                    break;
                case AppKind.WindowsAd:
                    steps.AddRange(new[] { "Fichier de réponse", "Création de la VM", "Démarrage sur l'ISO", "Installation de Windows", "Rôles AD DS et DNS", "Promotion du contrôleur de domaine" });
                    break;
            }
            if (a.Scheme != "udp" && a.Kind != AppKind.WindowsAd)
            {
                steps.Add("Attente de l'application");
            }
            return new DeployRun(p, steps);
        }

        private static OsEntry Os(AppEntry a) => OsCatalog.All.First(o => o.Id == a.Os);

        // ---------- Exécution ----------

        public static async Task Run(DeployRun run)
        {
            var p = run.Plan;
            run.Entry = Journal.Begin("Déploiement de " + p.App.Title + " : " + p.Name, true, false);
            run.Next(p.NewVm ? "Hyper-V, réseau et dossier" : "Machine " + p.Engine.Name);
            try
            {
                switch (p.App.Kind)
                {
                    case AppKind.Compose:
                        await ComposeApp(run);
                        break;
                    case AppKind.VmScript:
                        await ScriptApp(run);
                        break;
                    case AppKind.WindowsAd:
                        await WindowsApp(run);
                        break;
                }
                run.Entry.Level = JournalLevel.Success;
                run.Log("Prêt : " + run.Address);
                run.Finish(true, null);
            }
            catch (OperationCanceledException)
            {
                run.Log("Interrompu.");
                run.Entry.Level = JournalLevel.Warning;
                run.Finish(false, "Interrompu." + (run.Vm != null ? " La VM reste en place : supprimez-la dans l'onglet Machines virtuelles si elle ne sert plus." : ""));
            }
            catch (Exception ex) when (ex is DeployFailed || ex is IsoRefused || ex is ArgumentException || ex is IOException || ex is UnauthorizedAccessException
                || ex is InvalidDataException || ex is InvalidOperationException || ex is HttpRequestException)
            {
                run.Log(ex.Message);
                run.Entry.Level = JournalLevel.Error;
                run.Finish(false, ex.Message);
            }
        }

        // ---------- Compose ----------

        private static async Task ComposeApp(DeployRun run)
        {
            var p = run.Plan;
            var engine = p.Engine;
            if (p.NewVm)
            {
                var (vm, ip) = await NewCloudVm(run, Os(new AppEntry { Os = "ubuntu-cloud" }));
                run.Next("docker.io et docker-compose-v2, paquets signés d'Ubuntu");
                await RemoteScript(run, vm, ip, AppCatalog.Header(new Dictionary<string, string>()) +
                    "apt-get update -q\napt-get install -y -q docker.io docker-compose-v2\nsystemctl enable --now docker\nusermod -aG docker " + CloudSeed.Account + "\n", -1);
                engine = new EngineRef { Kind = EngineKind.Vm, Name = p.Name, Vm = vm, Ip = ip, User = CloudSeed.Account };
            }

            var project = BuildProject(p, engine);
            var env = Seed(project, p);
            env = ComposeKit.Complete(project, env);
            var findings = ComposeKit.Analyze(project, env, Telemetry.RamTotal);
            var block = findings.FirstOrDefault(f => f.Level == FindingLevel.Block);
            if (block != null)
            {
                throw new DeployFailed(block.Title + (string.IsNullOrEmpty(block.Text) ? "" : " : " + block.Text));
            }

            if (!p.NewVm)
            {
                run.Next(ComposeFiles.DefaultFolder(p.Name));
            }
            var folder = ComposeFiles.DefaultFolder(p.Name);
            ComposeFiles.Save(folder, project, env);
            ComposeFiles.Remember(folder);
            run.Folder = folder;
            run.Log("Projet écrit dans " + folder);

            run.Next(p.NewVm ? "Copie par SSH, .env et secrets refermés à l'arrivée" : "Images épinglées dans docker-compose.yml");
            await Compose(run, engine, folder, project.Name, "pull");
            run.Next(project.Services.Count + (project.Services.Count > 1 ? " services" : " service") + " sur " + engine.Name);
            await Compose(run, engine, folder, project.Name, "up");

            var host = engine.Kind == EngineKind.Vm ? engine.Ip : "localhost";
            var main = project.Services.First(s => s.Template == p.App.Main);
            run.Address = Address(p.App, host, main.HostPort, p.App.Main == "wireguard" ? 51820 : 0);
            Credentials(run, project, env, main);
            if (p.App.Scheme != "udp")
            {
                run.Next(p.App.Scheme == "tcp" ? "Port " + main.HostPort + " ouvert" : "Réponse de " + run.Address);
                await WaitReady(run, p.App.Scheme, host, main.HostPort, p.App.WaitMinutes);
            }
        }

        private static ComposeProject BuildProject(AppPlan p, EngineRef engine)
        {
            var project = new ComposeProject
            {
                Name = p.Name,
                FileSecrets = true,
                Host = engine.Kind == EngineKind.Vm ? engine.Ip : "localhost",
                TimeZone = p.Zone
            };
            var ids = p.App.Services.ToList();
            if (Opt(p, "+prometheus") == "true")
            {
                ids.Add("prometheus");
            }
            var busy = engine.Kind == EngineKind.Host ? ComposeFiles.ListeningPorts() : new HashSet<int>();
            foreach (var id in ids)
            {
                var t = ComposeKit.Template(id) ?? throw new DeployFailed("Modèle inconnu : " + id);
                var s = ComposeKit.NewService(project, t, busy);
                // Dans une VM dédiée, l'application écoute sur l'adresse de la VM : sinon le poste ne la joindrait pas.
                if (t.Role != SvcRole.Data)
                {
                    s.Lan = engine.Kind == EngineKind.Vm || p.Lan;
                }
                if (id == p.App.Main)
                {
                    if (t.Port > 0)
                    {
                        s.HostPort = p.Port;
                    }
                    s.Cpus = p.Cpus > 0 ? p.Cpus : t.Cpus;
                    s.MemMb = p.MemMb > 0 ? p.MemMb : t.MemMb;
                    if (!string.IsNullOrEmpty(p.Image))
                    {
                        s.Image = p.Image;
                    }
                    foreach (var o in p.App.Options.Where(o => !o.Key.StartsWith("+", StringComparison.Ordinal)))
                    {
                        var v = Opt(p, o.Key);
                        if (o.Key == "SERVERURL" && v == "auto")
                        {
                            continue;
                        }
                        s.Env[o.Key] = v;
                    }
                    if (p.App.Eula != null && p.Eula)
                    {
                        s.Env["EULA"] = "TRUE";
                    }
                }
                // Une base n'est jamais publiée par une application du catalogue : Adminer ou le projet servent à l'ouvrir.
                if (t.Role == SvcRole.Data)
                {
                    s.HostPort = 0;
                }
                project.Services.Add(s);
            }
            return project;
        }

        /// <summary>Compte et mot de passe saisis, posés dans les variables du service principal avant que Complete tire le reste au hasard.</summary>
        private static Dictionary<string, string> Seed(ComposeProject project, AppPlan p)
        {
            var env = new Dictionary<string, string>();
            var main = project.Services.First(s => s.Template == p.App.Main);
            var t = ComposeKit.Template(main.Template);
            var admin = t.Vars.FirstOrDefault(v => v.Kind == VarKind.Admin);
            if (admin != null && !string.IsNullOrEmpty(p.User))
            {
                env[ComposeKit.VarName(main, admin)] = p.User;
            }
            var pass = t.Vars.FirstOrDefault(v => v.Kind == VarKind.Secret && v.Suffix.Contains("PASSWORD"));
            if (pass != null && !string.IsNullOrEmpty(p.Password))
            {
                env[ComposeKit.VarName(main, pass)] = p.Password;
            }
            return env;
        }

        private static void Credentials(DeployRun run, ComposeProject project, Dictionary<string, string> env, ComposeService main)
        {
            var t = ComposeKit.Template(main.Template);
            foreach (var v in t.Vars)
            {
                env.TryGetValue(ComposeKit.VarName(main, v), out var value);
                if (string.IsNullOrEmpty(value))
                {
                    continue;
                }
                var label = v.Kind == VarKind.Admin ? "Compte" : v.Suffix == "ROOT_PASSWORD" ? "Mot de passe root" : v.Suffix.Contains("PASSWORD") ? "Mot de passe"
                    : v.Suffix == "ADMIN_TOKEN" ? "Jeton d'administration" : v.Suffix == "ENCRYPTION_KEY" ? "Clé de chiffrement" : v.Suffix;
                run.Credentials.Add(new DeployCredential { Label = label, Value = value, Secret = v.Kind == VarKind.Secret });
            }
            if (t.Id == "gitlab")
            {
                run.Credentials.Insert(0, new DeployCredential { Label = "Compte", Value = "root" });
            }
        }

        private static async Task Compose(DeployRun run, EngineRef engine, string folder, string name, string verb)
        {
            var r = await ComposeFiles.Run(engine, folder, name, verb, run.Log, run.Token);
            if (r.Canceled)
            {
                throw new OperationCanceledException();
            }
            if (r.Err.Length > 0)
            {
                foreach (var l in r.Err.Replace("\r", "").Split('\n').Where(l => l.Length > 0).Take(200))
                {
                    run.Log(l);
                }
            }
            if (!r.Ok)
            {
                throw new DeployFailed("docker compose " + verb + " a échoué (code " + r.Code + "), voir le journal.");
            }
        }

        // ---------- VM dédiée ----------

        private static async Task<(Guid Vm, string Ip)> NewCloudVm(DeployRun run, OsEntry os)
        {
            var p = run.Plan;
            var ct = run.Token;
            var spec = new VmSpec { Name = p.Name, Folder = p.VmFolder, Cores = p.Cores, MemoryGb = p.MemoryGb, DiskGb = p.DiskGb, Switch = p.Switch, Boot = os.Boot };

            run.Next("Empreinte contrôlée sur le site officiel");
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var image = await Hangar.GetIso(os, null, run.Log, ct, new Progress<(long Got, long Total)>(x =>
            {
                var rate = x.Got / Math.Max(clock.Elapsed.TotalSeconds, 0.1);
                if (x.Total > 0)
                {
                    run.Report((double)x.Got / x.Total, Fmt.Size(x.Got) + " sur " + Fmt.Size(x.Total) + ", " + Fmt.Rate(rate));
                }
                else
                {
                    run.Report(-1, Fmt.Size(x.Got) + ", " + Fmt.Rate(rate));
                }
            }));
            ct.ThrowIfCancellationRequested();

            run.Next(p.Cores + " vCPU, " + p.MemoryGb + " Go de mémoire, disque de " + p.DiskGb + " Go");
            var id = await CloudVm.Create(spec, image, run.Log, new Progress<double>(v => run.Report(v)), ct) ?? throw new DeployFailed("La VM n'a pas pu être créée, voir la Boîte noire.");
            run.Vm = id;

            run.Next("Compte vigie sans mot de passe, clé SSH propre à cette VM");
            var vm = (await HyperV.List()).FirstOrDefault(v => v.Id == id) ?? throw new DeployFailed("La VM créée est introuvable dans Hyper-V.");
            if (!await HyperV.Start(vm))
            {
                throw new DeployFailed("La VM n'a pas démarré, voir la Boîte noire.");
            }
            if (!await CloudVm.Finish(id, FirstBootSeconds))
            {
                throw new DeployFailed("La VM n'a pas répondu en SSH dans les " + FirstBootSeconds / 60 + " minutes. Ouvrez son écran dans l'onglet Machines virtuelles pour voir où elle en est.");
            }
            ct.ThrowIfCancellationRequested();
            var ip = (await VmNet.Read()).Nics.FirstOrDefault(n => n.Vm == id && n.Ip != null)?.Ip ?? throw new DeployFailed("Adresse de la VM introuvable.");
            run.Log("VM prête à l'adresse " + ip);
            return (id, ip);
        }

        private static async Task ScriptApp(DeployRun run)
        {
            var p = run.Plan;
            var a = p.App;
            var (vm, ip) = await NewCloudVm(run, Os(a));
            var values = new Dictionary<string, string>();
            if (a.AskUser)
            {
                values["USER_NAME"] = p.User;
            }
            if (a.AskPass)
            {
                values["PASS"] = p.Password;
            }
            if (a.AskEmail)
            {
                values["EMAIL"] = p.Email;
            }
            foreach (var o in a.Options)
            {
                values[o.Key] = o.Kind == AppOptKind.Bool ? (Opt(p, o.Key) == "true" ? "y" : "n") : Opt(p, o.Key);
            }
            // Les étapes du script suivent les quatre premières : Vérification, image, VM, premier démarrage.
            await RemoteScript(run, vm, ip, a.Script(values), 4);

            run.Address = Address(a, ip, a.Port, 0);
            if (a.AskUser)
            {
                run.Credentials.Add(new DeployCredential { Label = "Compte", Value = p.User });
            }
            else if (a.Id == "plesk")
            {
                run.Credentials.Add(new DeployCredential { Label = "Compte", Value = "admin" });
            }
            else if (a.Id == "cpanel")
            {
                run.Credentials.Add(new DeployCredential { Label = "Compte", Value = "root" });
            }
            if (a.AskPass)
            {
                run.Credentials.Add(new DeployCredential { Label = "Mot de passe", Value = p.Password, Secret = true });
            }
            run.Credentials.Add(new DeployCredential { Label = "SSH", Value = CloudSeed.Account + "@" + ip + " (clé de Vigie)" });

            run.Next("Réponse de " + run.Address);
            await WaitReady(run, a.Scheme, ip, a.Port, a.WaitMinutes);
        }

        /// <summary>
        /// Lance un script en root dans la VM, détaché : une coupure SSH pendant une installation d'une heure ne la tue pas. Le journal est
        /// suivi, et relu depuis le début après une reconnexion. Les repères « ::vigie-step N » font avancer les étapes à partir de <paramref name="firstStep"/>.
        /// </summary>
        private static async Task RemoteScript(DeployRun run, Guid vm, string ip, string script, int firstStep)
        {
            var ct = run.Token;
            var token = GuestNet.NewToken();
            var file = "/root/vigie-app-" + token + ".sh";
            var log = "/var/log/vigie-app-" + token + ".log";
            var launch = "umask 077\necho " + Convert.ToBase64String(new UTF8Encoding(false).GetBytes(script)) + " | base64 -d > " + file + "\n"
                + "nohup setsid sh -c 'sh " + file + "; echo ::vigie-exit $?; rm -f " + file + "' > " + log + " 2>&1 < /dev/null &\n";
            var started = await DockerProbe.RunPinned(ip, CloudSeed.Account, GuestNet.Remote(launch, true), VmKeys.Options(vm), 30);
            if (!started.Ok)
            {
                throw new DeployFailed("Le script n'a pas pu être lancé dans la VM : " + started.Err.Trim());
            }

            var follow = "tail -n +1 -f " + log + " & t=$!\nwhile ! grep -q '^::vigie-exit' " + log + "; do sleep 3; done\nsleep 1\nkill $t\n";
            int? exit = null;
            for (var attempt = 0; exit == null; attempt++)
            {
                var r = await DockerProbe.Stream(ip, CloudSeed.Account, GuestNet.Remote(follow, true), VmKeys.Options(vm), line =>
                {
                    var m = StepRx.Match(line);
                    if (m.Success)
                    {
                        if (firstStep >= 0)
                        {
                            run.GoTo(firstStep + int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) - 1);
                        }
                        return;
                    }
                    var x = ExitRx.Match(line);
                    if (x.Success)
                    {
                        exit = int.Parse(x.Groups[1].Value, CultureInfo.InvariantCulture);
                        return;
                    }
                    run.Log(line);
                }, ct);
                if (ct.IsCancellationRequested)
                {
                    await DockerProbe.RunPinned(ip, CloudSeed.Account, GuestNet.Remote("pkill -f " + file + " || true\n", true), VmKeys.Options(vm), 15);
                    throw new OperationCanceledException();
                }
                if (exit != null)
                {
                    break;
                }
                if (attempt >= 20)
                {
                    throw new DeployFailed("Suivi de l'installation perdu : la VM ne répond plus en SSH.");
                }
                run.Log("Connexion à la VM perdue, reprise du suivi…");
                await Task.Delay(TimeSpan.FromSeconds(10), ct);
            }
            if (exit != 0)
            {
                throw new DeployFailed("L'installation a échoué (code " + exit + "), voir le journal. Le journal complet reste dans la VM : " + log);
            }
        }

        // ---------- Windows Server ----------

        private static async Task WindowsApp(DeployRun run)
        {
            var p = run.Plan;
            var ct = run.Token;
            var dsrm = AppCatalog.NewPassword();
            var domain = Opt(p, "DOMAIN");
            var lang = WinSetup.Language(p.Iso);

            run.Next("autounattend.xml, langue " + lang);
            var spec = new VmSpec { Name = p.Name, Folder = p.VmFolder, Iso = p.Iso, Cores = p.Cores, MemoryGb = p.MemoryGb, DiskGb = p.DiskGb, Switch = p.Switch, Boot = VmBoot.Windows };
            var files = new Dictionary<string, string>
            {
                ["autounattend.xml"] = WinSetup.Unattend(Opt(p, "COMPUTER"), p.Password, AppCatalog.EditionIndex(Opt(p, "EDITION")), lang),
                [WinSetup.ScriptName] = WinSetup.Script(domain, Opt(p, "NETBIOS"), dsrm)
            };

            run.Next(p.Cores + " vCPU, " + p.MemoryGb + " Go, démarrage sécurisé et TPM virtuel");
            var id = await HyperV.Create(spec, run.Log) ?? throw new DeployFailed("La VM n'a pas pu être créée, voir la Boîte noire.");
            run.Vm = id;
            var iso = Path.Combine(p.VmFolder, p.Name, CloudSeed.FileName);
            try
            {
                await Task.Run(() => CloudSeed.WriteImage(iso, WinSetup.Volume, files), ct);
                if (!await HyperV.AttachSeed(id, iso))
                {
                    throw new DeployFailed("Le fichier de réponse n'a pas pu être branché, voir la Boîte noire.");
                }
            }
            catch (Exception)
            {
                await HyperV.Discard(id, spec);
                run.Vm = null;
                throw;
            }

            run.Next("Touche envoyée à l'invite « Press any key to boot from CD »");
            var vm = (await HyperV.List()).FirstOrDefault(v => v.Id == id) ?? throw new DeployFailed("La VM créée est introuvable dans Hyper-V.");
            if (!await HyperV.Start(vm))
            {
                throw new DeployFailed("La VM n'a pas démarré, voir la Boîte noire.");
            }
            // L'invite du CD paraît dès le démarrage et ne dure que quelques secondes. Au-delà, une frappe tomberait sur le bouton
            // « Annuler » de l'installation de Windows et l'arrêterait sur « Voulez-vous vraiment quitter ? ».
            await WinSetup.PressKeys(id, 10);

            run.Next("Copie des fichiers et redémarrages, sans intervention");
            var limit = DateTime.UtcNow.AddMinutes(p.App.WaitMinutes);
            string stage = null;
            while (stage != "ready")
            {
                ct.ThrowIfCancellationRequested();
                if (DateTime.UtcNow > limit)
                {
                    throw new DeployFailed("Installation trop longue. Ouvrez l'écran de la VM dans l'onglet Machines virtuelles pour voir où elle en est.");
                }
                await Task.Delay(TimeSpan.FromSeconds(15), ct);
                var kvp = await WinSetup.Stage(id);
                kvp.TryGetValue("VigieStep", out var now);
                if (now == null || now == stage)
                {
                    continue;
                }
                stage = now;
                run.Log("Étape signalée par Windows : " + stage);
                switch (stage)
                {
                    case "windows": case "adds":
                        run.GoTo(5, "Install-WindowsFeature AD-Domain-Services");
                        break;
                    case "promote":
                        run.GoTo(6, "Nouvelle forêt " + domain + ", puis redémarrage");
                        break;
                    case "failed": throw new DeployFailed("Windows signale un échec : " + (kvp.TryGetValue("VigieError", out var why) ? why : "voir l'écran de la VM") + ".");
                }
            }
            await HyperV.DropSeed(id);

            var ip = (await VmNet.Read()).Nics.FirstOrDefault(n => n.Vm == id && n.Ip != null)?.Ip;
            run.Address = ip != null ? ip + " · domaine " + domain : "domaine " + domain;
            run.Credentials.Add(new DeployCredential { Label = "Compte", Value = Opt(p, "NETBIOS") + "\\" + WinSetup.AdminName(lang) });
            run.Credentials.Add(new DeployCredential { Label = "Mot de passe", Value = p.Password, Secret = true });
            run.Credentials.Add(new DeployCredential { Label = "Restauration (DSRM)", Value = dsrm, Secret = true });
        }

        // ---------- Attente ----------

        public static string Address(AppEntry a, string host, int port, int udp) => a.Scheme switch
        {
            "udp" => host + ":" + (udp > 0 ? udp : port) + " (UDP)",
            "tcp" => host + (port == 25565 ? "" : ":" + port),
            _ => a.Scheme + "://" + host + ((a.Scheme == "http" && port == 80) || (a.Scheme == "https" && port == 443) ? "" : ":" + port) + "/"
        };

        /// <summary>
        /// Prêt dès qu'une réponse HTTP arrive, même une redirection ou un refus d'accès. En HTTPS (certificat auto-signé) et en TCP, le port ouvert suffit :
        /// aucune vérification de certificat n'est désactivée pour autant, rien n'est envoyé.
        /// </summary>
        private static async Task WaitReady(DeployRun run, string scheme, string host, int port, int minutes)
        {
            var ct = run.Token;
            var limit = DateTime.UtcNow.AddMinutes(minutes);
            using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(8) };
            while (DateTime.UtcNow < limit)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (scheme == "http")
                    {
                        using var r = await http.GetAsync("http://" + host + ":" + port + "/", HttpCompletionOption.ResponseHeadersRead, ct);
                        if ((int)r.StatusCode < 500)
                        {
                            return;
                        }
                        run.Report(-1, "Réponse " + (int)r.StatusCode + ", l'application démarre encore…");
                    }
                    else
                    {
                        using var tcp = new TcpClient();
                        var connect = tcp.ConnectAsync(host, port);
                        if (await Task.WhenAny(connect, Task.Delay(5000, ct)) == connect && tcp.Connected)
                        {
                            return;
                        }
                    }
                }
                catch (Exception ex) when (ex is HttpRequestException || ex is SocketException || ex is TaskCanceledException && !ct.IsCancellationRequested || ex is IOException) { }
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
            }
            run.Log("L'application ne répond pas encore après " + minutes + " minutes : elle peut finir de s'initialiser.");
        }
    }
}
