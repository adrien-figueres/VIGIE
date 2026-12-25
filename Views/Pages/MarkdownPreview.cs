using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Vigie.Core;
using Vigie.Visual;
using Span = System.Windows.Documents.Span;

namespace Vigie.Views.Pages
{
    public enum PreviewMode { Off, Split, PreviewOnly }

    /// <summary>
    /// Aperçu Markdown de l'Atelier, rendu en FlowDocument (aucun HTML interprété, aucun script).
    /// Titres, emphase, barré, listes et listes de tâches, code en ligne et blocs, citations, liens, tableaux, images, règles.
    /// Sécurité : un lien ne s'ouvre qu'au clic et seulement en http/https ; un lien relatif vers un fichier du dossier est
    /// confié à l'hôte (<see cref="LocalLinkRequested"/>), jamais exécuté. Images : locales sous le dossier autorisé,
    /// ou https après un clic explicite sur l'emplacement ; rien n'est chargé du réseau tout seul.
    /// </summary>
    public sealed class MarkdownPreview : Border
    {
        private const int MaxChars = 1_000_000;
        private const long MaxImageBytes = 20 * 1024 * 1024;
        private static readonly HashSet<string> ImageExt = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".ico", ".tif", ".tiff", ".webp" };
        private static readonly HashSet<string> MdExt = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".md", ".markdown", ".mdown", ".mkd", ".mdx" };
        private static readonly Dictionary<string, (DateTime Stamp, long Len, BitmapSource Img)> ImageCache = new Dictionary<string, (DateTime, long, BitmapSource)>(StringComparer.OrdinalIgnoreCase);

        private readonly FlowDocumentScrollViewer _viewer;
        private readonly FlowDocument _doc;
        private readonly DispatcherTimer _delay;
        private readonly Dictionary<string, Block> _anchors = new Dictionary<string, Block>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _remoteAllowed = new HashSet<string>(StringComparer.Ordinal);
        private readonly List<Image> _images = new List<Image>();
        private Dictionary<string, (string Url, string Title)> _refs = new Dictionary<string, (string, string)>();
        private string _text = "", _base, _root;
        private string _pText, _pBase, _pRoot;

        /// <summary>Clic sur un lien relatif vers un fichier existant du dossier autorisé : chemin complet. À l'hôte de l'ouvrir dans l'éditeur.</summary>
        public event Action<string> LocalLinkRequested;

        public static bool IsMarkdown(string path) => !string.IsNullOrEmpty(path) && MdExt.Contains(Path.GetExtension(path));

        public MarkdownPreview()
        {
            _doc = new FlowDocument { PagePadding = new Thickness(28, 18, 28, 28), FontSize = 14, LineHeight = double.NaN, TextAlignment = TextAlignment.Left };
            _doc.SetResourceReference(FlowDocument.FontFamilyProperty, "FontUi");
            _doc.SetResourceReference(FlowDocument.ForegroundProperty, "B.Text");
            _viewer = new FlowDocumentScrollViewer
            {
                Document = _doc,
                IsToolBarVisible = false,
                IsSelectionEnabled = true,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Focusable = false,
            };
            _viewer.SizeChanged += (s, e) => FitImages();
            Child = _viewer;
            SetResourceReference(BackgroundProperty, "B.Bg");
            _delay = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromMilliseconds(250) };
            _delay.Tick += (s, e) =>
            {
                _delay.Stop();
                Render(_pText, _pBase, _pRoot);
            };
        }

        /// <summary>Rendu différé (frappe) : le délai grandit un peu avec la taille du texte.</summary>
        public void Schedule(string markdown, string baseFolder, string rootFolder = null)
        {
            _pText = markdown ?? "";
            _pBase = baseFolder;
            _pRoot = rootFolder;
            _delay.Stop();
            _delay.Interval = TimeSpan.FromMilliseconds(Math.Min(1200, 220 + _pText.Length / 4000));
            _delay.Start();
        }

        /// <summary>
        /// Rendu immédiat. <paramref name="baseFolder"/> : dossier du fichier (liens et images relatifs) ;
        /// <paramref name="rootFolder"/> : dossier sous lequel les fichiers locaux sont permis (par défaut, le dossier du fichier).
        /// </summary>
        public void Render(string markdown, string baseFolder, string rootFolder = null)
        {
            _delay.Stop();
            _text = markdown ?? "";
            _base = baseFolder;
            _root = string.IsNullOrEmpty(rootFolder) ? baseFolder : rootFolder;
            var sv = FindScroll(_viewer);
            var offset = sv?.VerticalOffset ?? 0;
            _doc.Blocks.Clear();
            _anchors.Clear();
            _images.Clear();
            try
            {
                var text = _text.Length > MaxChars ? _text.Substring(0, MaxChars) : _text;
                var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n').Select(ExpandTabs).ToList();
                _refs = CollectRefs(lines);
                var slugs = new Dictionary<string, int>();
                foreach (var b in ParseBlocks(lines, 0))
                {
                    _doc.Blocks.Add(ToBlock(b, slugs, true));
                }
                if (_doc.Blocks.Count == 0)
                {
                    _doc.Blocks.Add(Dim("Rien à afficher pour l'instant."));
                }
                if (_text.Length > MaxChars)
                {
                    _doc.Blocks.Add(Dim("Aperçu limité au premier million de caractères."));
                }
            }
            catch (Exception ex)
            {
                _doc.Blocks.Clear();
                _doc.Blocks.Add(Dim("Aperçu impossible : " + ex.Message));
            }
            if (sv != null && offset > 0)
            {
                Dispatcher.BeginInvoke(new Action(() => FindScroll(_viewer)?.ScrollToVerticalOffset(offset)), DispatcherPriority.Loaded);
            }
            FitImages();
        }

        /// <summary>Place l'aperçu à la même proportion que l'éditeur (0 = haut, 1 = bas).</summary>
        public void ScrollToRatio(double ratio)
        {
            var sv = FindScroll(_viewer);
            if (sv == null || sv.ScrollableHeight <= 0)
            {
                return;
            }
            sv.ScrollToVerticalOffset(Math.Max(0, Math.Min(1, ratio)) * sv.ScrollableHeight);
        }

        private void Rerender() => Render(_text, _base, _root);

        private static ScrollViewer FindScroll(DependencyObject d)
        {
            if (d is ScrollViewer s)
            {
                return s;
            }
            for (var k = 0; k < VisualTreeHelper.GetChildrenCount(d); k++)
            {
                var r = FindScroll(VisualTreeHelper.GetChild(d, k));
                if (r != null)
                {
                    return r;
                }
            }
            return null;
        }

        private void FitImages()
        {
            var w = Math.Max(60, _viewer.ActualWidth - 72);
            foreach (var img in _images)
            {
                img.MaxWidth = w;
            }
        }

        private static string ExpandTabs(string l)
        {
            if (l.IndexOf('\t') < 0)
            {
                return l;
            }
            var sb = new StringBuilder();
            var k = 0;
            for (; k < l.Length && (l[k] == ' ' || l[k] == '\t'); k++)
            {
                if (l[k] == '\t')
                {
                    sb.Append(' ', 4 - sb.Length % 4);
                }
                else
                {
                    sb.Append(' ');
                }
            }
            return sb + l.Substring(k);
        }

        // =====================================================================
        // Blocs
        // =====================================================================

        private abstract class Blk { }
        private sealed class HeadingB : Blk
        {
            public int Level;
            public string Text;
        }
        private sealed class ParaB : Blk { public string Text; }
        private sealed class CodeB : Blk { public string Lang, Text; }
        private sealed class QuoteB : Blk { public List<Blk> Children; }
        private sealed class ListB : Blk
        {
            public bool Ordered, Loose;
            public int Start;
            public List<ItemB> Items = new List<ItemB>();
        }
        private sealed class ItemB
        {
            public bool? Task;
            public List<Blk> Children;
        }
        private sealed class TableB : Blk
        {
            public char[] Align;
            public List<string> Head;
            public List<List<string>> Rows = new List<List<string>>();
        }
        private sealed class HrB : Blk { }
        private sealed class HtmlB : Blk { public string Text; }

        private static readonly Regex Fence = new Regex(@"^( {0,3})(`{3,}|~{3,})[ \t]*([^`]*?)[ \t]*$", RegexOptions.Compiled);
        private static readonly Regex Atx = new Regex(@"^ {0,3}(#{1,6})(?:[ \t]+(.*?))?(?:[ \t]+#+)?[ \t]*$", RegexOptions.Compiled);
        private static readonly Regex Hr = new Regex(@"^ {0,3}([-*_])(?:[ \t]*\1){2,}[ \t]*$", RegexOptions.Compiled);
        private static readonly Regex Marker = new Regex(@"^( {0,3})([-*+]|(\d{1,9})([.)]))( +|$)", RegexOptions.Compiled);
        private static readonly Regex Setext = new Regex(@"^ {0,3}(=+|-+)[ \t]*$", RegexOptions.Compiled);
        private static readonly Regex Delim = new Regex(@"^ {0,3}\|?[ \t]*:?-+:?[ \t]*(?:\|[ \t]*:?-+:?[ \t]*)*\|?[ \t]*$", RegexOptions.Compiled);
        private static readonly Regex Html = new Regex(@"^ {0,3}<(?:!--|/?[A-Za-z][A-Za-z0-9-]*(?:[\s/>]|$)|\?|![A-Z])", RegexOptions.Compiled);
        private static readonly Regex RefDef = new Regex(@"^ {0,3}\[([^\]]+)\]:[ \t]*<?([^\s>]+)>?(?:[ \t]+(?:""([^""]*)""|'([^']*)'|\(([^)]*)\)))?[ \t]*$", RegexOptions.Compiled);
        private static readonly Regex Task = new Regex(@"^\[([ xX])\](?:[ \t]+|$)", RegexOptions.Compiled);

        private static bool Blank(string l) => l.Trim().Length == 0;
        private static int Indent(string l)
        {
            var k = 0;
            while (k < l.Length && l[k] == ' ')
            {
                k++;
            }
            return k;
        }

        private static bool StartsBlock(string l) =>
            Fence.IsMatch(l) || Atx.IsMatch(l) || Hr.IsMatch(l) || (Indent(l) < 4 && l.TrimStart().StartsWith(">", StringComparison.Ordinal)) || (Html.IsMatch(l) && !IsAutolinkLine(l));

        private static bool IsAutolinkLine(string l) => Regex.IsMatch(l.TrimStart(), @"^<(?:https?|mailto):[^\s<>]*>");

        private static Dictionary<string, (string, string)> CollectRefs(List<string> lines)
        {
            var refs = new Dictionary<string, (string, string)>();
            var inFence = false;
            foreach (var l in lines)
            {
                if (Fence.IsMatch(l))
                {
                    inFence = !inFence;
                    continue;
                }
                if (inFence)
                {
                    continue;
                }
                var m = RefDef.Match(l);
                if (!m.Success)
                {
                    continue;
                }
                var key = Norm(m.Groups[1].Value);
                if (!refs.ContainsKey(key))
                {
                    refs[key] = (m.Groups[2].Value, m.Groups[3].Success ? m.Groups[3].Value : m.Groups[4].Success ? m.Groups[4].Value : m.Groups[5].Value);
                }
            }
            return refs;
        }

        private static string Norm(string label) => Regex.Replace(label.Trim(), @"\s+", " ").ToLowerInvariant();

        private List<Blk> ParseBlocks(List<string> lines, int depth)
        {
            var res = new List<Blk>();
            if (depth > 24)
            {
                res.Add(new ParaB { Text = string.Join("\n", lines) });
                return res;
            }
            var i = 0;
            while (i < lines.Count)
            {
                var l = lines[i];
                if (Blank(l))
                {
                    i++;
                    continue;
                }
                var ind = Indent(l);

                if (ind >= 4)
                {
                    var code = new List<string>();
                    while (i < lines.Count && (Indent(lines[i]) >= 4 || Blank(lines[i])))
                    {
                        code.Add(lines[i].Length >= 4 ? lines[i].Substring(4) : "");
                        i++;
                    }
                    while (code.Count > 0 && Blank(code[code.Count - 1]))
                    {
                        code.RemoveAt(code.Count - 1);
                    }
                    res.Add(new CodeB { Text = string.Join("\n", code) });
                    continue;
                }

                var f = Fence.Match(l);
                if (f.Success)
                {
                    var fence = f.Groups[2].Value;
                    var pad = f.Groups[1].Value.Length;
                    var close = new Regex("^ {0,3}" + Regex.Escape(fence) + Regex.Escape(fence.Substring(0, 1)) + "*[ \\t]*$");
                    var code = new List<string>();
                    for (i++; i < lines.Count && !close.IsMatch(lines[i]); i++)
                    {
                        var c = lines[i];
                        var strip = Math.Min(pad, Indent(c));
                        code.Add(c.Substring(strip));
                    }
                    i++;
                    var info = f.Groups[3].Value.Trim();
                    res.Add(new CodeB { Lang = info.Split(' ').FirstOrDefault(), Text = string.Join("\n", code) });
                    continue;
                }

                var h = Atx.Match(l);
                if (h.Success)
                {
                    res.Add(new HeadingB { Level = h.Groups[1].Value.Length, Text = h.Groups[2].Value.Trim() });
                    i++;
                    continue;
                }

                if (Hr.IsMatch(l))
                {
                    res.Add(new HrB());
                    i++;
                    continue;
                }

                if (l.TrimStart().StartsWith(">", StringComparison.Ordinal))
                {
                    var inner = new List<string>();
                    var lastBlank = false;
                    while (i < lines.Count)
                    {
                        var q = lines[i];
                        if (Indent(q) < 4 && q.TrimStart().StartsWith(">", StringComparison.Ordinal))
                        {
                            var t = q.TrimStart().Substring(1);
                            if (t.StartsWith(" ", StringComparison.Ordinal))
                            {
                                t = t.Substring(1);
                            }
                            inner.Add(t);
                            lastBlank = Blank(t);
                            i++;
                            continue;
                        }
                        if (!Blank(q) && !lastBlank && inner.Count > 0 && !StartsBlock(q) && !Marker.IsMatch(q))
                        {
                            inner.Add(q);
                            i++;
                            continue;
                        } // suite paresseuse
                        break;
                    }
                    res.Add(new QuoteB { Children = ParseBlocks(inner, depth + 1) });
                    continue;
                }

                var mk = Marker.Match(l);
                if (mk.Success)
                {
                    res.Add(ParseList(lines, ref i, depth));
                    continue;
                }

                if (l.Contains("|") && i + 1 < lines.Count && lines[i + 1].Contains("|") && Delim.IsMatch(lines[i + 1]))
                {
                    var head = Cells(l);
                    var delim = Cells(lines[i + 1]);
                    if (head.Count == delim.Count)
                    {
                        var tb = new TableB
                        {
                            Head = head,
                            Align = delim.Select(d => d.StartsWith(":", StringComparison.Ordinal) && d.EndsWith(":", StringComparison.Ordinal) ? 'c' : d.EndsWith(":", StringComparison.Ordinal) ? 'r' : 'l').ToArray(),
                        };
                        i += 2;
                        while (i < lines.Count && !Blank(lines[i]) && !StartsBlock(lines[i]))
                        {
                            var r = Cells(lines[i]);
                            while (r.Count < head.Count)
                            {
                                r.Add("");
                            }
                            if (r.Count > head.Count)
                            {
                                r = r.Take(head.Count).ToList();
                            }
                            tb.Rows.Add(r);
                            i++;
                        }
                        res.Add(tb);
                        continue;
                    }
                }

                if (Html.IsMatch(l) && !IsAutolinkLine(l))
                {
                    var html = new List<string>();
                    while (i < lines.Count && !Blank(lines[i]))
                    {
                        html.Add(lines[i++]);
                    }
                    res.Add(new HtmlB { Text = string.Join("\n", html) });
                    continue;
                }

                // Paragraphe (définitions de liens [id]: url retirées, elles servent seulement de référence).
                var para = new List<string>();
                while (i < lines.Count)
                {
                    var p = lines[i];
                    if (Blank(p))
                    {
                        break;
                    }
                    if (para.Count == 0 && RefDef.IsMatch(p))
                    {
                        i++;
                        continue;
                    }
                    if (para.Count > 0)
                    {
                        var se = Setext.Match(p);
                        if (se.Success)
                        {
                            res.Add(new HeadingB { Level = se.Groups[1].Value[0] == '=' ? 1 : 2, Text = string.Join("\n", para).Trim() });
                            para = null;
                            i++;
                            break;
                        }
                        if (StartsBlock(p))
                        {
                            break;
                        }
                        var m2 = Marker.Match(p);
                        if (m2.Success && p.Length > m2.Length && (!m2.Groups[3].Success || m2.Groups[3].Value == "1"))
                        {
                            break;
                        }
                    }
                    para.Add(p);
                    i++;
                }
                if (para != null && para.Count > 0)
                {
                    res.Add(new ParaB { Text = string.Join("\n", para.Select(x => x.TrimStart())) });
                }
            }
            return res;
        }

        private ListB ParseList(List<string> lines, ref int i, int depth)
        {
            var first = Marker.Match(lines[i]);
            var ordered = first.Groups[3].Success;
            var kind = ordered ? first.Groups[4].Value : first.Groups[2].Value;
            var list = new ListB { Ordered = ordered, Start = ordered ? SafeInt(first.Groups[3].Value) : 1 };
            while (i < lines.Count)
            {
                var l = lines[i];
                var m = Marker.Match(l);
                if (!m.Success || Hr.IsMatch(l))
                {
                    break;
                }
                if (m.Groups[3].Success != ordered || (ordered ? m.Groups[4].Value : m.Groups[2].Value) != kind)
                {
                    break;
                }
                var markerEnd = m.Groups[1].Length + m.Groups[2].Length;
                var spaces = m.Groups[5].Length;
                var rest = l.Substring(m.Length);
                int contentIndent;
                if (rest.Length == 0 && spaces == 0)
                {
                    contentIndent = markerEnd + 1;
                }
                else if (spaces > 4)
                {
                    contentIndent = markerEnd + 1;
                    rest = new string(' ', spaces - 1) + rest;
                }
                else
                {
                    contentIndent = markerEnd + spaces;
                }
                var item = new List<string> { rest };
                i++;
                var sawBlank = false;
                while (i < lines.Count)
                {
                    var x = lines[i];
                    if (Blank(x))
                    {
                        item.Add("");
                        sawBlank = true;
                        i++;
                        continue;
                    }
                    if (Indent(x) >= contentIndent)
                    {
                        item.Add(x.Substring(contentIndent));
                        i++;
                        continue;
                    }
                    if (sawBlank)
                    {
                        break;
                    }
                    if (Marker.IsMatch(x) || StartsBlock(x))
                    {
                        break;
                    }
                    item.Add(x.TrimStart()); // suite paresseuse du paragraphe
                    i++;
                }
                var trailing = 0;
                while (item.Count > 1 && Blank(item[item.Count - 1]))
                {
                    item.RemoveAt(item.Count - 1);
                    trailing++;
                }
                if (item.Skip(1).Any(Blank) && !item.Any(x => Fence.IsMatch(x)))
                {
                    list.Loose = true;
                }
                bool? task = null;
                var tm = Task.Match(item[0]);
                if (tm.Success)
                {
                    task = tm.Groups[1].Value != " ";
                    item[0] = item[0].Substring(tm.Length);
                }
                list.Items.Add(new ItemB { Task = task, Children = ParseBlocks(item, depth + 1) });
                if (trailing > 0)
                {
                    var n = i < lines.Count ? Marker.Match(lines[i]) : Match.Empty;
                    if (n.Success && n.Groups[3].Success == ordered)
                    {
                        list.Loose = true;
                    }
                    else
                    {
                        break;
                    }
                }
            }
            return list;
        }

        private static int SafeInt(string s) => int.TryParse(s, out var n) ? n : 1;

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
                if (t[k] == '\\' && k + 1 < t.Length && t[k + 1] == '|')
                {
                    sb.Append('|');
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

        // =====================================================================
        // Rendu WPF
        // =====================================================================

        private static Paragraph Dim(string text)
        {
            var p = new Paragraph(new Run(text)) { FontStyle = FontStyles.Italic };
            p.SetResourceReference(TextElement.ForegroundProperty, "B.Dim");
            return p;
        }

        private Block ToBlock(Blk b, Dictionary<string, int> slugs, bool tight)
        {
            switch (b)
            {
                case HeadingB h:
                    {
                        var sizes = new[] { 0, 26, 21, 17.5, 15.5, 14, 13 };
                        var p = new Paragraph { FontSize = sizes[h.Level], FontWeight = h.Level <= 2 ? FontWeights.SemiBold : FontWeights.SemiBold, Margin = new Thickness(0, h.Level <= 2 ? 18 : 14, 0, 8) };
                        if (h.Level <= 2)
                        {
                            p.BorderThickness = new Thickness(0, 0, 0, 1);
                            p.Padding = new Thickness(0, 0, 0, 5);
                            p.SetResourceReference(Block.BorderBrushProperty, "B.Stroke");
                        }
                        if (h.Level == 6)
                        {
                            p.SetResourceReference(TextElement.ForegroundProperty, "B.Dim");
                        }
                        AddInlines(p.Inlines, h.Text, 0);
                        var slug = Slug(h.Text);
                        if (slugs.TryGetValue(slug, out var n))
                        {
                            slugs[slug] = n + 1;
                            slug += "-" + (n + 1);
                        }
                        else
                        {
                            slugs[slug] = 0;
                        }
                        if (!_anchors.ContainsKey(slug))
                        {
                            _anchors[slug] = p;
                        }
                        return p;
                    }
                case ParaB pa:
                    {
                        var p = new Paragraph { Margin = tight ? new Thickness(0, 0, 0, 10) : new Thickness(0, 0, 0, 10) };
                        AddInlines(p.Inlines, pa.Text, 0);
                        return p;
                    }
                case CodeB c:
                    {
                        var p = new Paragraph { Padding = new Thickness(12, 9, 12, 9), Margin = new Thickness(0, 2, 0, 12), FontSize = 12.5, BorderThickness = new Thickness(1) };
                        p.SetResourceReference(TextElement.FontFamilyProperty, "FontMono");
                        p.SetResourceReference(TextElement.BackgroundProperty, "B.PanelHi");
                        p.SetResourceReference(Block.BorderBrushProperty, "B.Stroke");
                        var parts = c.Text.Split('\n');
                        for (var k = 0; k < parts.Length; k++)
                        {
                            if (k > 0)
                            {
                                p.Inlines.Add(new LineBreak());
                            }
                            if (parts[k].Length > 0)
                            {
                                p.Inlines.Add(new Run(parts[k]));
                            }
                        }
                        if (!string.IsNullOrEmpty(c.Lang))
                        {
                            p.ToolTip = c.Lang;
                        }
                        return p;
                    }
                case HtmlB html:
                    {
                        var p = new Paragraph(new Run(html.Text)) { FontSize = 12, Margin = new Thickness(0, 0, 0, 10), ToolTip = "HTML affiché tel quel : l'aperçu ne l'interprète pas." };
                        p.SetResourceReference(TextElement.FontFamilyProperty, "FontMono");
                        p.SetResourceReference(TextElement.ForegroundProperty, "B.Dim");
                        return p;
                    }
                case HrB _:
                    {
                        var line = new Border { Height = 1, Margin = new Thickness(0, 10, 0, 10) };
                        line.SetResourceReference(Border.BackgroundProperty, "B.Stroke");
                        return new BlockUIContainer(line);
                    }
                case QuoteB q:
                    {
                        var s = new Section { BorderThickness = new Thickness(3, 0, 0, 0), Padding = new Thickness(14, 2, 0, 2), Margin = new Thickness(0, 0, 0, 12) };
                        s.SetResourceReference(Block.BorderBrushProperty, "B.Accent");
                        s.SetResourceReference(TextElement.ForegroundProperty, "B.Dim");
                        foreach (var c in q.Children)
                        {
                            s.Blocks.Add(ToBlock(c, slugs, true));
                        }
                        TrimLastMargin(s.Blocks);
                        return s;
                    }
                case ListB l:
                    {
                        var allTasks = l.Items.Count > 0 && l.Items.All(x => x.Task != null);
                        var list = new List
                        {
                            MarkerStyle = allTasks ? TextMarkerStyle.None : l.Ordered ? TextMarkerStyle.Decimal : TextMarkerStyle.Disc,
                            Margin = new Thickness(0, 0, 0, 10),
                            Padding = new Thickness(allTasks ? 4 : 26, 0, 0, 0),
                        };
                        if (l.Ordered)
                        {
                            list.StartIndex = Math.Max(1, l.Start);
                        }
                        foreach (var it in l.Items)
                        {
                            var li = new ListItem();
                            foreach (var c in it.Children)
                            {
                                var blk = ToBlock(c, slugs, !l.Loose);
                                if (!l.Loose)
                                {
                                    blk.Margin = new Thickness(0, 0, 0, blk is List ? 0 : 2);
                                }
                                li.Blocks.Add(blk);
                            }
                            if (li.Blocks.Count == 0)
                            {
                                li.Blocks.Add(new Paragraph { Margin = new Thickness(0, 0, 0, 2) });
                            }
                            if (it.Task != null)
                            {
                                var p = li.Blocks.FirstBlock as Paragraph;
                                if (p == null)
                                {
                                    p = new Paragraph { Margin = new Thickness(0, 0, 0, 2) };
                                    li.Blocks.InsertBefore(li.Blocks.FirstBlock, p);
                                }
                                var box = new Run(it.Task == true ? "☑ " : "☐ ") { FontFamily = new FontFamily("Segoe UI Symbol") };
                                if (it.Task == true)
                                {
                                    box.SetResourceReference(TextElement.ForegroundProperty, "B.Accent");
                                }
                                if (p.Inlines.FirstInline != null)
                                {
                                    p.Inlines.InsertBefore(p.Inlines.FirstInline, box);
                                }
                                else
                                {
                                    p.Inlines.Add(box);
                                }
                            }
                            list.ListItems.Add(li);
                        }
                        return list;
                    }
                case TableB t:
                    {
                        var table = new Table { CellSpacing = 0, BorderThickness = new Thickness(1, 1, 0, 0), Margin = new Thickness(0, 2, 0, 12) };
                        table.SetResourceReference(Block.BorderBrushProperty, "B.Stroke");
                        for (var k = 0; k < t.Head.Count; k++)
                        {
                            table.Columns.Add(new TableColumn());
                        }
                        var group = new TableRowGroup();
                        table.RowGroups.Add(group);
                        group.Rows.Add(Row(t.Head, t.Align, true));
                        foreach (var r in t.Rows)
                        {
                            group.Rows.Add(Row(r, t.Align, false));
                        }
                        return table;
                    }
            }
            return new Paragraph();
        }

        private TableRow Row(List<string> cells, char[] align, bool head)
        {
            var row = new TableRow();
            if (head)
            {
                row.FontWeight = FontWeights.SemiBold;
                row.SetResourceReference(TextElement.BackgroundProperty, "B.PanelHi");
            }
            for (var k = 0; k < cells.Count; k++)
            {
                var p = new Paragraph { Margin = new Thickness(0), TextAlignment = align[k] == 'c' ? TextAlignment.Center : align[k] == 'r' ? TextAlignment.Right : TextAlignment.Left };
                AddInlines(p.Inlines, cells[k], 0);
                var cell = new TableCell(p) { Padding = new Thickness(9, 5, 9, 5), BorderThickness = new Thickness(0, 0, 1, 1) };
                cell.SetResourceReference(TableCell.BorderBrushProperty, "B.Stroke");
                row.Cells.Add(cell);
            }
            return row;
        }

        private static void TrimLastMargin(BlockCollection blocks)
        {
            if (blocks.LastBlock != null)
            {
                var m = blocks.LastBlock.Margin;
                blocks.LastBlock.Margin = new Thickness(m.Left, m.Top, m.Right, 0);
            }
        }

        /// <summary>Ancre façon GitHub : minuscules, ponctuation ôtée, espaces en tirets.</summary>
        private static string Slug(string heading)
        {
            var plain = Regex.Replace(heading, @"!?\[([^\]]*)\]\([^)]*\)", "$1");
            var sb = new StringBuilder();
            foreach (var c in plain.ToLowerInvariant())
            {
                if (char.IsLetterOrDigit(c) || c == '-' || c == '_')
                {
                    sb.Append(c);
                }
                else if (c == ' ')
                {
                    sb.Append('-');
                }
            }
            return sb.ToString();
        }

        // =====================================================================
        // En ligne : échappements, code, emphase, barré, liens, images, liens automatiques
        // =====================================================================

        private static bool IsPunct(char c) => c < 128 && char.IsPunctuation(c) || "$+<=>^`|~".IndexOf(c) >= 0;

        private void AddInlines(InlineCollection into, string s, int depth)
        {
            if (depth > 16)
            {
                into.Add(new Run(s));
                return;
            }
            var sb = new StringBuilder();
            void Flush()
            {
                if (sb.Length > 0)
                {
                    into.Add(new Run(sb.ToString()));
                    sb.Clear();
                }
            }
            var i = 0;
            while (i < s.Length)
            {
                var c = s[i];
                if (c == '\\' && i + 1 < s.Length)
                {
                    if (s[i + 1] == '\n')
                    {
                        Flush();
                        into.Add(new LineBreak());
                        i += 2;
                        continue;
                    }
                    if (IsPunct(s[i + 1]))
                    {
                        sb.Append(s[i + 1]);
                        i += 2;
                        continue;
                    }
                }
                if (c == '\n')
                {
                    var hard = sb.Length >= 2 && sb[sb.Length - 1] == ' ' && sb[sb.Length - 2] == ' ';
                    while (sb.Length > 0 && sb[sb.Length - 1] == ' ')
                    {
                        sb.Length--;
                    }
                    if (hard)
                    {
                        Flush();
                        into.Add(new LineBreak());
                    }
                    else
                    {
                        sb.Append(' ');
                    }
                    i++;
                    while (i < s.Length && s[i] == ' ')
                    {
                        i++;
                    }
                    continue;
                }
                if (c == '`')
                {
                    var k = RunLen(s, i, '`');
                    var close = FindRun(s, i + k, '`', k);
                    if (close < 0)
                    {
                        sb.Append('`', k);
                        i += k;
                        continue;
                    }
                    Flush();
                    var code = s.Substring(i + k, close - i - k).Replace('\n', ' ');
                    if (code.Length >= 2 && code[0] == ' ' && code[code.Length - 1] == ' ' && code.Trim().Length > 0)
                    {
                        code = code.Substring(1, code.Length - 2);
                    }
                    into.Add(CodeRun(code));
                    i = close + k;
                    continue;
                }
                if (c == '!' && i + 1 < s.Length && s[i + 1] == '[' && TryLink(s, i + 1, out var alt, out var src, out var title, out var endImg))
                {
                    Flush();
                    into.Add(ImageInline(alt, src, title));
                    i = endImg;
                    continue;
                }
                if (c == '[' && TryLink(s, i, out var label, out var url, out var ltitle, out var endLink))
                {
                    Flush();
                    var link = MakeLink(url, ltitle);
                    AddInlines(link.Inlines, label, depth + 1);
                    into.Add(link);
                    i = endLink;
                    continue;
                }
                if (c == '<')
                {
                    var m = Regex.Match(s.Substring(i), @"^<((?:https?|mailto):[^\s<>]*|[A-Za-z0-9.!#$%&'*+/=?^_`{|}~-]+@[A-Za-z0-9](?:[A-Za-z0-9-]*[A-Za-z0-9])?(?:\.[A-Za-z0-9-]+)+)>");
                    if (m.Success)
                    {
                        Flush();
                        var target = m.Groups[1].Value;
                        var link = MakeLink(target.Contains(":") ? target : "mailto:" + target, null);
                        link.Inlines.Add(new Run(target));
                        into.Add(link);
                        i += m.Length;
                        continue;
                    }
                }
                if ((c == 'h' || c == 'w') && (i == 0 || char.IsWhiteSpace(s[i - 1]) || s[i - 1] == '('))
                {
                    var m = Regex.Match(s.Substring(i), @"^(?:https?://|www\.)[^\s<]+");
                    if (m.Success)
                    {
                        var u = m.Value.TrimEnd('.', ',', ':', ';', '!', '?', '"', '\'', '*', '_', '~');
                        if (u.EndsWith(")", StringComparison.Ordinal) && u.Count(x => x == ')') > u.Count(x => x == '('))
                        {
                            u = u.Substring(0, u.Length - 1);
                        }
                        if (u.Length > 8)
                        {
                            Flush();
                            var link = MakeLink(u.StartsWith("www.", StringComparison.Ordinal) ? "https://" + u : u, null);
                            link.Inlines.Add(new Run(u));
                            into.Add(link);
                            i += u.Length;
                            continue;
                        }
                    }
                }
                if (c == '*' || c == '_')
                {
                    var k = RunLen(s, i, c);
                    var prev = i > 0 ? s[i - 1] : ' ';
                    var next = i + k < s.Length ? s[i + k] : ' ';
                    var opens = !char.IsWhiteSpace(next) && !(c == '_' && char.IsLetterOrDigit(prev));
                    var done = false;
                    if (opens)
                    {
                        for (var n = Math.Min(3, k); n >= 1 && !done; n--)
                        {
                            var close = FindEmphClose(s, i + n, c, n);
                            if (close < 0)
                            {
                                continue;
                            }
                            Flush();
                            if (k > n)
                            {
                                sb.Append(c, k - n); // délimiteurs en trop : texte
                            }
                            Flush();
                            Span span = n == 1 ? (Span)new Italic() : new Bold();
                            if (n == 3)
                            {
                                var it = new Italic();
                                AddInlines(it.Inlines, s.Substring(i + k, close - i - k), depth + 1);
                                span.Inlines.Add(it);
                            }
                            else
                            {
                                AddInlines(span.Inlines, s.Substring(i + k, close - i - k), depth + 1);
                            }
                            into.Add(span);
                            i = close + n;
                            done = true;
                        }
                    }
                    if (!done)
                    {
                        sb.Append(c, k);
                        i += k;
                    }
                    continue;
                }
                if (c == '~' && i + 1 < s.Length && s[i + 1] == '~')
                {
                    var close = s.IndexOf("~~", i + 2, StringComparison.Ordinal);
                    if (close > i + 2)
                    {
                        Flush();
                        var span = new Span { TextDecorations = TextDecorations.Strikethrough };
                        AddInlines(span.Inlines, s.Substring(i + 2, close - i - 2), depth + 1);
                        into.Add(span);
                        i = close + 2;
                        continue;
                    }
                }
                sb.Append(c);
                i++;
            }
            Flush();
        }

        private static int RunLen(string s, int i, char c)
        {
            var k = 0;
            while (i + k < s.Length && s[i + k] == c)
            {
                k++;
            }
            return k;
        }

        /// <summary>Séquence de exactement <paramref name="k"/> caractères <paramref name="c"/> à partir de <paramref name="from"/>.</summary>
        private static int FindRun(string s, int from, char c, int k)
        {
            for (var j = from; j < s.Length; j++)
            {
                if (s[j] != c)
                {
                    continue;
                }
                var n = RunLen(s, j, c);
                if (n == k)
                {
                    return j;
                }
                j += n - 1;
            }
            return -1;
        }

        private static int FindEmphClose(string s, int from, char c, int n)
        {
            for (var j = from; j + n <= s.Length; j++)
            {
                if (s[j] == '`')
                {
                    var k = RunLen(s, j, '`');
                    var e = FindRun(s, j + k, '`', k);
                    if (e > 0)
                    {
                        j = e + k - 1;
                        continue;
                    }
                }
                if (s[j] != c)
                {
                    continue;
                }
                var run = RunLen(s, j, c);
                if (j > from && run >= n && !char.IsWhiteSpace(s[j - 1]))
                {
                    var after = j + run < s.Length ? s[j + run] : ' ';
                    if (c == '_' && char.IsLetterOrDigit(after))
                    {
                        j += run - 1;
                        continue;
                    }
                    return j + run - n;
                }
                j += run - 1;
            }
            return -1;
        }

        /// <summary>[texte](cible "titre"), [texte][réf], [réf][] ou [réf] ; <paramref name="i"/> pointe sur « [ ».</summary>
        private bool TryLink(string s, int i, out string text, out string url, out string title, out int end)
        {
            text = url = title = null;
            end = i;
            var depth = 0;
            var j = i;
            for (; j < s.Length; j++)
            {
                if (s[j] == '\\')
                {
                    j++;
                    continue;
                }
                if (s[j] == '`')
                {
                    var k = RunLen(s, j, '`');
                    var e = FindRun(s, j + k, '`', k);
                    if (e > 0)
                    {
                        j = e + k - 1;
                        continue;
                    }
                    j += k - 1;
                    continue;
                }
                if (s[j] == '[')
                {
                    depth++;
                }
                else if (s[j] == ']' && --depth == 0)
                {
                    break;
                }
            }
            if (j >= s.Length)
            {
                return false;
            }
            text = s.Substring(i + 1, j - i - 1);
            var p = j + 1;
            if (p < s.Length && s[p] == '(')
            {
                p++;
                while (p < s.Length && s[p] == ' ')
                {
                    p++;
                }
                var sb = new StringBuilder();
                if (p < s.Length && s[p] == '<')
                {
                    var close = s.IndexOf('>', p);
                    if (close < 0)
                    {
                        return false;
                    }
                    sb.Append(s, p + 1, close - p - 1);
                    p = close + 1;
                }
                else
                {
                    var paren = 0;
                    for (; p < s.Length; p++)
                    {
                        var c = s[p];
                        if (c == '\\' && p + 1 < s.Length && IsPunct(s[p + 1]))
                        {
                            sb.Append(s[++p]);
                            continue;
                        }
                        if (char.IsWhiteSpace(c))
                        {
                            break;
                        }
                        if (c == '(')
                        {
                            paren++;
                        }
                        else if (c == ')')
                        {
                            if (paren == 0)
                            {
                                break;
                            }
                            paren--;
                        }
                        sb.Append(c);
                    }
                }
                while (p < s.Length && char.IsWhiteSpace(s[p]))
                {
                    p++;
                }
                if (p < s.Length && (s[p] == '"' || s[p] == '\'' || s[p] == '('))
                {
                    var q = s[p] == '(' ? ')' : s[p];
                    var close = s.IndexOf(q, p + 1);
                    if (close < 0)
                    {
                        return false;
                    }
                    title = s.Substring(p + 1, close - p - 1);
                    p = close + 1;
                    while (p < s.Length && char.IsWhiteSpace(s[p]))
                    {
                        p++;
                    }
                }
                if (p >= s.Length || s[p] != ')')
                {
                    return false;
                }
                url = sb.ToString();
                end = p + 1;
                return true;
            }
            var key = text;
            if (p < s.Length && s[p] == '[')
            {
                var close = s.IndexOf(']', p + 1);
                if (close > p + 1)
                {
                    key = s.Substring(p + 1, close - p - 1);
                }
                if (close > 0)
                {
                    p = close + 1;
                }
            }
            if (_refs.TryGetValue(Norm(key), out var r))
            {
                url = r.Url;
                title = r.Title;
                end = p;
                return true;
            }
            return false;
        }

        private Run CodeRun(string code)
        {
            var r = new Run(code) { FontSize = 12.5 };
            r.SetResourceReference(TextElement.FontFamilyProperty, "FontMono");
            r.SetResourceReference(TextElement.BackgroundProperty, "B.PanelHi");
            return r;
        }

        // ---------- Liens ----------

        private Hyperlink MakeLink(string url, string title)
        {
            var h = new Hyperlink { Cursor = Cursors.Hand, TextDecorations = null };
            var (ok, what) = Describe(url);
            h.SetResourceReference(TextElement.ForegroundProperty, ok ? "B.Accent" : "B.Dim"); // lien refusé : grisé, l'infobulle dit pourquoi
            h.ToolTip = (string.IsNullOrEmpty(title) ? "" : title + "\n") + url + (ok ? "" : "\n" + what);
            h.MouseEnter += (s, e) => h.TextDecorations = TextDecorations.Underline;
            h.MouseLeave += (s, e) => h.TextDecorations = null;
            h.Click += (s, e) =>
            {
                e.Handled = true;
                Follow(url);
            };
            return h;
        }

        private (bool Ok, string Why) Describe(string url)
        {
            if (string.IsNullOrEmpty(url))
            {
                return (false, "Lien vide.");
            }
            if (url.StartsWith("#", StringComparison.Ordinal))
            {
                return (true, null);
            }
            if (Uri.TryCreate(url, UriKind.Absolute, out var u))
            {
                return u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps ? (true, null) : (false, "Lien « " + u.Scheme + ": » non ouvert : seuls http et https s'ouvrent depuis l'aperçu.");
            }
            return (true, null);
        }

        private void Follow(string url)
        {
            if (string.IsNullOrEmpty(url))
            {
                return;
            }
            if (url.StartsWith("#", StringComparison.Ordinal))
            {
                if (_anchors.TryGetValue(Uri.UnescapeDataString(url.Substring(1)), out var target))
                {
                    target.BringIntoView();
                }
                return;
            }
            if (Uri.TryCreate(url, UriKind.Absolute, out var u))
            {
                if (u.Scheme != Uri.UriSchemeHttp && u.Scheme != Uri.UriSchemeHttps)
                {
                    Toast.Show("Lien non ouvert : seuls les liens http et https s'ouvrent depuis l'aperçu.", ToastKind.Warn);
                    return;
                }
                try
                {
                    Process.Start(new ProcessStartInfo(u.AbsoluteUri) { UseShellExecute = true });
                }
                catch (Exception ex)
                {
                    Toast.Show("Lien impossible à ouvrir : " + ex.Message, ToastKind.Error);
                }
                return;
            }
            // Relatif : un fichier du dossier, confié à l'hôte (ouvert dans l'éditeur, jamais exécuté).
            var rel = url;
            var cut = rel.IndexOfAny(new[] { '#', '?' });
            if (cut >= 0)
            {
                rel = rel.Substring(0, cut);
            }
            string full = null;
            try
            {
                full = Inside(Uri.UnescapeDataString(rel));
            }
            catch (UriFormatException) { }
            if (full == null)
            {
                Toast.Show("Lien hors du dossier autorisé : non ouvert.", ToastKind.Warn);
                return;
            }
            if (!File.Exists(full))
            {
                Toast.Show("Fichier introuvable : " + rel, ToastKind.Warn);
                return;
            }
            if (LocalLinkRequested != null)
            {
                LocalLinkRequested(full);
            }
            else
            {
                Toast.Show("Lien local : " + rel, ToastKind.Info);
            }
        }

        /// <summary>Chemin relatif résolu depuis le dossier du fichier, seulement s'il reste sous le dossier autorisé (pas d'UNC, pas de lecteur, pas de flux NTFS).</summary>
        private string Inside(string rel)
        {
            if (string.IsNullOrEmpty(_base) || string.IsNullOrEmpty(rel))
            {
                return null;
            }
            rel = rel.Replace('/', '\\');
            if (rel.IndexOf(':') >= 0 || rel.StartsWith("\\", StringComparison.Ordinal) || rel.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
            {
                return null;
            }
            try
            {
                var full = Path.GetFullPath(Path.Combine(_base, rel));
                var root = Path.GetFullPath(string.IsNullOrEmpty(_root) ? _base : _root).TrimEnd('\\') + "\\";
                return full.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? full : null;
            }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException || ex is System.Security.SecurityException)
            {
                return null;
            }
        }

        // ---------- Images ----------

        private Inline ImageInline(string alt, string src, string title)
        {
            alt = string.IsNullOrWhiteSpace(alt) ? "image" : alt;
            if (string.IsNullOrWhiteSpace(src))
            {
                return Placeholder("Image sans source : " + alt, null);
            }
            if (Uri.TryCreate(src, UriKind.Absolute, out var u))
            {
                if (u.Scheme != Uri.UriSchemeHttps)
                {
                    return Placeholder("Image non chargée (" + alt + ") : seules les images locales ou https s'affichent.", null);
                }
                if (!_remoteAllowed.Contains(u.AbsoluteUri))
                {
                    return Placeholder("Image distante sur " + u.Host + " (" + alt + ") : cliquer pour la charger.", () =>
                    {
                        _remoteAllowed.Add(u.AbsoluteUri);
                        Rerender();
                    });
                }
                try
                {
                    var bi = new BitmapImage();
                    bi.BeginInit();
                    bi.UriSource = u;
                    bi.CacheOption = BitmapCacheOption.OnLoad;
                    bi.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
                    bi.EndInit();
                    return Picture(bi, alt, title ?? u.AbsoluteUri);
                }
                catch (Exception)
                {
                    return Placeholder("Image distante illisible : " + alt, null);
                }
            }
            var rel = src;
            var cut = rel.IndexOfAny(new[] { '#', '?' });
            if (cut >= 0)
            {
                rel = rel.Substring(0, cut);
            }
            string full;
            try
            {
                full = Inside(Uri.UnescapeDataString(rel));
            }
            catch (UriFormatException)
            {
                full = null;
            }
            if (full == null)
            {
                return Placeholder("Image hors du dossier autorisé, non affichée : " + alt, null);
            }
            if (Path.GetExtension(full).Equals(".svg", StringComparison.OrdinalIgnoreCase))
            {
                return Placeholder("Image SVG (" + alt + ") : non affichée par l'aperçu.", null);
            }
            if (!ImageExt.Contains(Path.GetExtension(full)))
            {
                return Placeholder("Format d'image non pris en charge : " + alt, null);
            }
            var img = LoadLocal(full);
            return img == null ? Placeholder("Image introuvable ou illisible : " + rel, null) : Picture(img, alt, title ?? rel);
        }

        private static BitmapSource LoadLocal(string full)
        {
            try
            {
                var fi = new FileInfo(full);
                if (!fi.Exists || fi.Length > MaxImageBytes)
                {
                    return null;
                }
                if (ImageCache.TryGetValue(full, out var hit) && hit.Stamp == fi.LastWriteTimeUtc && hit.Len == fi.Length)
                {
                    return hit.Img;
                }
                var bytes = File.ReadAllBytes(full);
                var bi = new BitmapImage();
                bi.BeginInit();
                bi.CacheOption = BitmapCacheOption.OnLoad;
                bi.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
                bi.StreamSource = new MemoryStream(bytes);
                bi.EndInit();
                bi.Freeze();
                if (ImageCache.Count > 64)
                {
                    ImageCache.Clear();
                }
                ImageCache[full] = (fi.LastWriteTimeUtc, fi.Length, bi);
                return bi;
            }
            catch (Exception)
            {
                return null;
            } // fichier verrouillé, image corrompue, codec absent : l'emplacement le dit
        }

        private Inline Picture(BitmapSource src, string alt, string tip)
        {
            var img = new Image { Source = src, Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly, ToolTip = alt + (string.IsNullOrEmpty(tip) ? "" : "\n" + tip), Margin = new Thickness(0, 2, 0, 2) };
            if (!src.IsDownloading && src.PixelWidth > 0)
            {
                img.Width = src.Width;
            }
            else if (src is BitmapImage bi)
            {
                bi.DownloadCompleted += (s, e) => img.Width = bi.Width;
                bi.DownloadFailed += (s, e) => img.ToolTip = "Téléchargement impossible : " + alt;
            }
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
            _images.Add(img);
            img.MaxWidth = Math.Max(60, _viewer.ActualWidth - 72);
            return new InlineUIContainer(img) { BaselineAlignment = BaselineAlignment.Bottom };
        }

        private Inline Placeholder(string text, Action click)
        {
            var t = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap };
            t.Inlines.Add(new Run(click != null ? "" : "") { FontFamily = new FontFamily("Segoe MDL2 Assets") });
            t.Inlines.Add(new Run("  " + text));
            t.SetResourceReference(TextBlock.ForegroundProperty, click != null ? "B.Accent" : "B.Dim");
            var b = new Border { Child = t, Padding = new Thickness(10, 6, 10, 6), CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1), Margin = new Thickness(0, 2, 0, 2) };
            b.SetResourceReference(Border.BackgroundProperty, "B.PanelHi");
            b.SetResourceReference(Border.BorderBrushProperty, "B.Stroke");
            if (click != null)
            {
                b.Cursor = Cursors.Hand;
                b.ToolTip = "Rien n'est téléchargé sans ce clic.";
                b.MouseLeftButtonUp += (s, e) =>
                {
                    e.Handled = true;
                    click();
                };
            }
            return new InlineUIContainer(b) { BaselineAlignment = BaselineAlignment.Bottom };
        }
    }

    /// <summary>
    /// Éditeur et aperçu Markdown côte à côte : enveloppe la zone d'édition existante (colonne de gauche), avec un séparateur
    /// et l'aperçu à droite. Trois modes : éditeur seul, côte à côte, aperçu seul. Hors Markdown, l'éditeur occupe tout.
    /// </summary>
    public sealed class MarkdownSplitView : Grid
    {
        private readonly UIElement _editorArea;
        private readonly ColumnDefinition _edCol, _splitCol, _pvCol;
        private readonly GridSplitter _split;
        private CodeEditor _ed;
        private string _path, _root;
        private PreviewMode _mode = PreviewMode.Off;
        private double _ratio = 1; // largeur éditeur / largeur aperçu
        private bool _syncing;

        public MarkdownPreview Preview { get; }

        /// <summary>Le mode a changé (bouton œil à mettre à jour).</summary>
        public event Action ModeChanged;

        /// <summary>Synchroniser le défilement de l'aperçu sur celui de l'éditeur (côte à côte).</summary>
        public bool SyncScroll { get; set; } = true;

        public MarkdownSplitView(UIElement editorArea)
        {
            _editorArea = editorArea;
            _edCol = new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 0 };
            _splitCol = new ColumnDefinition { Width = new GridLength(0) };
            _pvCol = new ColumnDefinition { Width = new GridLength(0), MinWidth = 0 };
            ColumnDefinitions.Add(_edCol);
            ColumnDefinitions.Add(_splitCol);
            ColumnDefinitions.Add(_pvCol);
            Children.Add(editorArea);
            _split = new GridSplitter { Width = 5, HorizontalAlignment = HorizontalAlignment.Stretch, ResizeBehavior = GridResizeBehavior.PreviousAndNext, ResizeDirection = GridResizeDirection.Columns, Visibility = Visibility.Collapsed, Focusable = false, ToolTip = "Glisser pour répartir l'éditeur et l'aperçu" };
            _split.SetResourceReference(BackgroundProperty, "B.Stroke");
            _split.DragCompleted += (s, e) =>
            {
                if (_pvCol.ActualWidth > 0)
                {
                    _ratio = Math.Max(.1, Math.Min(10, _edCol.ActualWidth / _pvCol.ActualWidth));
                }
            };
            SetColumn(_split, 1);
            Children.Add(_split);
            Preview = new MarkdownPreview { Visibility = Visibility.Collapsed };
            SetColumn(Preview, 2);
            Children.Add(Preview);
        }

        public PreviewMode Mode
        {
            get => _mode;
            set
            {
                if (_mode == value)
                {
                    return;
                }
                _mode = value;
                Apply();
                RenderNow();
                ModeChanged?.Invoke();
            }
        }

        /// <summary>Le document attaché est du Markdown : le bouton œil a un sens.</summary>
        public bool Available => _ed != null && MarkdownPreview.IsMarkdown(_path);

        public bool Showing => Available && _mode != PreviewMode.Off;

        /// <summary>Éditeur seul → côte à côte → aperçu seul → éditeur seul.</summary>
        public PreviewMode Cycle()
        {
            Mode = _mode == PreviewMode.Off ? PreviewMode.Split : _mode == PreviewMode.Split ? PreviewMode.PreviewOnly : PreviewMode.Off;
            return _mode;
        }

        /// <summary>Document courant (null : aucun). <paramref name="root"/> : dossier ouvert, sous lequel images et liens locaux sont permis.</summary>
        public void Attach(CodeEditor ed, string path, string root = null)
        {
            if (_ed != null)
            {
                _ed.Box.TextChanged -= OnText;
                _ed.Box.RemoveHandler(ScrollViewer.ScrollChangedEvent, (ScrollChangedEventHandler)OnScroll);
            }
            _ed = ed;
            _path = path;
            _root = root;
            if (_ed != null)
            {
                _ed.Box.TextChanged += OnText;
                _ed.Box.AddHandler(ScrollViewer.ScrollChangedEvent, (ScrollChangedEventHandler)OnScroll);
            }
            Apply();
            RenderNow();
            ModeChanged?.Invoke();
        }

        private string Folder => string.IsNullOrEmpty(_path) ? null : Path.GetDirectoryName(_path);

        /// <summary>Dossier autorisé : le dossier ouvert s'il contient le fichier, sinon le dossier du fichier.</summary>
        private string Root
        {
            get
            {
                var f = Folder;
                if (string.IsNullOrEmpty(_root) || f == null)
                {
                    return f;
                }
                var r = _root.TrimEnd('\\') + "\\";
                return (f.TrimEnd('\\') + "\\").StartsWith(r, StringComparison.OrdinalIgnoreCase) ? _root : f;
            }
        }

        private void RenderNow()
        {
            if (Showing)
            {
                Preview.Render(_ed.Text, Folder, Root);
            }
        }

        private void OnText(object sender, TextChangedEventArgs e)
        {
            if (Showing)
            {
                Preview.Schedule(_ed.Text, Folder, Root);
            }
        }

        private void OnScroll(object sender, ScrollChangedEventArgs e)
        {
            if (!SyncScroll || _syncing || _mode != PreviewMode.Split || !Showing || e.VerticalChange == 0)
            {
                return;
            }
            var max = e.ExtentHeight - e.ViewportHeight;
            if (max <= 0)
            {
                return;
            }
            _syncing = true;
            try
            {
                Preview.ScrollToRatio(e.VerticalOffset / max);
            }
            finally
            {
                _syncing = false;
            }
        }

        private void Apply()
        {
            if (!Showing)
            {
                _edCol.Width = new GridLength(1, GridUnitType.Star);
                _splitCol.Width = new GridLength(0);
                _pvCol.Width = new GridLength(0);
                _split.Visibility = Visibility.Collapsed;
                Preview.Visibility = Visibility.Collapsed;
                _editorArea.Visibility = Visibility.Visible;
                return;
            }
            Preview.Visibility = Visibility.Visible;
            if (_mode == PreviewMode.Split)
            {
                _edCol.Width = new GridLength(_ratio, GridUnitType.Star);
                _splitCol.Width = new GridLength(5);
                _pvCol.Width = new GridLength(1, GridUnitType.Star);
                _split.Visibility = Visibility.Visible;
                _editorArea.Visibility = Visibility.Visible;
            }
            else
            {
                _edCol.Width = new GridLength(0);
                _splitCol.Width = new GridLength(0);
                _pvCol.Width = new GridLength(1, GridUnitType.Star);
                _split.Visibility = Visibility.Collapsed;
                _editorArea.Visibility = Visibility.Collapsed;
            }
        }
    }
}
