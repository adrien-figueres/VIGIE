using System;
using System.Text;
using System.Text.RegularExpressions;

namespace Vigie.Core.Term
{
    /// <summary>
    /// Surbrillance des mots-clés à l'affichage, façon MobaXterm : erreurs, avertissements, succès, adresses, liens, dates.
    /// Seul le texte sans couleur est touché : ce que le serveur colore lui-même (ls, git, journalctl) reste tel quel.
    /// Rien n'est écrit dans la grille, la copie rend donc le texte reçu.
    /// </summary>
    public static class TermHighlight
    {
        public enum Role : byte { None, Error, Warn, Ok, Address, Link, Date }

        private const RegexOptions Opts = RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture;

        // Ordre de priorité : une case déjà marquée ne l'est pas deux fois (un lien contenant « error » reste un lien).
        private static readonly (Regex Rx, Role Role)[] Rules =
        {
            (new Regex(@"\b(?:https?|ftp)://[^\s'""<>`]+", Opts | RegexOptions.IgnoreCase), Role.Link),
            (new Regex(@"(?<![\w.])(?:25[0-5]|2[0-4]\d|1?\d?\d)(?:\.(?:25[0-5]|2[0-4]\d|1?\d?\d)){3}(?:/\d{1,2}|:\d{1,5})?(?![\w.])", Opts), Role.Address),
            (new Regex(@"(?<![\w:.])(?:(?:[0-9a-f]{1,4}:){7}[0-9a-f]{1,4}|(?:[0-9a-f]{1,4}:){1,6}:(?:[0-9a-f]{1,4}(?::[0-9a-f]{1,4}){0,5})?|::(?:[0-9a-f]{1,4}(?::[0-9a-f]{1,4}){0,6}))(?:/\d{1,3})?(?![\w:])", Opts | RegexOptions.IgnoreCase), Role.Address),
            (new Regex(@"(?<![\w:])(?:[0-9a-f]{2}[:-]){5}[0-9a-f]{2}(?![\w:])", Opts | RegexOptions.IgnoreCase), Role.Address),
            (new Regex(@"\b\d{4}-\d{2}-\d{2}(?:[T ]\d{2}:\d{2}(?::\d{2}(?:[.,]\d+)?)?(?:Z|[+-]\d{2}:?\d{2})?)?\b|\b\d{2}:\d{2}:\d{2}\b", Opts), Role.Date),
            (new Regex(@"\b(?:errors?|err|fail(?:ed|ure|s)?|fatal|crit(?:ical)?|emerg(?:ency)?|alert|denied|refused|unreachable|panic|exception|traceback|segfault|timed?[ -]?out|invalid|not found|no such file or directory|cannot|can't|unable|inactive|dead|stopped|killed|abort(?:ed)?|corrupt(?:ed)?|erreur|échec|échoué|refusé|introuvable|impossible)\b", Opts | RegexOptions.IgnoreCase), Role.Error),
            (new Regex(@"\b(?:warn(?:ing|ings)?|deprecated|caution|retry(?:ing)?|degraded|pending|skipp(?:ed|ing)|notice|attention|avertissement)\b", Opts | RegexOptions.IgnoreCase), Role.Warn),
            (new Regex(@"\b(?:ok|okay|success(?:ful(?:ly)?)?|succeed(?:ed)?|done|passed|active|running|enabled|online|up|connected|listen(?:ing)?|established|accepted|completed?|ready|healthy|started|réussi|terminé|actif)\b", Opts | RegexOptions.IgnoreCase), Role.Ok),
        };

        /// <summary>Rôle de chaque case de la ligne. Les cases déjà colorées, inversées ou cachées n'en reçoivent pas.</summary>
        public static Role[] Mark(VtLine line, int n)
        {
            if (line == null || n <= 0)
            {
                return null;
            }
            var cells = line.Cells;
            n = Math.Min(n, cells.Length);

            // Une case, un caractère : les doubles largeurs et hors BMP sont remplacés pour garder l'alignement.
            var sb = new StringBuilder(n);
            var any = false;
            for (var i = 0; i < n; i++)
            {
                var c = cells[i].Code;
                var ch = c <= 0 ? ' ' : c > 0xFFFF ? '□' : (char)c;
                if (char.IsLetterOrDigit(ch))
                {
                    any = true;
                }
                sb.Append(ch);
            }
            if (!any)
            {
                return null;
            }
            var text = sb.ToString();

            Role[] roles = null;
            foreach (var (rx, role) in Rules)
            {
                for (var m = rx.Match(text); m.Success; m = m.NextMatch())
                {
                    var from = m.Index;
                    var to = m.Index + m.Length;
                    var free = true;
                    for (var i = from; i < to && free; i++)
                    {
                        if (!Plain(cells[i]) || (roles != null && roles[i] != Role.None))
                        {
                            free = false;
                        }
                    }
                    if (!free)
                    {
                        continue;
                    }
                    roles ??= new Role[n];
                    for (var i = from; i < to; i++)
                    {
                        roles[i] = role;
                    }
                }
            }
            return roles;
        }

        private static bool Plain(Cell c) =>
            c.Fg == VtColor.Default && c.Bg == VtColor.Default && (c.Attr & (CellAttr.Inverse | CellAttr.Hidden)) == 0;

        /// <summary>Index de palette ANSI de chaque rôle : suit le thème clair ou sombre comme les couleurs reçues.</summary>
        public static int PaletteIndex(Role r)
        {
            switch (r)
            {
                case Role.Error: return 1;
                case Role.Warn: return 3;
                case Role.Ok: return 2;
                case Role.Address: return 6;
                case Role.Link: return 4;
                case Role.Date: return 5;
                default: return -1;
            }
        }
    }
}
