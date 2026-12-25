using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;

namespace Vigie.Core.Code
{
    /// <summary>
    /// Formatage des fichiers de configuration et de documentation de l'Atelier : JSON, Markdown, INI, XML/XAML, YAML, CSS.
    /// Règle commune : jamais de perte de contenu. Chaque formateur ne touche qu'aux blancs (indentation, alignement,
    /// lignes vides, espaces de fin de ligne) et le résultat est revérifié contre l'original ; au moindre doute, il refuse et dit pourquoi.
    /// Entrée et sortie en fins de ligne « \n » (celles de l'éditeur, qui remet les CRLF à l'enregistrement).
    /// </summary>
    public static class Formatters
    {
        public enum Kind { None, Json, Markdown, Ini, Xml, Yaml, Css }

        private static readonly Dictionary<string, Kind> ByExt = new Dictionary<string, Kind>(StringComparer.OrdinalIgnoreCase)
        {
            [".json"] = Kind.Json, [".jsonc"] = Kind.Json, [".code-workspace"] = Kind.Json, [".webmanifest"] = Kind.Json,
            [".geojson"] = Kind.Json, [".har"] = Kind.Json, [".babelrc"] = Kind.Json, [".ipynb"] = Kind.Json,
            [".md"] = Kind.Markdown, [".markdown"] = Kind.Markdown, [".mdown"] = Kind.Markdown, [".mkd"] = Kind.Markdown,
            // Pas de .inf : un INF de pilote est couvert par la signature de son catalogue, le reformater la casserait.
            [".ini"] = Kind.Ini, [".cfg"] = Kind.Ini, [".conf"] = Kind.Ini, [".editorconfig"] = Kind.Ini, [".desktop"] = Kind.Ini,
            [".xml"] = Kind.Xml, [".xaml"] = Kind.Xml, [".csproj"] = Kind.Xml, [".vbproj"] = Kind.Xml, [".fsproj"] = Kind.Xml,
            [".vcxproj"] = Kind.Xml, [".props"] = Kind.Xml, [".targets"] = Kind.Xml, [".config"] = Kind.Xml, [".resx"] = Kind.Xml,
            [".nuspec"] = Kind.Xml, [".svg"] = Kind.Xml, [".xsd"] = Kind.Xml, [".xsl"] = Kind.Xml, [".xslt"] = Kind.Xml,
            [".manifest"] = Kind.Xml, [".plist"] = Kind.Xml, [".wxs"] = Kind.Xml, [".ps1xml"] = Kind.Xml, [".pubxml"] = Kind.Xml,
            [".yml"] = Kind.Yaml, [".yaml"] = Kind.Yaml,
            [".css"] = Kind.Css, [".scss"] = Kind.Css, [".less"] = Kind.Css,
        };

        public static Kind KindOf(string fileName)
        {
            if (string.IsNullOrEmpty(fileName))
            {
                return Kind.None;
            }
            var name = Path.GetFileName(fileName);
            if (name.Equals(".editorconfig", StringComparison.OrdinalIgnoreCase))
            {
                return Kind.Ini;
            }
            if (name.Equals(".babelrc", StringComparison.OrdinalIgnoreCase))
            {
                return Kind.Json;
            }
            return ByExt.TryGetValue(Path.GetExtension(name), out var k) ? k : Kind.None;
        }

        public static bool CanFormat(string fileName) => KindOf(fileName) != Kind.None;

        /// <summary>Nom court du format, pour une infobulle (« Formater le JSON »).</summary>
        public static string LabelOf(string fileName)
        {
            switch (KindOf(fileName))
            {
                case Kind.Json: return "JSON";
                case Kind.Markdown: return "Markdown";
                case Kind.Ini: return "INI";
                case Kind.Xml: return Path.GetExtension(fileName).Equals(".xaml", StringComparison.OrdinalIgnoreCase) ? "XAML" : "XML";
                case Kind.Yaml: return "YAML";
                case Kind.Css: return "CSS";
                default: return null;
            }
        }

        /// <summary>
        /// Formate <paramref name="text"/> selon le type de <paramref name="fileName"/>.
        /// <paramref name="indent"/> (XML, CSS) : unité d'indentation, sinon celle par défaut du format. Le JSON est toujours en 2 espaces.
        /// Renvoie false avec un message en français si le texte est invalide ou si le formatage risquerait de perdre du contenu.
        /// </summary>
        public static bool TryFormat(string fileName, string text, out string result, out string error, string indent = null)
        {
            result = null;
            error = null;
            text = (text ?? "").Replace("\r\n", "\n").Replace('\r', '\n');
            var kind = KindOf(fileName);
            if (kind == Kind.None)
            {
                error = "aucun formateur pour ce type de fichier.";
                return false;
            }
            if (text.Trim().Length == 0)
            {
                error = "le fichier est vide.";
                return false;
            }
            try
            {
                string res;
                switch (kind)
                {
                    case Kind.Json:
                        res = Json.Format(text);
                        break;
                    case Kind.Markdown:
                        res = Markdown.Format(text);
                        break;
                    case Kind.Ini:
                        res = Ini.Format(text, Path.GetExtension(fileName).Equals(".cfg", StringComparison.OrdinalIgnoreCase));
                        break;
                    case Kind.Xml:
                        res = Xml.Format(text, indent ?? XmlDefaultIndent(fileName));
                        break;
                    case Kind.Yaml:
                        res = Yaml.Format(text);
                        break;
                    case Kind.Css:
                        res = Css.Format(text, indent ?? "  ", !Path.GetExtension(fileName).Equals(".css", StringComparison.OrdinalIgnoreCase));
                        break;
                    default: throw new Refuse("format inconnu.");
                }
                result = res;
                return true;
            }
            catch (Refuse r)
            {
                error = r.Message;
                return false;
            }
        }

        private static string XmlDefaultIndent(string fileName)
        {
            switch (Path.GetExtension(fileName).ToLowerInvariant())
            {
                case ".xaml": case ".csproj": case ".vbproj": case ".fsproj": case ".vcxproj": case ".props": case ".targets": case ".resx": case ".pubxml": return "    ";
                default: return "  ";
            }
        }

        /// <summary>Refus motivé : le message est montré tel quel à l'utilisateur.</summary>
        private sealed class Refuse : Exception
        {
            public Refuse(string message) : base(message) { }
            public Refuse(int line, int col, string message) : base("ligne " + line + ", colonne " + col + " : " + message) { }
        }

        /// <summary>Tous les caractères hors blancs, dans l'ordre : le formatage ne doit jamais les changer.</summary>
        private static string Ink(string s, string alsoIgnore = "")
        {
            var sb = new StringBuilder(s.Length);
            foreach (var c in s)
            {
                if (!char.IsWhiteSpace(c) && alsoIgnore.IndexOf(c) < 0)
                {
                    sb.Append(c);
                }
            }
            return sb.ToString();
        }

        private static void CheckInk(string before, string after, string what, string alsoIgnore = "")
        {
            if (Ink(before, alsoIgnore) != Ink(after, alsoIgnore))
            {
                throw new Refuse("le formatage " + what + " aurait modifié du contenu ; rien n'a été changé.");
            }
        }

