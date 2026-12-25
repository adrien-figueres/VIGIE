using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Vigie.Views;
using Vigie.Views.Pages;

namespace Vigie.Core
{
    /// <summary>Contrat optionnel d'une page : démarrer/arrêter ce qui ne doit tourner que page visible.</summary>
    public interface IPage
    {
        void OnEnter();
        void OnLeave();
    }

    /// <summary>Page qui sait recevoir un fichier déposé, quand <see cref="ElevatedDrop"/> court-circuite le glisser-déposer de WPF.</summary>
    public interface IFileDrop
    {
        void AcceptFile(string path);
    }

    /// <summary>
    /// Les deux façons d'utiliser Vigie : le poste de travail, ou un serveur Active Directory. Le mode ne choisit que
    /// les modules montrés et la page d'accueil ; le code et l'exécutable restent communs.
    /// </summary>
    [Flags]
    public enum AppMode { Poste = 1, Domaine = 2, Both = Poste | Domaine }

    public sealed class Module
    {
        public string Id, Title, Glyph, Tagline;

        /// <summary>Dossier du bureau qui range le module (voir <see cref="Nav.Groups"/>).</summary>
        public string Group;
        public AppMode Modes;

        /// <summary>Module masqué : absent du dock, du bureau et de la palette ; Nav.Go et les bancs l'ouvrent encore.</summary>
        public bool Hidden;
        public Func<UserControl> Create;
    }

    public static class Nav
    {
        public static readonly IReadOnlyList<Module> Modules = new[]
        {
            M("home",     "Pont",        "", "Vue d'ensemble de la machine",                     () => new HomePage(), AppMode.Poste, "vigie"),
            M("adhome",   "Accueil",     "", "Arborescence vivante du domaine : contrôleurs, forêt, groupes, utilisateurs et leurs postes en ligne", () => new AdHomePage(), AppMode.Domaine, "vigie"),
            M("domain",   "Domaine",     "", "Active Directory : contrôleurs, comptes, groupes, UO, stratégies et scripts", () => new DomainPage(), AppMode.Domaine, "reseau"),
            M("triage",   "Diagnostic",   "", "Partir du symptôme, obtenir un verdict",           () => new TriagePage(), AppMode.Poste, "diagnostic"),
            M("arsenal",  "Arsenal",     "", "Toutes les commandes utiles, classées et expliquées", () => new ArsenalPage(), AppMode.Both, "outils"),
            M("debloat",  "Épuration",   "", "Retirer applis, télémétrie et pubs de Windows",    () => new DebloatPage(), AppMode.Poste, "entretien"),
            M("clean",    "Nettoyage",   "", "Récupérer de l'espace, effacer les traces d'usage", () => new CleanPage(), AppMode.Poste, "entretien"),
            M("disks",    "Disques",     "", "Santé SMART, volumes et carte de l'occupation",    () => new DisksPage(), AppMode.Poste, "diagnostic"),
            M("files",    "Autopsie",    "", "Autopsie d'un fichier, doublons",                  () => new FilesPage(), AppMode.Poste, "diagnostic"),
            M("network",  "Réseau",      "", "Cartes, IP, DNS, outils et balayage LAN",          () => new NetworkPage(), AppMode.Both, "reseau"),
            M("system",   "Système",     "", "Processus, services, démarrage, pilotes",          () => new SystemPage(), AppMode.Both, "entretien"),
            M("planner",  "Planificateur", "", "Tâches planifiées : arrêt, sauvegarde, rappels et travaux de Vigie", () => new SchedulePage(), AppMode.Poste, "entretien"),
            M("virt",     "Virtualisation", "", "Applications et systèmes prêts à l'emploi, flotte, WSL, VM Hyper-V, réseaux SDN et Docker",        () => new VirtPage(), AppMode.Poste, "virt"),
            M("connect",  "Connexions", "", "SSH, SFTP, RDP, VNC, Telnet, série, S3… dans un coffre chiffré", () => new ConnectPage(), AppMode.Both, "reseau"),
            M("applis",   "Application Embarquée", "", "Les logiciels du PC embarqués dans Vigie, chacun dans son onglet", () => new EmbedPage(), AppMode.Both, "virt"),
            M("code",     "Atelier",     "", "Éditeur de code et assistants IA par abonnement, avec analyse réseau", () => new CodePage(), AppMode.Both, "outils", hidden: true),
            M("security", "Sécurité",    "", "Audit de durcissement et analyses antivirus",            () => new SecurityPage(), AppMode.Poste, "securite"),
            M("firewall", "Pare-feu",   "", "Profils, règles, journal et sauvegarde du pare-feu Windows", () => new FirewallPage(), AppMode.Both, "securite"),
            M("events",   "Journal d'événement",   "", "Journaux Windows expliqués, écrans bleus",         () => new EventsPage(), AppMode.Both, "diagnostic"),
            M("settings", "Réglages",    "", "Thèmes, animations, mode Fantôme",                 () => new SettingsPage(), AppMode.Both, "vigie"),
        };

