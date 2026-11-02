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

    public sealed class Module
    {
        public string Id, Title, Glyph, Tagline;
        public Func<UserControl> Create;
    }

    public static class Nav
    {
        public static readonly IReadOnlyList<Module> Modules = new[]
        {
            M("home",     "Pont",        "", "Vue d'ensemble de la machine",                     () => new HomePage()),
            M("triage",   "Diagnostic",   "", "Partir du symptôme, obtenir un verdict",           () => new TriagePage()),
            M("arsenal",  "Arsenal",     "", "Toutes les commandes utiles, classées et expliquées", () => new ArsenalPage()),
            M("debloat",  "Épuration",   "", "Retirer applis, télémétrie et pubs de Windows",    () => new DebloatPage()),
            M("clean",    "Nettoyage",   "", "Récupérer de l'espace, effacer les traces d'usage", () => new CleanPage()),
            M("disks",    "Disques",     "", "Santé SMART, volumes et carte de l'occupation",    () => new DisksPage()),
            M("files",    "Autopsie",    "", "Autopsie d'un fichier, doublons",                  () => new FilesPage()),
            M("network",  "Réseau",      "", "Cartes, IP, DNS, outils et balayage LAN",          () => new NetworkPage()),
            M("system",   "Système",     "", "Processus, services, démarrage, pilotes",          () => new SystemPage()),
            M("virt",     "Virtualisation", "", "Hangar d'OS, flotte WSL et VM Hyper-V, écrans et terminaux intégrés",        () => new VirtPage()),
            M("security", "Sécurité",    "", "Audit de durcissement et analyses antivirus",            () => new SecurityPage()),
            M("firewall", "Pare-feu",   "", "Profils, règles, journal et sauvegarde du pare-feu Windows", () => new FirewallPage()),
            M("events",   "Journal d'événement",   "", "Journaux Windows expliqués, écrans bleus",         () => new EventsPage()),
            M("report",   "Rapport",     "", "Fiche d'intervention prête à joindre au ticket",   () => new ReportPage()),
            M("account",  "Compte",     "\uE77B", "Connexion, offres et appareils",                  () => new AccountPage()),
            M("settings", "Réglages",    "", "Thèmes, animations, mode Fantôme",                 () => new SettingsPage()),
        };

        private static Module M(string id, string title, string glyph, string tag, Func<UserControl> make)
            => new Module { Id = id, Title = title, Glyph = glyph, Tagline = tag, Create = make };

        public static string CurrentId { get; private set; } = "home";

        /// <summary>Levé à chaque changement de page (ancienne, nouvelle, point d'origine écran ou null).</summary>
        public static event Action<string, Point?> Navigated;

        public static void Go(string id, Point? origin = null)
        {
            if (Modules.All(m => m.Id != id)) return;
            CurrentId = id;
            Navigated?.Invoke(id, origin);
        }
    }

    public enum ToastKind { Info, Success, Warn, Error }

    public static class Toast
    {
        public static Action<string, ToastKind> Sink;
        public static void Show(string msg, ToastKind kind = ToastKind.Info)
        {
            var d = Application.Current?.Dispatcher;
            if (d == null) return;
            if (d.CheckAccess()) Sink?.Invoke(msg, kind);
            else d.BeginInvoke(new Action(() => Sink?.Invoke(msg, kind)));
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
