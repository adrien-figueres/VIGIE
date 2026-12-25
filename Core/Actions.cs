using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Vigie.Core
{
    public enum Risk { Safe, Caution, Danger }
    public enum ActKind { Cmd, Ps, Launch }

    /// <summary>Paramètre demandé à l'utilisateur et substitué à {Key} dans le script.</summary>
    public sealed class ActParam
    {
        public string Key, Label, Default;
        public ActParam(string key, string label, string def = "")
        {
            Key = key;
            Label = label;
            Default = def;
        }
    }

    public sealed class ToolAction
    {
        // Des propriétés, pas des champs : la liaison WPF ignore les champs sans rien signaler.
        public string Id { get; set; }
        public string Category { get; set; }
        public string Title { get; set; }
        public string Desc { get; set; }
        public string Script { get; set; }
        public ActKind Kind { get; set; } = ActKind.Cmd;
        public Risk Risk { get; set; } = Risk.Safe;
        public bool Admin { get; set; }
        public ActParam[] Params { get; set; } = new ActParam[0];

        /// <summary>Grisée et cadenassée : le clic reste possible, il propose la relance en administrateur.</summary>
        public bool Locked => Admin && !Elevation.IsAdmin;

        /// <summary>Icône de la tuile, pour les outils mis en avant.</summary>
        public string Glyph { get; set; }

        // Une console ouverte n'est pas « lecture seule » : on peut tout y modifier, hors de Vigie.
        public string RiskLabel => Risk == Risk.Safe ? (Kind == ActKind.Launch ? "Outil Windows" : "Lecture seule") : Risk == Risk.Caution ? "Modifie le système" : "Sensible";

        public string Verb => Kind == ActKind.Launch ? "Ouvrir" : "Lancer";

        /// <summary>Conséquences concrètes de l'action, pour l'info-bulle à côté du bouton Lancer.</summary>
        public string Impact => ActionNotes.Impact(this);
    }

    public sealed class ActionCategory
    {
        public string Name { get; set; }
        public string Glyph { get; set; }
    }

    public sealed class EssentialGroup
    {
        public string Name { get; set; }
        public List<ToolAction> Items { get; set; }
    }

    /// <summary>Point d'entrée unique pour lancer une action : paramètres, confirmation, élévation, traçage.</summary>
    public static class ActionRunner
    {
        // Liste blanche : ces valeurs finissent dans une ligne de commande, jamais de méta-caractères shell.
        private static readonly Regex SafeParam = new Regex(@"^[\p{L}\p{N} _.:\\/@\-]{1,200}$", RegexOptions.Compiled);

        public static async Task<JournalEntry> Execute(ToolAction a)
        {
            if (a.Admin && !Elevation.IsAdmin)
            {
                var up = await Dlg.Confirm("Droits administrateur requis",
                    "« " + a.Title + " » doit tourner en administrateur. Relancer Vigie avec élévation ?", "Relancer", Risk.Caution);
                if (up && !Elevation.Relaunch(Nav.CurrentId))
                {
                    Toast.Show("Élévation refusée.", ToastKind.Warn);
                }
                return null;
            }

            var script = a.Script;
            foreach (var p in a.Params)
            {
                var v = await Dlg.Prompt(a.Title, p.Label, p.Default);
                if (v == null)
                {
                    return null;
                }
                v = v.Trim();
                if (!SafeParam.IsMatch(v))
                {
                    Toast.Show("Valeur refusée : caractères non autorisés.", ToastKind.Error);
                    return null;
                }
                script = script.Replace("{" + p.Key + "}", v);
            }

            if (a.Risk == Risk.Danger &&
                !await Dlg.Confirm(a.Title, a.Desc + "\n\nCette action est sensible. Continuer ?", "Exécuter", Risk.Danger))
            {
                return null;
            }

            if (a.Kind == ActKind.Launch)
            {
                Launch(script);
                Journal.Note("Ouvert : " + a.Title, script);
                return null;
            }

            return await Stream(a.Title, a.Kind, script);
        }

        /// <summary>Lance un script hors catalogue en le traçant dans la Boîte noire.</summary>
        public static async Task<JournalEntry> Stream(string title, ActKind kind, string script)
        {
            var e = Journal.Begin(title, true);
            e.Append("> " + script);
            var r = kind == ActKind.Ps
                ? await Sh.Ps(script, e.Append, e.Cancel.Token)
                : await Sh.Cmd(script, e.Append, e.Cancel.Token);

            e.Append(r.Canceled ? "— interrompu —" : "— terminé, code " + r.Code + " —");
            e.Level = r.Canceled ? JournalLevel.Warning : r.Ok ? JournalLevel.Success : JournalLevel.Error;
            Toast.Show((r.Ok ? "Terminé : " : r.Canceled ? "Interrompu : " : "Échec : ") + title,
                r.Ok ? ToastKind.Success : ToastKind.Warn);
            return e;
        }

        private static void Launch(string target)
        {
            try
            {
                var m = Regex.Match(target, "^(\\S+)\\s+(.*)$");
                var psi = m.Success && !target.Contains("://")
                    ? new ProcessStartInfo(Sh.Locate(m.Groups[1].Value), m.Groups[2].Value)
                    : new ProcessStartInfo(Sh.Locate(target));
                psi.UseShellExecute = true;
                Process.Start(psi);
            }
            catch (Exception ex)
            {
                Toast.Show("Impossible d'ouvrir : " + ex.Message, ToastKind.Error);
            }
        }

        public static ToolAction Find(string id) => ActionCatalog.All.FirstOrDefault(x => x.Id == id);
    }
}