        private static Module M(string id, string title, string glyph, string tag, Func<UserControl> make, AppMode modes, string group, bool hidden = false)
            => new Module { Id = id, Title = title, Glyph = glyph, Tagline = tag, Create = make, Modes = modes, Group = group, Hidden = hidden };

        /// <summary>Dossiers de la disposition Bureau, dans l'ordre du bureau et du menu Démarrer.</summary>
        public static readonly IReadOnlyList<ModuleGroup> Groups = new[]
        {
            new ModuleGroup("diagnostic", "Diagnostic",       "", "Comprendre une panne : symptômes, journaux, disques, fichiers suspects"),
            new ModuleGroup("entretien",  "Entretien",        "", "Nettoyer, alléger et surveiller Windows, planifier les tâches"),
            new ModuleGroup("reseau",     "Réseau et accès",  "", "Cartes et LAN, sessions distantes en coffre chiffré"),
            new ModuleGroup("securite",   "Sécurité",         "", "Durcissement, antivirus et pare-feu"),
            new ModuleGroup("virt",       "Virtualisation",   "", "VM, WSL, Docker et logiciels embarqués"),
            new ModuleGroup("outils",     "Outils",           "", "Commandes utiles, classées et expliquées"),
            new ModuleGroup("vigie",      "Vigie",            "", "Vue d'ensemble et réglages"),
        };

        /// <summary>Disposition Bureau : fenêtres, barre des tâches et menu Démarrer. Réservée au mode Poste.</summary>
        public static bool Desktop => Mode == AppMode.Poste && Settings.Current.Layout == "bureau";

        /// <summary>La fenêtre au premier plan change sans navigation : la relance élevée rouvrira celle-là.</summary>
        public static void SetCurrent(string id)
        {
            if (Modules.Any(m => m.Id == id))
            {
                CurrentId = id;
            }
        }

        public static string CurrentId { get; private set; } = "home";

        /// <summary>Levé à chaque changement de page (ancienne, nouvelle, point d'origine écran ou null).</summary>
        public static event Action<string, Point?> Navigated;

        /// <summary>Levé quand l'utilisateur passe d'un mode à l'autre : le dock et la palette se reconstruisent.</summary>
        public static event Action ModeChanged;

        /// <summary>Le mode n'a jamais été choisi : MainWindow le demande au premier lancement.</summary>
        public static bool ModeChosen => Settings.Current.Mode == "poste" || Settings.Current.Mode == "domaine";

        public static AppMode Mode => Settings.Current.Mode == "domaine" ? AppMode.Domaine : AppMode.Poste;

        public static string HomeId => Mode == AppMode.Domaine ? "adhome" : "home";

        /// <summary>Modules du mode en cours, dans l'ordre du dock.</summary>
        public static IEnumerable<Module> Visible => Modules.Where(m => !m.Hidden && (m.Modes & Mode) != 0);

        /// <summary>Le choix est gardé dans les réglages, à côté de l'exe, et reste réversible à tout moment.</summary>
        public static void SetMode(AppMode mode)
        {
            if (mode != AppMode.Poste && mode != AppMode.Domaine)
            {
                return;
            }
            var changed = !ModeChosen || mode != Mode;
            Settings.Current.Mode = mode == AppMode.Domaine ? "domaine" : "poste";
            Settings.Save();
            if (changed)
            {
                ModeChanged?.Invoke();
            }
        }

        public static void Go(string id, Point? origin = null)
        {
            if (Modules.All(m => m.Id != id))
            {
                return;
            }
            CurrentId = id;
            Navigated?.Invoke(id, origin);
        }
    }

    public sealed class ModuleGroup
    {
        public readonly string Id, Title, Glyph, Tagline;
        public ModuleGroup(string id, string title, string glyph, string tagline)
        {
            Id = id;
            Title = title;
            Glyph = glyph;
            Tagline = tagline;
        }
    }

    public enum ToastKind { Info, Success, Warn, Error }

    public static class Toast
    {
        public static Action<string, ToastKind> Sink;
        public static void Show(string msg, ToastKind kind = ToastKind.Info)
        {
            var d = Application.Current?.Dispatcher;
            if (d == null)
            {
                return;
            }
            if (d.CheckAccess())
            {
                Sink?.Invoke(msg, kind);
            }
            else
            {
                d.BeginInvoke(new Action(() => Sink?.Invoke(msg, kind)));
            }
        }
    }

    /// <summary>Dialogues intégrés à la fenêtre (pas de MessageBox hors thème). À appeler depuis le fil UI.</summary>
    public static class Dlg
    {
        public static Func<string, string, string, Risk, Task<bool>> ConfirmSink;
        public static Func<string, string, string, Task<string>> PromptSink;

        public static Task<bool> Confirm(string title, string message, string ok = "Confirmer", Risk risk = Risk.Caution)
            => ConfirmSink(title, message, ok, risk);

        /// <summary>Retourne null si annulé.</summary>
        public static Task<string> Prompt(string title, string label, string def = "")
            => PromptSink(title, label, def);
    }
}