        /// <summary>Largeur d'affichage en colonnes de texte (caractères larges d'Asie et émojis : 2, accents combinants : 0).</summary>
        internal static int DisplayWidth(string s)
        {
            var w = 0;
            for (var i = 0; i < s.Length; i++)
            {
                int cp = s[i];
                if (char.IsHighSurrogate(s[i]) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
                {
                    cp = char.ConvertToUtf32(s[i], s[i + 1]);
                    i++;
                }
                if (cp == 0x200D || (cp >= 0xFE00 && cp <= 0xFE0F))
                {
                    continue;
                }
                if (cp < 0x10000)
                {
                    var cat = CharUnicodeInfo.GetUnicodeCategory((char)cp);
                    if (cat == UnicodeCategory.NonSpacingMark || cat == UnicodeCategory.EnclosingMark || cat == UnicodeCategory.Format)
                    {
                        continue;
                    }
                }
                var wide = (cp >= 0x1100 && cp <= 0x115F) || (cp >= 0x2E80 && cp <= 0xA4CF) || (cp >= 0xAC00 && cp <= 0xD7A3)
                    || (cp >= 0xF900 && cp <= 0xFAFF) || (cp >= 0xFE30 && cp <= 0xFE4F) || (cp >= 0xFF00 && cp <= 0xFF60)
                    || (cp >= 0xFFE0 && cp <= 0xFFE6) || (cp >= 0x1F300 && cp <= 0x1FAFF) || (cp >= 0x20000 && cp <= 0x3FFFD);
                w += wide ? 2 : 1;
            }
            return w;
        }

        private static string Pad(string s, int width) => s + new string(' ', Math.Max(0, width - DisplayWidth(s)));

        // =====================================================================
        // JSON : jetons recopiés tels quels (nombres, chaînes, échappements), seuls les blancs changent.
        // Commentaires // et /* */ tolérés (settings.json, tsconfig.json…) et conservés à leur place.
        // =====================================================================

        private static class Json
        {
            private enum T { LBrace, RBrace, LBrack, RBrack, Colon, Comma, Str, Num, Lit, LineComment, BlockComment }

            private sealed class Tok
            {
                public T Type;
                public string Text;
                public int Line, Col;
                public bool NewLineBefore; // un saut de ligne le précède dans le source
            }

            private static readonly Regex Number = new Regex(@"\G-?(?:0|[1-9][0-9]*)(?:\.[0-9]+)?(?:[eE][+-]?[0-9]+)?", RegexOptions.Compiled);

            private static List<Tok> Lex(string s)
            {
                var list = new List<Tok>();
                int i = 0, line = 1, lineStart = 0;
                var nl = true;
                while (i < s.Length)
                {
                    var c = s[i];
                    if (c == '\n')
                    {
                        i++;
                        line++;
                        lineStart = i;
                        nl = true;
                        continue;
                    }
                    if (c == ' ' || c == '\t' || c == '\r' || c == '\uFEFF')
                    {
                        i++;
                        continue;
                    }
                    var tok = new Tok { Line = line, Col = i - lineStart + 1, NewLineBefore = nl };
                    nl = false;
                    var start = i;
                    switch (c)
                    {
                        case '{':
                            tok.Type = T.LBrace;
                            i++;
                            break;
                        case '}':
                            tok.Type = T.RBrace;
                            i++;
                            break;
                        case '[':
                            tok.Type = T.LBrack;
                            i++;
                            break;
                        case ']':
                            tok.Type = T.RBrack;
                            i++;
                            break;
                        case ':':
                            tok.Type = T.Colon;
                            i++;
                            break;
                        case ',':
                            tok.Type = T.Comma;
                            i++;
                            break;
                        case '"':
                            tok.Type = T.Str;
                            i++;
                            while (true)
                            {
                                if (i >= s.Length || s[i] == '\n')
                                {
                                    throw new Refuse(tok.Line, tok.Col, "chaîne non fermée (guillemet \" manquant).");
                                }
                                var d = s[i];
                                if (d == '"')
                                {
                                    i++;
                                    break;
                                }
                                if (d < 0x20)
                                {
                                    throw new Refuse(line, i - lineStart + 1, "caractère de contrôle dans une chaîne (à écrire en \\u00XX).");
                                }
                                if (d == '\\')
                                {
                                    if (i + 1 >= s.Length)
                                    {
                                        throw new Refuse(line, i - lineStart + 1, "échappement incomplet.");
                                    }
                                    var e = s[i + 1];
                                    if (e == 'u')
                                    {
                                        if (i + 6 > s.Length || !s.Substring(i + 2, 4).All(Uri.IsHexDigit))
                                        {
                                            throw new Refuse(line, i - lineStart + 1, "échappement \\u incomplet (4 chiffres hexadécimaux attendus).");
                                        }
                                        i += 6;
                                        continue;
                                    }
                                    if ("\"\\/bfnrt".IndexOf(e) < 0)
                                    {
                                        throw new Refuse(line, i - lineStart + 1, "échappement \\" + e + " invalide en JSON.");
                                    }
                                    i += 2;
                                    continue;
                                }
                                i++;
                            }
                            break;
                        case '/':
                            if (i + 1 < s.Length && s[i + 1] == '/')
                            {
                                tok.Type = T.LineComment;
                                var end = s.IndexOf('\n', i);
                                i = end < 0 ? s.Length : end;
                                break;
                            }
                            if (i + 1 < s.Length && s[i + 1] == '*')
                            {
                                tok.Type = T.BlockComment;
                                var end = s.IndexOf("*/", i + 2, StringComparison.Ordinal);
                                if (end < 0)
                                {
                                    throw new Refuse(tok.Line, tok.Col, "commentaire /* non fermé.");
                                }
                                for (var k = i; k < end; k++)
                                {
                                    if (s[k] == '\n')
                                    {
                                        line++;
                                        lineStart = k + 1;
                                    }
                                }
                                i = end + 2;
                                break;
                            }
                            throw new Refuse(tok.Line, tok.Col, "caractère « / » inattendu.");
                        default:
                            if (c == '-' || (c >= '0' && c <= '9'))
                            {
                                var m = Number.Match(s, i);
                                if (!m.Success || m.Length == 0)
                                {
                                    throw new Refuse(tok.Line, tok.Col, "nombre invalide.");
                                }
                                i += m.Length;
                                if (i < s.Length && (char.IsLetterOrDigit(s[i]) || s[i] == '.'))
                                {
                                    throw new Refuse(tok.Line, tok.Col, "nombre invalide (zéro en tête, point ou lettre en trop ?).");
                                }
                                tok.Type = T.Num;
                                break;
                            }
                            if (char.IsLetter(c))
                            {
                                while (i < s.Length && char.IsLetterOrDigit(s[i]))
                                {
                                    i++;
                                }
                                var word = s.Substring(start, i - start);
                                if (word != "true" && word != "false" && word != "null")
                                {
                                    throw new Refuse(tok.Line, tok.Col, "« " + word + " » inattendu (seuls true, false et null sont permis, et les clés vont entre guillemets).");
                                }
                                tok.Type = T.Lit;
                                break;
                            }
                            if (c == '\'')
                            {
                                throw new Refuse(tok.Line, tok.Col, "apostrophe : les chaînes JSON vont entre guillemets doubles.");
                            }
                            throw new Refuse(tok.Line, tok.Col, "caractère « " + c + " » inattendu.");
                    }
                    tok.Text = s.Substring(start, i - start);
                    list.Add(tok);
                }
                return list;
            }

            /// <summary>Vérifie la grammaire (commentaires ignorés) et signale la première erreur avec sa position.</summary>
            private sealed class Checker
            {
                private readonly List<Tok> _t;
                private int _i;
                private readonly Tok _end;
                public Checker(List<Tok> all, int lastLine, int lastCol)
                {
                    _t = all.Where(x => x.Type != T.LineComment && x.Type != T.BlockComment).ToList();
                    _end = new Tok { Line = lastLine, Col = lastCol, Text = "fin du fichier" };
                }
                private Tok Peek => _i < _t.Count ? _t[_i] : null;
                private Tok Next()
                {
                    var t = Peek ?? throw new Refuse(_end.Line, _end.Col, "fin du fichier inattendue (accolade ou crochet non fermé ?).");
                    _i++;
                    return t;
                }

                public void Run()
                {
                    if (_t.Count == 0)
                    {
                        throw new Refuse("aucune valeur JSON.");
                    }
                    Value(0);
                    if (Peek != null)
                    {
                        throw new Refuse(Peek.Line, Peek.Col, "contenu après la fin de la valeur JSON (« " + Short(Peek.Text) + " »).");
                    }
                }

                private void Value(int depth)
                {
                    if (depth > 512)
                    {
                        throw new Refuse("imbrication trop profonde.");
                    }
                    var t = Next();
                    switch (t.Type)
                    {
                        case T.Str: case T.Num: case T.Lit: return;
                        case T.LBrace:
                            if (Peek?.Type == T.RBrace)
                            {
                                _i++;
                                return;
                            }
                            while (true)
                            {
                                var k = Next();
                                if (k.Type == T.RBrace)
                                {
                                    throw new Refuse(k.Line, k.Col, "virgule en trop avant « } ».");
                                }
                                if (k.Type != T.Str)
                                {
                                    throw new Refuse(k.Line, k.Col, "clé attendue entre guillemets, « " + Short(k.Text) + " » trouvé.");
                                }
                                var colon = Next();
                                if (colon.Type != T.Colon)
                                {
                                    throw new Refuse(colon.Line, colon.Col, "« : » attendu après la clé " + k.Text + ".");
                                }
                                Value(depth + 1);
                                var sep = Next();
                                if (sep.Type == T.RBrace)
                                {
                                    return;
                                }
                                if (sep.Type != T.Comma)
                                {
                                    throw new Refuse(sep.Line, sep.Col, "« , » ou « } » attendu, « " + Short(sep.Text) + " » trouvé (virgule oubliée ?).");
                                }
                            }
                        case T.LBrack:
                            if (Peek?.Type == T.RBrack)
                            {
                                _i++;
                                return;
                            }
                            while (true)
                            {
                                if (Peek?.Type == T.RBrack)
                                {
                                    throw new Refuse(Peek.Line, Peek.Col, "virgule en trop avant « ] ».");
                                }
                                Value(depth + 1);
                                var sep = Next();
                                if (sep.Type == T.RBrack)
                                {
                                    return;
                                }
                                if (sep.Type != T.Comma)
                                {
                                    throw new Refuse(sep.Line, sep.Col, "« , » ou « ] » attendu, « " + Short(sep.Text) + " » trouvé (virgule oubliée ?).");
                                }
                            }
                        default:
                            throw new Refuse(t.Line, t.Col, "valeur attendue, « " + Short(t.Text) + " » trouvé.");
                    }
                }
            }

            private static string Short(string s) => s.Length > 24 ? s.Substring(0, 24) + "…" : s;

            public static string Format(string text)
            {
                var toks = Lex(text);
                var lines = text.Split('\n');
                new Checker(toks, lines.Length, lines[lines.Length - 1].Length + 1).Run();

                const string unit = "  ";
                var sb = new StringBuilder(text.Length + text.Length / 4);
                var depth = 0;
                var pendingBreak = false; // le prochain élément commence sur une nouvelle ligne
                var lineIsEmpty = true;
                void Break()
                {
                    if (sb.Length > 0)
                    {
                        sb.Append('\n');
                    }
                    for (var k = 0; k < depth; k++)
                    {
                        sb.Append(unit);
                    }
                    pendingBreak = false;
                    lineIsEmpty = true;
                }
                void Put(string s)
                {
                    sb.Append(s);
                    lineIsEmpty = false;
                }

                for (var i = 0; i < toks.Count; i++)
                {
                    var t = toks[i];
                    if (t.Type == T.LineComment || t.Type == T.BlockComment)
                    {
                        var body = t.Type == T.BlockComment ? ReindentBlockComment(t.Text, depth, unit) : t.Text.TrimEnd();
                        if (!t.NewLineBefore && sb.Length > 0)
                        {
                            Put(" " + body);  // commentaire en fin de ligne : reste derrière son élément
                        }
                        else
                        {
                            if (!lineIsEmpty || sb.Length > 0)
                            {
                                Break();
                            }
                            Put(body);
                        }
                        if (t.Type == T.LineComment || NextOnNewLine(toks, i))
                        {
                            pendingBreak = true;
                        }
                        else if (i + 1 < toks.Count)
                        {
                            Put(" ");
                        }
                        continue;
                    }
                    switch (t.Type)
                    {
                        case T.LBrace:
                        case T.LBrack:
                            if (pendingBreak)
                            {
                                Break();
                            }
                            Put(t.Text);
                            var close = t.Type == T.LBrace ? T.RBrace : T.RBrack;
                            if (i + 1 < toks.Count && toks[i + 1].Type == close)
                            {
                                Put(toks[i + 1].Text);
                                i++;
                                break;
                            }
                            depth++;
                            pendingBreak = true;
                            break;
                        case T.RBrace:
                        case T.RBrack:
                            depth--;
                            Break();
                            Put(t.Text);
                            break;
                        case T.Comma:
                            Put(",");
                            pendingBreak = true;
                            break;
                        case T.Colon:
                            Put(": ");
                            break;
                        default:
                            if (pendingBreak)
                            {
                                Break();
                            }
                            Put(t.Text);
                            break;
                    }
                }
                sb.Append('\n');
                var res = sb.ToString();

                // Revérification : mêmes jetons, dans le même ordre.
                var again = Lex(res);
                if (again.Count != toks.Count || again.Where((x, k) => x.Type != toks[k].Type || (x.Type != T.BlockComment && x.Text != toks[k].Text)).Any())
                {
                    throw new Refuse("le formatage JSON aurait modifié du contenu ; rien n'a été changé.");
                }
                CheckInk(text.Replace("\uFEFF", ""), res, "JSON");
                return res;
            }

            private static bool NextOnNewLine(List<Tok> toks, int i) => i + 1 < toks.Count && toks[i + 1].NewLineBefore;

            /// <summary>Un commentaire /* */ sur plusieurs lignes : ses lignes suivantes gardent leur texte, l'indentation suit la profondeur.</summary>
            private static string ReindentBlockComment(string c, int depth, string unit)
            {
                if (c.IndexOf('\n') < 0)
                {
                    return c;
                }
                var parts = c.Split('\n');
                var pad = string.Concat(Enumerable.Repeat(unit, depth));
                for (var k = 1; k < parts.Length; k++)
                {
                    var p = parts[k].TrimStart(' ', '\t');
                    parts[k] = p.Length == 0 ? "" : pad + (p.StartsWith("*", StringComparison.Ordinal) ? " " : unit) + p;
                }
                return string.Join("\n", parts.Select(p => p.TrimEnd()));
            }
        }

        // =====================================================================
        // Markdown : normalisation légère, rien n'est réécrit dans le texte lui-même.
        // Blocs de code, HTML et en-tête YAML intouchés ; retours à la ligne durs (deux espaces) conservés.
        // =====================================================================

        private static class Markdown
        {
            private static readonly Regex Fence = new Regex(@"^( {0,3})(`{3,}|~{3,})(.*)$", RegexOptions.Compiled);
            private static readonly Regex Atx = new Regex(@"^(#{1,6})(?:[ \t]+(.*?))?[ \t]*$", RegexOptions.Compiled);
            private static readonly Regex Closing = new Regex(@"(?:^|[ \t]+)#+$", RegexOptions.Compiled);
            private static readonly Regex Bullet = new Regex(@"^([-*+])[ \t]+\S", RegexOptions.Compiled);
            private static readonly Regex Item = new Regex(@"^ {0,3}(?:[-*+]|\d{1,9}[.)])(?:[ \t]|$)", RegexOptions.Compiled);
            private static readonly Regex Hr = new Regex(@"^ {0,3}([-*_])(?:[ \t]*\1){2,}[ \t]*$", RegexOptions.Compiled);
            private static readonly Regex Delim = new Regex(@"^ {0,3}\|?[ \t]*:?-+:?[ \t]*(?:\|[ \t]*:?-+:?[ \t]*)*\|?[ \t]*$", RegexOptions.Compiled);
            private static readonly Regex HtmlStart = new Regex(@"^ {0,3}<(?:[A-Za-z/!?])", RegexOptions.Compiled);
            private static readonly Regex HtmlRaw = new Regex(@"^ {0,3}<(pre|script|style|textarea)(?:[\s>]|$)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
            private static readonly Regex Setext = new Regex(@"^ {0,3}(?:=+|-+)[ \t]*$", RegexOptions.Compiled);

            private static bool Blank(string l) => l.Trim().Length == 0;
            private static bool CodeIndent(string l) => l.StartsWith("\t", StringComparison.Ordinal) || l.StartsWith("    ", StringComparison.Ordinal);

            public static string Format(string text)
            {
                var src = text.Split('\n');
                var outp = new List<string>(src.Length + 16);
                var i = 0;

                // En-tête YAML (Jekyll, Hugo…) : recopié tel quel.
                if (src.Length > 1 && src[0].TrimEnd() == "---")
                {
                    var end = -1;
                    for (var k = 1; k < src.Length; k++)
                    {
                        if (src[k].TrimEnd() == "---" || src[k].TrimEnd() == "...")
                        {
                            end = k;
                            break;
                        }
                    }
                    if (end > 0)
                    {
                        for (var k = 0; k <= end; k++)
                        {
                            outp.Add(src[k]);
                        }
                        i = end + 1;
                    }
                }

                var blankAfter = false;   // une ligne vide doit suivre (après un titre)
                var listSinceBlank = false;
                void Add(string l)
                {
                    if (blankAfter && !Blank(l) && outp.Count > 0 && !Blank(outp[outp.Count - 1]))
                    {
                        outp.Add("");
                    }
                    blankAfter = false;
                    if (Blank(l))
                    {
                        listSinceBlank = false;
                        if (outp.Count == 0 || Blank(outp[outp.Count - 1]))
                        {
                            return;
                        }
                        outp.Add("");
                        return;
                    }
                    outp.Add(l);
                }
                void EnsureBlankBefore()
                {
                    if (outp.Count > 0 && !Blank(outp[outp.Count - 1]))
                    {
                        outp.Add("");
                    }
                }

                for (; i < src.Length; i++)
                {
                    var line = src[i];
                    var prev = outp.Count > 0 ? outp[outp.Count - 1] : "";

                    // Bloc de code délimité : verbatim jusqu'à la clôture.
                    var f = Fence.Match(line);
                    if (f.Success && !(f.Groups[2].Value[0] == '`' && f.Groups[3].Value.Contains("`")))
                    {
                        var ch = f.Groups[2].Value[0];
                        var len = f.Groups[2].Value.Length;
                        Add(line.TrimEnd());
                        var closer = new Regex("^ {0,3}" + Regex.Escape(new string(ch, len)) + Regex.Escape(ch.ToString()) + "*[ \\t]*$");
                        for (i++; i < src.Length; i++)
                        {
                            if (closer.IsMatch(src[i]))
                            {
                                outp.Add(src[i].TrimEnd());
                                break;
                            }
                            outp.Add(src[i]);
                        }
                        continue;
                    }

                    // Code indenté (après une ligne vide) : verbatim.
                    if (CodeIndent(line) && !Blank(line) && Blank(prev) && !InListItem(outp))
                    {
                        for (; i < src.Length && (CodeIndent(src[i]) || Blank(src[i])); i++)
                        {
                            if (Blank(src[i]) && (i + 1 >= src.Length || !CodeIndent(src[i + 1]) || Blank(src[i + 1])))
                            {
                                break;
                            }
                            outp.Add(src[i]);
                        }
                        i--;
                        continue;
                    }

                    // HTML : verbatim (jusqu'à la balise fermante pour <pre>, <script>, <style>, <textarea> ; sinon jusqu'à la ligne vide).
                    if (HtmlStart.IsMatch(line))
                    {
                        var raw = HtmlRaw.Match(line);
                        if (raw.Success)
                        {
                            var close = "</" + raw.Groups[1].Value.ToLowerInvariant() + ">";
                            Add(src[i]);
                            if (!src[i].ToLowerInvariant().Contains(close))
                            {
                                for (i++; i < src.Length; i++)
                                {
                                    outp.Add(src[i]);
                                    if (src[i].ToLowerInvariant().Contains(close))
                                    {
                                        break;
                                    }
                                }
                            }
                        }
                        else
                        {
                            Add(src[i]);
                            for (i++; i < src.Length && !Blank(src[i]); i++)
                            {
                                outp.Add(src[i]);
                            }
                        }
                        if (i < src.Length && Blank(src[i]))
                        {
                            i--;
                        }
                        blankAfter = false;
                        continue;
                    }

                    // Titre ATX : « #Titre ## » → « # Titre », une ligne vide autour.
                    var h = Atx.Match(line);
                    if (h.Success)
                    {
                        var content = h.Groups[2].Value;
                        var stripped = Closing.Replace(content, "").TrimEnd();
                        if (stripped.EndsWith("\\", StringComparison.Ordinal))
                        {
                            stripped = content.TrimEnd(); // « \# » final : pas une clôture
                        }
                        EnsureBlankBefore();
                        outp.Add(stripped.Length == 0 ? h.Groups[1].Value : h.Groups[1].Value + " " + stripped);
                        blankAfter = true;
                        listSinceBlank = false;
                        continue;
                    }

                    // Tableau : colonnes alignées.
                    if (line.Contains("|") && !CodeIndent(line) && i + 1 < src.Length && Delim.IsMatch(src[i + 1]) && !line.TrimStart().StartsWith(">", StringComparison.Ordinal))
                    {
                        var end = i + 2;
                        while (end < src.Length && !Blank(src[end]) && src[end].Contains("|"))
                        {
                            end++;
                        }
                        var table = Table(src, i, end);
                        if (table != null)
                        {
                            foreach (var l in table)
                            {
                                Add(l);
                            }
                            i = end - 1;
                            continue;
                        }
                        // Doute : on recopie le tableau en ôtant seulement les blancs de fin de ligne.
                        for (var k = i; k < end; k++)
                        {
                            Add(TrimEnd(src[k], k + 1 < src.Length ? src[k + 1] : ""));
                        }
                        i = end - 1;
                        continue;
                    }

                    // Liste à puces juste après un paragraphe : une ligne vide avant (même rendu, source plus lisible).
                    if (Bullet.IsMatch(line) && !Hr.IsMatch(line) && !listSinceBlank && !Blank(prev) && IsParagraphLine(prev))
                    {
                        EnsureBlankBefore();
                    }
                    if (Item.IsMatch(line) && !Hr.IsMatch(line))
                    {
                        listSinceBlank = true;
                    }

                    Add(TrimEnd(line, i + 1 < src.Length ? src[i + 1] : ""));
                }

                while (outp.Count > 0 && Blank(outp[outp.Count - 1]))
                {
                    outp.RemoveAt(outp.Count - 1);
                }
                var res = string.Join("\n", outp) + "\n";
                CheckInk(text, res, "Markdown", "-|:#");
                return res;
            }

            private static bool InListItem(List<string> outp)
            {
                // Une ligne indentée après une ligne vide dans une liste est une suite d'élément, pas du code.
                for (var k = outp.Count - 1; k >= 0; k--)
                {
                    var l = outp[k];
                    if (Blank(l))
                    {
                        continue;
                    }
                    return Item.IsMatch(l) || (l.StartsWith(" ", StringComparison.Ordinal) || l.StartsWith("\t", StringComparison.Ordinal));
                }
                return false;
            }

            /// <summary>Ligne de paragraphe ordinaire, à la marge (pas un titre, une liste, une citation, un tableau…).</summary>
            private static bool IsParagraphLine(string l)
            {
                if (Blank(l) || l.StartsWith(" ", StringComparison.Ordinal) || l.StartsWith("\t", StringComparison.Ordinal))
                {
                    return false;
                }
                var t = l.TrimStart();
                return !(t.StartsWith("#", StringComparison.Ordinal) || t.StartsWith(">", StringComparison.Ordinal) || t.StartsWith("|", StringComparison.Ordinal) || t.StartsWith("<", StringComparison.Ordinal) || t.StartsWith("```", StringComparison.Ordinal) || t.StartsWith("~~~", StringComparison.Ordinal)
                    || Item.IsMatch(l) || Hr.IsMatch(l) || Setext.IsMatch(l) || l.Contains("|"));
            }

            /// <summary>Blancs de fin de ligne ôtés, sauf le retour à la ligne dur (deux espaces devant une ligne de texte).</summary>
            private static string TrimEnd(string line, string next)
            {
                var t = line.TrimEnd();
                if (t.Length == 0)
                {
                    return "";
                }
                var trailing = line.Substring(t.Length);
                // Retour dur seulement au milieu d'un paragraphe : devant un titre, une liste, un bloc… il ne fait rien.
                var continues = !Blank(next) && (IsParagraphLine(next) || ((next.StartsWith(" ", StringComparison.Ordinal) || next.StartsWith("\t", StringComparison.Ordinal)) && !Item.IsMatch(next)));
                if (trailing.StartsWith("  ", StringComparison.Ordinal) && continues && !trailing.Contains("\t") && !Atx.IsMatch(line))
                {
                    return t + "  ";
                }
                return t;
            }

            /// <summary>Découpe une ligne de tableau sur les « | » non échappés. Les cellules sont rognées.</summary>
            private static List<string> Cells(string line)
            {
                var t = line.Trim();
                if (t.StartsWith("|", StringComparison.Ordinal))
                {
                    t = t.Substring(1);
                }
                if (t.EndsWith("|", StringComparison.Ordinal) && !t.EndsWith("\\|", StringComparison.Ordinal))
                {
                    t = t.Substring(0, t.Length - 1);
                }
                var cells = new List<string>();
                var sb = new StringBuilder();
                for (var k = 0; k < t.Length; k++)
                {
                    if (t[k] == '\\' && k + 1 < t.Length)
                    {
                        sb.Append(t[k]).Append(t[k + 1]);
                        k++;
                        continue;
                    }
                    if (t[k] == '|')
                    {
                        cells.Add(sb.ToString().Trim());
                        sb.Clear();
                        continue;
                    }
                    sb.Append(t[k]);
                }
                cells.Add(sb.ToString().Trim());
                return cells;
            }

            private static List<string> Table(string[] src, int start, int end)
            {
                // Une ligne non vide juste après, sans « | », serait encore une ligne du tableau en GFM : on n'y touche pas.
                if (end < src.Length && !Blank(src[end]) && IsParagraphLine(src[end]))
                {
                    return null;
                }
                // Indenté (dans une liste, par exemple) ou dans une citation : le désindenter le sortirait de son bloc.
                for (var k = start; k < end; k++)
                {
                    if (src[k].StartsWith(" ", StringComparison.Ordinal) || src[k].StartsWith("\t", StringComparison.Ordinal) || src[k].StartsWith(">", StringComparison.Ordinal))
                    {
                        return null;
                    }
                }
                if (!src[start + 1].Contains("|"))
                {
                    return null;
                }
                var header = Cells(src[start]);
                var delim = Cells(src[start + 1]);
                if (header.Count != delim.Count)
                {
                    return null;
                }
                var rows = new List<List<string>>();
                for (var k = start + 2; k < end; k++)
                {
                    var r = Cells(src[k]);
                    if (r.Count > header.Count)
                    {
                        return null; // cellules en trop : GFM les ignore, on ne veut pas les perdre de vue
                    }
                    while (r.Count < header.Count)
                    {
                        r.Add("");
                    }
                    rows.Add(r);
                }
                var n = header.Count;
                var align = delim.Select(d => d.StartsWith(":", StringComparison.Ordinal) && d.EndsWith(":", StringComparison.Ordinal) ? 'c' : d.EndsWith(":", StringComparison.Ordinal) ? 'r' : d.StartsWith(":", StringComparison.Ordinal) ? 'l' : '-').ToArray();
                var width = new int[n];
                for (var c = 0; c < n; c++)
                {
                    width[c] = Math.Max(3, DisplayWidth(header[c]));
                    foreach (var r in rows)
                    {
                        width[c] = Math.Max(width[c], DisplayWidth(r[c]));
                    }
                }
                string Cell(string s, int c)
                {
                    var gap = width[c] - DisplayWidth(s);
                    if (align[c] == 'r')
                    {
                        return new string(' ', gap) + s;
                    }
                    if (align[c] == 'c')
                    {
                        return new string(' ', gap / 2) + s + new string(' ', gap - gap / 2);
                    }
                    return s + new string(' ', gap);
                }
                string Row(List<string> r) => ("| " + string.Join(" | ", r.Select((s, c) => Cell(s, c))) + " |").TrimEnd();
                var res = new List<string> { Row(header) };
                var d2 = new List<string>();
                for (var c = 0; c < n; c++)
                {
                    var w = width[c];
                    switch (align[c])
                    {
                        case 'c':
                            d2.Add(":" + new string('-', w - 2) + ":");
                            break;
                        case 'r':
                            d2.Add(new string('-', w - 1) + ":");
                            break;
                        case 'l':
                            d2.Add(":" + new string('-', w - 1));
                            break;
                        default:
                            d2.Add(new string('-', w));
                            break;
                    }
                }
                res.Add("| " + string.Join(" | ", d2) + " |");
                foreach (var r in rows)
                {
                    res.Add(Row(r));
                }
                return res;
            }
        }

        // =====================================================================
        // INI / CFG / CONF : sections, « clé = valeur » alignées par section, commentaires conservés.
        // Refus si une ligne ne ressemble pas à de l'INI (nginx, sshd_config, lignes de suite…).
        // =====================================================================

        private static class Ini
        {
            private const int MaxAlign = 32;

            private sealed class L
            {
                public string Kind; // blank, comment, section, pair, colon, bare
                public string Key, Value, Raw;
            }

            public static string Format(string text, bool pythonCfg)
            {
                var src = text.Split('\n');
                var lines = new List<L>();
                for (var n = 0; n < src.Length; n++)
                {
                    var raw = src[n];
                    var t = raw.Trim().TrimStart('\uFEFF');
                    var indented = raw.Length > 0 && (raw[0] == ' ' || raw[0] == '\t');
                    if (t.Length == 0)
                    {
                        lines.Add(new L { Kind = "blank" });
                        continue;
                    }
                    if (t[0] == ';' || t[0] == '#')
                    {
                        lines.Add(new L { Kind = "comment", Raw = t });
                        continue;
                    }
                    if (indented && pythonCfg)
                    {
                        throw new Refuse(n + 1, 1, "ligne indentée : dans un .cfg c'est la suite d'une valeur, le formatage pourrait la casser.");
                    }
                    if (t[0] == '[')
                    {
                        var close = t.IndexOf(']');
                        if (close < 0)
                        {
                            throw new Refuse(n + 1, 1, "section sans « ] » fermant.");
                        }
                        var rest = t.Substring(close + 1).Trim();
                        if (rest.Length > 0 && rest[0] != ';' && rest[0] != '#')
                        {
                            throw new Refuse(n + 1, close + 2, "texte inattendu après la section.");
                        }
                        lines.Add(new L { Kind = "section", Raw = t.Substring(0, close + 1) + (rest.Length > 0 ? " " + rest : "") });
                        continue;
                    }
                    var eq = t.IndexOf('=');
                    if (eq > 0)
                    {
                        lines.Add(new L { Kind = "pair", Key = t.Substring(0, eq).Trim(), Value = t.Substring(eq + 1).Trim() });
                        continue;
                    }
                    if (eq == 0)
                    {
                        throw new Refuse(n + 1, 1, "« = » sans clé.");
                    }
                    var colon = t.IndexOf(':');
                    if (colon > 0 && (colon + 1 == t.Length || t[colon + 1] == ' ' || t[colon + 1] == '\t'))
                    {
                        lines.Add(new L { Kind = "colon", Key = t.Substring(0, colon).Trim(), Value = t.Substring(colon + 1).Trim() });
                        continue;
                    }
                    if (!t.Any(char.IsWhiteSpace) && t.IndexOfAny(new[] { '{', '}' }) < 0 && !indented)
                    {
                        lines.Add(new L { Kind = "bare", Raw = t });
                        continue;
                    }
                    throw new Refuse(n + 1, 1, "« " + (t.Length > 30 ? t.Substring(0, 30) + "…" : t) + " » n'est ni une section, ni « clé = valeur », ni un commentaire : ce fichier ne semble pas être de l'INI.");
                }

                var outp = new List<string>();
                var start = 0;
                while (start < lines.Count)
                {
                    // Une section : de son en-tête (ou du début) jusqu'au prochain en-tête.
                    var end = start + 1;
                    while (end < lines.Count && lines[end].Kind != "section")
                    {
                        end++;
                    }
                    var width = 0;
                    for (var k = start; k < end; k++)
                    {
                        if (lines[k].Kind == "pair")
                        {
                            var w = DisplayWidth(lines[k].Key);
                            if (w <= MaxAlign)
                            {
                                width = Math.Max(width, w);
                            }
                        }
                    }
                    for (var k = start; k < end; k++)
                    {
                        var l = lines[k];
                        switch (l.Kind)
                        {
                            case "blank":
                                if (outp.Count > 0 && outp[outp.Count - 1].Length > 0)
                                {
                                    outp.Add("");
                                }
                                break;
                            case "section":
                                if (outp.Count > 0 && outp[outp.Count - 1].Length > 0)
                                {
                                    outp.Add("");
                                }
                                outp.Add(l.Raw);
                                break;
                            case "pair":
                                var key = DisplayWidth(l.Key) <= MaxAlign ? Pad(l.Key, width) : l.Key;
                                outp.Add(l.Value.Length == 0 ? key + " =" : key + " = " + l.Value);
                                break;
                            case "colon":
                                outp.Add(l.Value.Length == 0 ? l.Key + ":" : l.Key + ": " + l.Value);
                                break;
                            default:
                                outp.Add(l.Raw);
                                break;
                        }
                    }
                    start = end;
                }
                while (outp.Count > 0 && outp[outp.Count - 1].Length == 0)
                {
                    outp.RemoveAt(outp.Count - 1);
                }
                var res = string.Join("\n", outp) + "\n";
                CheckInk(text.Replace("\uFEFF", ""), res, "INI");
                return res;
            }
        }

        // =====================================================================
        // XML / XAML : seule l'indentation en début de ligne change (balises, attributs sur plusieurs lignes).
        // Rien n'est reflué ni réécrit : entités (&#xE10F;), guillemets, ordre des attributs, commentaires restent tels quels.
        // xml:space="preserve", CDATA, commentaires et valeurs d'attribut multilignes : intouchés.
        // =====================================================================

        private static class Xml
        {
            private enum S { Text, Tag, Attr, Comment, CData, PI, Doctype }

            private sealed class LineInfo
            {
                public S State;
                public int Depth;
                public bool Preserve, Clean;
                public int TagLine = -1, TagCol, AttrCol = -1; // balise ouverte sur plusieurs lignes : où elle commence, où vient son 1er attribut
            }

            public static string Format(string text, string unit)
            {
                Validate(text);
                var lines = text.Split('\n');
                var info = Scan(text, lines.Length);

                var outp = new string[lines.Length];
                var delta = new int[lines.Length]; // décalage appliqué au début de chaque ligne
                for (var n = 0; n < lines.Length; n++)
                {
                    var line = lines[n];
                    var li = info[n];
                    var body = line.TrimStart(' ', '\t');
                    var old = line.Length - body.Length;
                    var keep = true;
                    string lead = null;
                    if (!li.Preserve)
                    {
                        if (li.State == S.Text && li.Clean)
                        {
                            if (body.Length == 0)
                            {
                                lead = "";
                                keep = false;
                            }
                            else if (body[0] == '<')
                            {
                                var d = body.StartsWith("</", StringComparison.Ordinal) ? li.Depth - 1 : li.Depth;
                                lead = Repeat(unit, Math.Max(0, d));
                                keep = false;
                            }
                        }
                        else if (li.State == S.Tag && li.TagLine >= 0 && li.TagLine < n && body.Length > 0)
                        {
                            var tagCol = li.TagCol + delta[li.TagLine];
                            var col = li.AttrCol >= 0 ? li.AttrCol + delta[li.TagLine] : tagCol + unit.Length;
                            if (body[0] == '>' || body.StartsWith("/>", StringComparison.Ordinal))
                            {
                                col = tagCol;
                            }
                            lead = new string(' ', Math.Max(0, col));
                            keep = false;
                        }
                    }
                    if (keep)
                    {
                        outp[n] = line;
                        continue;
                    }
                    delta[n] = lead.Length - old;
                    outp[n] = lead + body;
                }
                // Blancs de fin de ligne, seulement là où ils séparent des balises ou des attributs.
                for (var n = 0; n < lines.Length; n++)
                {
                    var nextInfo = n + 1 < lines.Length ? info[n + 1] : null;
                    if (nextInfo == null || nextInfo.Preserve)
                    {
                        if (nextInfo == null && !info[n].Preserve)
                        {
                            outp[n] = outp[n].TrimEnd(' ', '\t');
                        }
                        continue;
                    }
                    if ((nextInfo.State == S.Text && nextInfo.Clean) || nextInfo.State == S.Tag)
                    {
                        outp[n] = outp[n].TrimEnd(' ', '\t');
                    }
                }
                var list = outp.ToList();
                while (list.Count > 1 && list[list.Count - 1].Length == 0)
                {
                    list.RemoveAt(list.Count - 1);
                }
                var res = string.Join("\n", list) + "\n";
                Validate(res);
                CheckInk(text.Replace("\uFEFF", ""), res, "XML");
                return res;
            }

            private static string Repeat(string unit, int n) => n <= 0 ? "" : string.Concat(Enumerable.Repeat(unit, n));

            /// <summary>Bien formé ? Sans DTD ni résolution externe (pas de XXE, pas d'expansion d'entités).</summary>
            private static void Validate(string text)
            {
                var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null, IgnoreWhitespace = false, MaxCharactersFromEntities = 1024 };
                try
                {
                    using (var r = XmlReader.Create(new StringReader(text), settings))
                    {
                        while (r.Read()) { }
                    }
                }
                catch (XmlException ex)
                {
                    throw new Refuse(ex.LineNumber, ex.LinePosition, "XML mal formé : " + FirstSentence(ex.Message));
                }
            }

            private static string FirstSentence(string m)
            {
                var k = m.IndexOf(" Ligne ", StringComparison.Ordinal);
                if (k < 0)
                {
                    k = m.IndexOf(" Line ", StringComparison.Ordinal);
                }
                return (k > 0 ? m.Substring(0, k) : m).Trim();
            }

            private static readonly Regex Space = new Regex(@"\bxml:space\s*=\s*(['""])(\w+)\1", RegexOptions.Compiled);

            private static LineInfo[] Scan(string s, int lineCount)
            {
                var info = new LineInfo[lineCount];
                var state = S.Text;
                var stack = new Stack<bool>(); // xml:space de chaque élément ouvert
                var preserve = false;
                var clean = true;
                char quote = '\0';
                int line = 0, lineStart = 0;
                int tagLine = -1, tagCol = 0, attrCol = -1, tagStart = 0;
                bool closing = false, inName = false;
                var doctypeDepth = 0;
                info[0] = new LineInfo { State = S.Text, Depth = 0, Clean = true };

                for (var i = 0; i < s.Length; i++)
                {
                    var c = s[i];
                    if (c == '\n')
                    {
                        line++;
                        lineStart = i + 1;
                        if (line < lineCount)
                        {
                            info[line] = new LineInfo { State = state, Depth = stack.Count, Preserve = preserve, Clean = clean, TagLine = state == S.Tag ? tagLine : -1, TagCol = tagCol, AttrCol = attrCol };
                        }
                        if (state == S.Tag)
                        {
                            inName = false;
                        }
                        continue;
                    }
                    switch (state)
                    {
                        case S.Text:
                            if (c == '<')
                            {
                                if (Starts(s, i, "<!--"))
                                {
                                    state = S.Comment;
                                    i += 3;
                                }
                                else if (Starts(s, i, "<![CDATA["))
                                {
                                    state = S.CData;
                                    i += 8;
                                }
                                else if (Starts(s, i, "<?"))
                                {
                                    state = S.PI;
                                    i++;
                                }
                                else if (Starts(s, i, "<!"))
                                {
                                    state = S.Doctype;
                                    doctypeDepth = 0;
                                    i++;
                                }
                                else
                                {
                                    state = S.Tag;
                                    closing = i + 1 < s.Length && s[i + 1] == '/';
                                    tagLine = line;
                                    tagCol = i - lineStart;
                                    attrCol = -1;
                                    tagStart = i;
                                    inName = true;
                                    if (closing)
                                    {
                                        i++;
                                    }
                                }
                            }
                            else if (!char.IsWhiteSpace(c))
                            {
                                clean = false;
                            }
                            break;
                        case S.Tag:
                            if (c == '"' || c == '\'')
                            {
                                quote = c;
                                state = S.Attr;
                                break;
                            }
                            if (c == '>')
                            {
                                var tag = s.Substring(tagStart, i - tagStart + 1);
                                if (closing)
                                {
                                    if (stack.Count > 0)
                                    {
                                        preserve = stack.Pop();
                                    }
                                }
                                else if (!tag.EndsWith("/>", StringComparison.Ordinal))
                                {
                                    stack.Push(preserve);
                                    var m = Space.Match(tag);
                                    if (m.Success)
                                    {
                                        preserve = m.Groups[2].Value == "preserve";
                                    }
                                }
                                state = S.Text;
                                clean = true;
                                break;
                            }
                            if (char.IsWhiteSpace(c))
                            {
                                inName = false;
                            }
                            else if (!inName && attrCol < 0 && line == tagLine && c != '/')
                            {
                                attrCol = i - lineStart;
                            }
                            break;
                        case S.Attr:
                            if (c == quote)
                            {
                                state = S.Tag;
                            }
                            break;
                        case S.Comment:
                            if (Starts(s, i, "-->"))
                            {
                                state = S.Text;
                                clean = true;
                                i += 2;
                            }
                            break;
                        case S.CData:
                            if (Starts(s, i, "]]>"))
                            {
                                state = S.Text;
                                clean = false;
                                i += 2;
                            }
                            break;
                        case S.PI:
                            if (Starts(s, i, "?>"))
                            {
                                state = S.Text;
                                clean = true;
                                i++;
                            }
                            break;
                        case S.Doctype:
                            if (c == '[')
                            {
                                doctypeDepth++;
                            }
                            else if (c == ']')
                            {
                                doctypeDepth--;
                            }
                            else if (c == '>' && doctypeDepth <= 0)
                            {
                                state = S.Text;
                                clean = true;
                            }
                            break;
                    }
                }
                return info;
            }

            private static bool Starts(string s, int i, string what) => string.CompareOrdinal(s, i, what, 0, what.Length) == 0;
        }

        // =====================================================================
        // YAML : le moindre blanc peut y avoir du sens. On ôte seulement les blancs de fin de ligne
        // (hors scalaires bloc « | » / « > ») et on termine par un saut de ligne. L'indentation n'est jamais touchée.
        // =====================================================================

        private static class Yaml
        {
            private static readonly Regex BlockStart = new Regex(@"(?:^|[\s:\-?])[|>][1-9+\-]{0,2}[ \t]*(?:#.*)?$", RegexOptions.Compiled);

            private static int Indent(string l)
            {
                var k = 0;
                while (k < l.Length && l[k] == ' ')
                {
                    k++;
                }
                return k;
            }

            public static string Format(string text)
            {
                var src = text.Split('\n');
                var outp = new List<string>(src.Length);
                var blockParent = -1; // indentation de la ligne qui a ouvert le scalaire bloc en cours
                for (var n = 0; n < src.Length; n++)
                {
                    var l = src[n];
                    if (blockParent >= 0)
                    {
                        if (l.Trim().Length == 0 || Indent(l) > blockParent)
                        {
                            outp.Add(l);
                            continue;
                        }
                        blockParent = -1;
                    }
                    var t = l.TrimEnd(' ', '\t');
                    // « \ » final dans une chaîne entre guillemets : l'espace qui suit est échappé, on ne l'ôte pas.
                    if (t.EndsWith("\\", StringComparison.Ordinal))
                    {
                        t = l;
                    }
                    outp.Add(t);
                    var noComment = t.TrimStart();
                    if (!noComment.StartsWith("#", StringComparison.Ordinal) && BlockStart.IsMatch(t))
                    {
                        blockParent = Indent(l);
                    }
                }
                string res;
                if (blockParent >= 0)
                {
                    res = string.Join("\n", outp); // scalaire bloc jusqu'à la fin : la fin du fichier fait partie de sa valeur
                }
                else
                {
                    while (outp.Count > 0 && outp[outp.Count - 1].Length == 0)
                    {
                        outp.RemoveAt(outp.Count - 1);
                    }
                    res = string.Join("\n", outp) + "\n";
                }
                CheckInk(text.Replace("\uFEFF", ""), res, "YAML");
                return res;
            }
        }

        // =====================================================================
        // CSS (et SCSS/LESS simples) : une déclaration par ligne, « propriété: valeur », accolades indentées.
        // Chaînes, url(…), commentaires et échappements recopiés tels quels. Interpolations SCSS/LESS refusées.
        // =====================================================================

        private static class Css
        {
            private enum T { Ws, Comment, LineComment, Str, Url, LBrace, RBrace, Semi, Other }

            private sealed class Tok
            {
                public T Type;
                public string Text;
                public int Line, Col;
                public bool NewLineBefore;
            }

            private static List<Tok> Lex(string s, bool lineComments)
            {
                var list = new List<Tok>();
                int i = 0, line = 1, lineStart = 0;
                var nl = true;
                while (i < s.Length)
                {
                    var start = i;
                    var tok = new Tok { Line = line, Col = i - lineStart + 1, NewLineBefore = nl };
                    var c = s[i];
                    if (char.IsWhiteSpace(c))
                    {
                        while (i < s.Length && char.IsWhiteSpace(s[i]))
                        {
                            if (s[i] == '\n')
                            {
                                line++;
                                lineStart = i + 1;
                                nl = true;
                            }
                            i++;
                        }
                        tok.Type = T.Ws;
                    }
                    else if (c == '/' && i + 1 < s.Length && s[i + 1] == '*')
                    {
                        var end = s.IndexOf("*/", i + 2, StringComparison.Ordinal);
                        if (end < 0)
                        {
                            throw new Refuse(tok.Line, tok.Col, "commentaire /* non fermé.");
                        }
                        for (var k = i; k < end; k++)
                        {
                            if (s[k] == '\n')
                            {
                                line++;
                                lineStart = k + 1;
                            }
                        }
                        i = end + 2;
                        tok.Type = T.Comment;
                        nl = false;
                    }
                    else if (lineComments && c == '/' && i + 1 < s.Length && s[i + 1] == '/')
                    {
                        var end = s.IndexOf('\n', i);
                        i = end < 0 ? s.Length : end;
                        tok.Type = T.LineComment;
                        nl = false;
                    }
                    else if (c == '"' || c == '\'')
                    {
                        i++;
                        while (true)
                        {
                            if (i >= s.Length)
                            {
                                throw new Refuse(tok.Line, tok.Col, "chaîne non fermée.");
                            }
                            if (s[i] == '\\' && i + 1 < s.Length)
                            {
                                if (s[i + 1] == '\n')
                                {
                                    line++;
                                    lineStart = i + 2;
                                }
                                i += 2;
                                continue;
                            }
                            if (s[i] == '\n')
                            {
                                throw new Refuse(tok.Line, tok.Col, "chaîne non fermée en fin de ligne.");
                            }
                            if (s[i] == c)
                            {
                                i++;
                                break;
                            }
                            i++;
                        }
                        tok.Type = T.Str;
                        nl = false;
                    }
                    else if ((c == 'u' || c == 'U') && string.Compare(s, i, "url(", 0, 4, StringComparison.OrdinalIgnoreCase) == 0 && (i == 0 || !IsIdent(s[i - 1])))
                    {
                        var close = s.IndexOf(')', i + 4);
                        if (close < 0)
                        {
                            throw new Refuse(tok.Line, tok.Col, "url( sans parenthèse fermante.");
                        }
                        var inner = s.Substring(i + 4, close - i - 4).Trim();
                        if (inner.StartsWith("\"", StringComparison.Ordinal) || inner.StartsWith("'", StringComparison.Ordinal))
                        {
                            i += 3;
                            tok.Type = T.Other;
                        } // url("…") : la chaîne est un jeton à part
                        else
                        {
                            for (var k = i; k < close; k++)
                            {
                                if (s[k] == '\n')
                                {
                                    line++;
                                    lineStart = k + 1;
                                }
                            }
                            i = close + 1;
                            tok.Type = T.Url;
                        }
                        nl = false;
                    }
                    else if (c == '{')
                    {
                        i++;
                        tok.Type = T.LBrace;
                        nl = false;
                    }
                    else if (c == '}')
                    {
                        i++;
                        tok.Type = T.RBrace;
                        nl = false;
                    }
                    else if (c == ';')
                    {
                        i++;
                        tok.Type = T.Semi;
                        nl = false;
                    }
                    else
                    {
                        while (i < s.Length)
                        {
                            var d = s[i];
                            if (d == '\\' && i + 1 < s.Length)
                            {
                                i += 2;
                                continue;
                            }
                            if (char.IsWhiteSpace(d) || d == '{' || d == '}' || d == ';' || d == '"' || d == '\'')
                            {
                                break;
                            }
                            if (d == '/' && i + 1 < s.Length && (s[i + 1] == '*' || (lineComments && s[i + 1] == '/')))
                            {
                                break;
                            }
                            if ((d == 'u' || d == 'U') && i > start && !IsIdent(s[i - 1]) && string.Compare(s, i, "url(", 0, 4, StringComparison.OrdinalIgnoreCase) == 0)
                            {
                                break;
                            }
                            i++;
                        }
                        if (i == start)
                        {
                            i++;
                        }
                        tok.Type = T.Other;
                        nl = false;
                    }
                    tok.Text = s.Substring(start, i - start);
                    list.Add(tok);
                }
                return list;
            }

            private static bool IsIdent(char c) => char.IsLetterOrDigit(c) || c == '-' || c == '_';

            public static string Format(string text, string unit, bool preprocessor)
            {
                if (preprocessor && (text.Contains("#{") || text.Contains("@{")))
                {
                    throw new Refuse("interpolation SCSS/LESS (#{…} ou @{…}) : formatage non pris en charge, rien n'a été changé.");
                }
                var toks = Lex(text, preprocessor);
                var outp = new List<string>();
                var seg = new StringBuilder();
                var depth = 0;
                Tok last = null; // dernier jeton non blanc
                string Ind() => Repeat(unit, depth);
                void EmitLine(string s) => outp.Add(Ind() + s);
                void AddSeg(string s) => seg.Append(s);

                foreach (var t in toks)
                {
                    switch (t.Type)
                    {
                        case T.Ws:
                            if (seg.Length > 0 && seg[seg.Length - 1] != ' ')
                            {
                                seg.Append(' ');
                            }
                            continue;
                        case T.Comment:
                        case T.LineComment:
                            if (seg.ToString().Trim().Length == 0)
                            {
                                seg.Clear();
                                if (!t.NewLineBefore && last != null && outp.Count > 0)
                                {
                                    outp[outp.Count - 1] += " " + t.Text.TrimEnd();
                                }
                                else
                                {
                                    if (depth == 0 && outp.Count > 0 && outp[outp.Count - 1] == "}" )
                                    {
                                        outp.Add("");
                                    }
                                    foreach (var part in ReindentComment(t.Text, Ind(), unit))
                                    {
                                        outp.Add(part);
                                    }
                                }
                            }
                            else if (t.Type == T.LineComment)
                            {
                                throw new Refuse(t.Line, t.Col, "commentaire // au milieu d'une déclaration : formatage non pris en charge.");
                            }
                            else
                            {
                                AddSeg(t.Text);
                            }
                            break;
                        case T.LBrace:
                            {
                                var sel = seg.ToString().Trim();
                                seg.Clear();
                                if (depth == 0 && outp.Count > 0 && outp[outp.Count - 1].Length > 0 && !IsCommentLine(outp[outp.Count - 1]))
                                {
                                    outp.Add("");
                                }
                                EmitLine(sel.Length == 0 ? "{" : sel + " {");
                                depth++;
                                break;
                            }
                        case T.Semi:
                            {
                                var decl = seg.ToString().Trim();
                                seg.Clear();
                                EmitLine(Decl(decl) + ";");
                                break;
                            }
                        case T.RBrace:
                            {
                                var decl = seg.ToString().Trim();
                                seg.Clear();
                                if (decl.Length > 0)
                                {
                                    EmitLine(Decl(decl));
                                }
                                if (depth == 0)
                                {
                                    throw new Refuse(t.Line, t.Col, "« } » sans « { » correspondante.");
                                }
                                depth--;
                                EmitLine("}");
                                break;
                            }
                        default:
                            AddSeg(t.Text);
                            break;
                    }
                    last = t;
                }
                if (depth != 0)
                {
                    throw new Refuse("accolade « { » non fermée en fin de fichier.");
                }
                var tail = seg.ToString().Trim();
                if (tail.Length > 0)
                {
                    EmitLine(tail);
                }
                while (outp.Count > 0 && outp[outp.Count - 1].Trim().Length == 0)
                {
                    outp.RemoveAt(outp.Count - 1);
                }
                var res = string.Join("\n", outp.Select(l => l.TrimEnd())) + "\n";

                // Revérification : mêmes jetons, et des blancs seulement là où il y en avait (hors autour de { } ; : ,).
                if (Shape(Lex(res, preprocessor)) != Shape(toks))
                {
                    throw new Refuse("le formatage CSS aurait modifié du contenu ; rien n'a été changé.");
                }
                return res;
            }

            private static bool IsCommentLine(string l)
            {
                var t = l.TrimStart();
                return t.StartsWith("/*", StringComparison.Ordinal) || t.StartsWith("//", StringComparison.Ordinal) || t.StartsWith("*", StringComparison.Ordinal);
            }

            private static string Shape(List<Tok> toks)
            {
                var sb = new StringBuilder();
                foreach (var t in toks)
                {
                    if (t.Type == T.Ws)
                    {
                        sb.Append(' ');
                        continue;
                    }
                    if (t.Type == T.Comment && t.Text.IndexOf('\n') >= 0)
                    {
                        sb.Append(Ink(t.Text));
                        continue;
                    }
                    sb.Append(t.Text);
                }
                return Regex.Replace(Regex.Replace(sb.ToString(), @"\s+", " "), @" ?([{};:,]) ?", "$1").Trim();
            }

            /// <summary>« color:red » → « color: red » ; tout le reste tel quel.</summary>
            private static string Decl(string d)
            {
                if (d.StartsWith("@", StringComparison.Ordinal) || d.StartsWith("/*", StringComparison.Ordinal) || d.StartsWith("//", StringComparison.Ordinal))
                {
                    return d;
                }
                var k = d.IndexOf(':');
                if (k <= 0)
                {
                    return d;
                }
                var prop = d.Substring(0, k).TrimEnd();
                if (prop.IndexOfAny(new[] { '"', '\'', '(', ' ' }) >= 0)
                {
                    return d; // pas une simple propriété
                }
                var val = d.Substring(k + 1).TrimStart();
                return val.Length == 0 ? prop + ":" : prop + ": " + val;
            }

            private static IEnumerable<string> ReindentComment(string c, string pad, string unit)
            {
                var parts = c.TrimEnd().Split('\n');
                yield return pad + parts[0];
                for (var k = 1; k < parts.Length; k++)
                {
                    var p = parts[k].TrimStart(' ', '\t');
                    yield return p.Length == 0 ? "" : pad + (p.StartsWith("*", StringComparison.Ordinal) ? " " : "") + p;
                }
            }

            private static string Repeat(string unit, int n) => n <= 0 ? "" : string.Concat(Enumerable.Repeat(unit, n));
        }
    }
}
