using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Vigie.Core;

namespace Vigie.Visual
{
    /// <summary>
    /// Éditeur de code sans dépendance : une TextBox native pour la saisie (annuler, sélection, IME, presse-papiers),
    /// au texte transparent, posée sur un calque qui redessine en couleur les seules lignes visibles.
    /// Chaque morceau est placé d'après la position que la TextBox donne au caractère : le calque ne peut pas se décaler.
    /// </summary>
    public sealed class CodeEditor : Grid
    {
        public const double FontSize = 13;
        private static readonly string[] Faces = { "Cascadia Mono", "Consolas", "Courier New" };

        public readonly TextBox Box;
        private readonly Layer _layer;
        private readonly Gutter _gutter;
        private SyntaxLang _lang = Syntax.Plain;
        private string _indent = "    ";

        // Texte et débuts de ligne relus une fois par image, état des blocs (commentaires…) au début de chaque ligne.
        private string _text = "";
        private readonly List<int> _starts = new List<int> { 0 };
        private readonly List<int> _states = new List<int> { 0 };
        private bool _textDirty = true;

        internal readonly Typeface Face;

        public event Action CaretMoved;

        public CodeEditor()
        {
            var family = Faces.FirstOrDefault(f => Fonts.SystemFontFamilies.Any(x => x.Source.Equals(f, StringComparison.OrdinalIgnoreCase))) ?? "Consolas";
            Face = new Typeface(new FontFamily(family), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

            Box = new TextBox
            {
                // Modèle par défaut de WPF : le style de Vigie poserait marges et couleurs que le calque ne connaît pas.
                Style = new Style(typeof(TextBox)),
                FontFamily = Face.FontFamily,
                FontSize = FontSize,
                AcceptsReturn = true,
                AcceptsTab = true,
                TextWrapping = TextWrapping.NoWrap,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Background = Brushes.Transparent,
                Foreground = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(4, 2, 4, 2),
                UndoLimit = 2000,
                SelectionOpacity = .38,
                IsInactiveSelectionHighlightEnabled = true,
            };
            Box.SetResourceReference(TextBoxBase.CaretBrushProperty, "B.Text");
            Box.SetResourceReference(TextBoxBase.SelectionBrushProperty, "B.Accent");
            TextOptions.SetTextFormattingMode(Box, TextFormattingMode.Display);

            _layer = new Layer(this);
            _gutter = new Gutter(this);

            ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            ColumnDefinitions.Add(new ColumnDefinition());
            Children.Add(_gutter);
            SetColumn(_layer, 1);
            SetColumn(Box, 1);
            Children.Add(_layer);
            Children.Add(Box);

            Box.TextChanged += (s, e) =>
            {
                var from = e.Changes.Count == 0 ? 0 : e.Changes.Min(c => c.Offset);
                Invalidate(from);
            };
            Box.SelectionChanged += (s, e) =>
            {
                Redraw();
                CaretMoved?.Invoke();
            };
            Box.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((s, e) => Redraw()));
            Box.SizeChanged += (s, e) => Redraw();
            Box.PreviewKeyDown += OnKey;
            Loaded += (s, e) => ThemeManager.Changed += Redraw;
            Unloaded += (s, e) => ThemeManager.Changed -= Redraw;
        }

        public SyntaxLang Lang
        {
            get => _lang;
            set
            {
                _lang = value ?? Syntax.Plain;
                Invalidate(0);
            }
        }

        /// <summary>Ce qu'insère la touche Tab : des espaces ou une tabulation.</summary>
        public string IndentUnit
        {
            get => _indent;
            set => _indent = string.IsNullOrEmpty(value) ? "\t" : value;
        }

        public string Text
        {
            get => Box.Text;
            set
            {
                Box.Text = value ?? "";
                Box.CaretIndex = 0;
                Box.ScrollToHome();
                Invalidate(0);
            }
        }

        public int CaretLine => Math.Max(0, Box.GetLineIndexFromCharacterIndex(Box.CaretIndex));
        public int CaretColumn => Box.CaretIndex - Math.Max(0, Box.GetCharacterIndexFromLineIndex(Math.Max(0, CaretLine)));

        private void Invalidate(int offset)
        {
            _textDirty = true;
            Sync();
            var line = LineOf(offset);
            if (_states.Count > line + 1)
            {
                _states.RemoveRange(line + 1, _states.Count - line - 1);
            }
            Redraw();
        }

        private void Redraw()
        {
            _layer.InvalidateVisual();
            _gutter.InvalidateVisual();
        }

        private void Sync()
        {
            if (!_textDirty)
            {
                return;
            }
            _textDirty = false;
            _text = Box.Text;
            _starts.Clear();
            _starts.Add(0);
            for (var i = 0; i < _text.Length; i++)
            {
                var c = _text[i];
                if (c == '\r' && i + 1 < _text.Length && _text[i + 1] == '\n')
                {
                    i++;
                    _starts.Add(i + 1);
                }
                else if (c == '\n' || c == '\r')
                {
                    _starts.Add(i + 1);
                }
            }
        }

        private int LineOf(int offset)
        {
            var i = _starts.BinarySearch(offset);
            return Math.Max(0, i >= 0 ? i : ~i - 1);
        }

        private string LineText(int line)
        {
            if (line < 0 || line >= _starts.Count)
            {
                return "";
            }
            var start = _starts[line];
            var end = line + 1 < _starts.Count ? _starts[line + 1] : _text.Length;
            while (end > start && (_text[end - 1] == '\n' || _text[end - 1] == '\r'))
            {
                end--;
            }
            return _text.Substring(start, end - start);
        }

        /// <summary>Jetons d'une ligne, après avoir propagé l'état des blocs depuis la dernière ligne connue.</summary>
        internal List<Span> Tokens(int line, string text)
        {
            Sync();
            var none = 0;
            if (!_lang.HasBlocks)
            {
                return _lang.Tokenize(text, ref none);
            }
            while (_states.Count <= line && _states.Count <= _starts.Count)
            {
                var st = _states[_states.Count - 1];
                _lang.Tokenize(LineText(_states.Count - 1), ref st);
                _states.Add(st);
            }
            var state = line < _states.Count ? _states[line] : 0;
            return _lang.Tokenize(text, ref state);
        }

        // ---------- Clavier ----------

        private void OnKey(object sender, KeyEventArgs e)
        {
            var mods = Keyboard.Modifiers;
            if (e.Key == Key.Tab && (mods & (ModifierKeys.Control | ModifierKeys.Alt)) == 0)
            {
                e.Handled = true;
                var shift = mods.HasFlag(ModifierKeys.Shift);
                if (shift || Box.SelectedText.IndexOf('\n') >= 0)
                {
                    Shift(!shift);
                }
                else
                {
                    Insert(_indent == "\t" ? "\t" : Pad());
                }
            }
            else if (e.Key == Key.Enter && mods == ModifierKeys.None)
            {
                e.Handled = true;
                Sync();
                var caret = Box.SelectionStart;
                var start = LineStartOf(caret);
                var before = _text.Substring(start, caret - start);
                var lead = new string(before.TakeWhile(c => c == ' ' || c == '\t').ToArray());
                var trimmed = before.TrimEnd();
                if (trimmed.Length > 0 && _lang.Opens.IndexOf(trimmed[trimmed.Length - 1]) >= 0)
                {
                    lead += _indent;
                }
                Insert("\n" + lead);
            }
            else if (e.Key == Key.Back && mods == ModifierKeys.None && Box.SelectionLength == 0 && _indent != "\t")
            {
                // Retour arrière dans l'indentation : un niveau d'un coup, comme les éditeurs de code.
                Sync();
                var caret = Box.CaretIndex;
                var start = LineStartOf(caret);
                var before = _text.Substring(start, caret - start);
                if (before.Length > 0 && before.All(c => c == ' '))
                {
                    var n = (before.Length - 1) % _indent.Length + 1;
                    e.Handled = true;
                    Box.Select(caret - n, n);
                    Box.SelectedText = "";
                }
            }
        }

        /// <summary>Espaces jusqu'au prochain multiple de l'indentation.</summary>
        private string Pad()
        {
            Sync();
            var col = Box.CaretIndex - LineStartOf(Box.CaretIndex);
            var n = _indent.Length - col % _indent.Length;
            return new string(' ', n);
        }

        private int LineStartOf(int offset)
        {
            Sync();
            return _starts[LineOf(offset)];
        }

        private void Insert(string text)
        {
            var at = Box.SelectionStart;
            Box.SelectedText = text;
            Box.Select(at + text.Length, 0);
        }

        private void Shift(bool indent)
        {
            Sync();
            var selStart = Box.SelectionStart;
            var selEnd = selStart + Box.SelectionLength;
            var first = LineOf(selStart);
            var last = LineOf(Math.Max(selStart, selEnd - (selEnd > selStart ? 1 : 0)));
            var from = _starts[first];
            var to = last + 1 < _starts.Count ? _starts[last + 1] : _text.Length;
            var block = _text.Substring(from, to - from);
            var lines = block.Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                if (i == lines.Length - 1 && lines[i].Length == 0)
                {
                    break;
                }
                if (indent)
                {
                    lines[i] = lines[i].Trim().Length == 0 ? lines[i] : _indent + lines[i];
                }
                else if (lines[i].StartsWith("\t", StringComparison.Ordinal))
                {
                    lines[i] = lines[i].Substring(1);
                }
                else
                {
                    var n = 0;
                    while (n < lines[i].Length && n < Math.Max(1, _indent.Length) && lines[i][n] == ' ')
                    {
                        n++;
                    }
                    lines[i] = lines[i].Substring(n);
                }
            }
            var result = string.Join("\n", lines);
            Box.Select(from, to - from);
            Box.SelectedText = result;
            Box.Select(from, result.Length - (result.EndsWith("\n", StringComparison.Ordinal) ? 1 : 0));
        }

        // ---------- Recherche ----------

        public bool Find(string what, bool backward = false)
        {
            if (string.IsNullOrEmpty(what))
            {
                return false;
            }
            var text = Box.Text;
            int at;
            if (backward)
            {
                var from = Box.SelectionStart - 1;
                at = from < 0 ? -1 : text.LastIndexOf(what, from, StringComparison.OrdinalIgnoreCase);
                if (at < 0)
                {
                    at = text.LastIndexOf(what, StringComparison.OrdinalIgnoreCase);
                }
            }
            else
            {
                var from = Math.Min(text.Length, Box.SelectionStart + Box.SelectionLength);
                at = text.IndexOf(what, from, StringComparison.OrdinalIgnoreCase);
                if (at < 0)
                {
                    at = text.IndexOf(what, StringComparison.OrdinalIgnoreCase);
                }
            }
            if (at < 0)
            {
                return false;
            }
            Reveal(at, what.Length);
            return true;
        }

        public int Count(string what)
        {
            if (string.IsNullOrEmpty(what))
            {
                return 0;
            }
            var text = Box.Text;
            var n = 0;
            for (var i = text.IndexOf(what, StringComparison.OrdinalIgnoreCase); i >= 0; i = text.IndexOf(what, i + what.Length, StringComparison.OrdinalIgnoreCase))
            {
                n++;
            }
            return n;
        }

        public void GoToLine(int line)
        {
            Sync();
            line = Math.Max(1, Math.Min(_starts.Count, line)) - 1;
            Reveal(_starts[line], 0);
        }

        private void Reveal(int at, int length)
        {
            Box.Focus();
            Box.Select(at, length);
            var line = Box.GetLineIndexFromCharacterIndex(at);
            if (line >= 0)
            {
                Box.ScrollToLine(line);
            }
            var rect = Box.GetRectFromCharacterIndex(at);
            if (!rect.IsEmpty && (rect.Left < 0 || rect.Right > Box.ViewportWidth))
            {
                Box.ScrollToHorizontalOffset(Math.Max(0, Box.HorizontalOffset + rect.Left - Box.ViewportWidth / 3));
            }
        }

        // ---------- Couleurs ----------

        internal Brush BrushOf(Tok kind)
        {
            var t = ThemeManager.Current;
            var light = t.Light;
            string hex;
            switch (kind)
            {
                case Tok.Comment:
                    hex = light ? "#6B7688" : "#7D889A";
                    break;
                case Tok.String:
                    hex = light ? "#0B7F58" : "#6EE7B7";
                    break;
                case Tok.Number:
                    hex = light ? "#B45309" : "#FDBA74";
                    break;
                case Tok.Keyword:
                    hex = light ? "#7A2FC2" : "#C58AF9";
                    break;
                case Tok.Type:
                    hex = light ? "#0B7F8E" : "#2FD6FF";
                    break;
                case Tok.Key:
                    hex = light ? "#1F4FD0" : "#93C0FF";
                    break;
                case Tok.Constant:
                    hex = light ? "#C2410C" : "#FB923C";
                    break;
                case Tok.Variable:
                    hex = light ? "#C4233F" : "#FF8591";
                    break;
                case Tok.Tag:
                    hex = light ? "#1F4FD0" : "#5B9DFF";
                    break;
                case Tok.Attr:
                    hex = light ? "#8F5E12" : "#FDE68A";
                    break;
                case Tok.Section:
                    hex = light ? "#7A2FC2" : "#DDB8FF";
                    break;
                case Tok.Heading: return ThemeManager.Brush(t.Accent);
                case Tok.Punct: return ThemeManager.Brush(t.Dim);
                case Tok.Error: case Tok.Removed: return ThemeManager.Brush(t.Bad);
                case Tok.Warn: return ThemeManager.Brush(t.Warn);
                case Tok.Ok: case Tok.Added: return ThemeManager.Brush(t.Good);
                default: return ThemeManager.Brush(t.Text);
            }
            return ThemeManager.Brush(ThemeDef.C(hex));
        }

        internal double Dip => VisualTreeHelper.GetDpi(this).PixelsPerDip;

        /// <summary>Zone visible du texte dans la TextBox, barres de défilement exclues.</summary>
        internal Rect Viewport()
        {
            var sv = Box.Template?.FindName("PART_ContentHost", Box) as ScrollViewer;
            if (sv == null)
            {
                return new Rect(0, 0, Box.ActualWidth, Box.ActualHeight);
            }
            var o = sv.TranslatePoint(new Point(0, 0), Box);
            return new Rect(o.X, o.Y, Math.Max(0, sv.ViewportWidth), Math.Max(0, sv.ViewportHeight));
        }

        /// <summary>Lignes visibles : index, premier caractère, haut de la ligne.</summary>
        internal IEnumerable<(int Line, int Start, double Top)> VisibleLines()
        {
            var first = Box.GetFirstVisibleLineIndex();
            var last = Box.GetLastVisibleLineIndex();
            if (first < 0 || last < first)
            {
                yield break;
            }
            for (var l = first; l <= last; l++)
            {
                var start = Box.GetCharacterIndexFromLineIndex(l);
                if (start < 0)
                {
                    continue;
                }
                var r = Box.GetRectFromCharacterIndex(start);
                if (r.IsEmpty)
                {
                    continue;
                }
                yield return (l, start, r.Top);
            }
        }

        internal string ViewText => _text;

        internal int LineCount { get
        {
            Sync();
            return _starts.Count;
        } }

        private sealed class Layer : FrameworkElement
        {
            private readonly CodeEditor _ed;
            public Layer(CodeEditor ed)
            {
                _ed = ed;
                IsHitTestVisible = false;
                ClipToBounds = true;
            }

            protected override void OnRender(DrawingContext dc)
            {
                var ed = _ed;
                var box = ed.Box;
                if (box.ActualWidth < 1)
                {
                    return;
                }
                ed.Sync();
                var text = ed._text;
                var view = ed.Viewport();
                dc.PushClip(new RectangleGeometry(view));
                var dip = ed.Dip;
                var lineHeight = Math.Max(1, ed.Face.FontFamily.LineSpacing * FontSize);
                var caretLine = box.GetLineIndexFromCharacterIndex(box.CaretIndex);

                foreach (var (line, start, top) in ed.VisibleLines())
                {
                    if (line == caretLine && box.SelectionLength == 0)
                    {
                        dc.DrawRectangle(ThemeManager.Brush(ThemeManager.Current.Text, .05), null, new Rect(view.Left, top, view.Width, lineHeight));
                    }
                    var content = Slice(text, start);
                    if (content.Length == 0)
                    {
                        continue;
                    }

                    // Lignes très longues (JSON minifié…) : seul le morceau visible est mis en forme.
                    var a = 0;
                    var b = content.Length;
                    if (content.Length > 400)
                    {
                        var mid = top + lineHeight / 2;
                        a = Math.Max(0, box.GetCharacterIndexFromPoint(new Point(view.Left + 1, mid), true) - start - 2);
                        b = Math.Min(content.Length, box.GetCharacterIndexFromPoint(new Point(view.Right - 1, mid), true) - start + 3);
                        if (b <= a)
                        {
                            continue;
                        }
                    }

                    var spans = ed.Tokens(line, content);
                    var pos = a;
                    foreach (var s in spans)
                    {
                        var s0 = Math.Max(s.Start, a);
                        var s1 = Math.Min(s.Start + s.Length, b);
                        if (s1 <= s0)
                        {
                            continue;
                        }
                        if (s0 > pos)
                        {
                            Draw(dc, content, start, pos, s0, Tok.Text, top, dip);
                        }
                        Draw(dc, content, start, s0, s1, s.Kind, top, dip);
                        pos = Math.Max(pos, s1);
                    }
                    if (pos < b)
                    {
                        Draw(dc, content, start, pos, b, Tok.Text, top, dip);
                    }
                }
                dc.Pop();
            }

            private static string Slice(string text, int start)
            {
                if (start >= text.Length)
                {
                    return "";
                }
                var end = start;
                while (end < text.Length && text[end] != '\n' && text[end] != '\r')
                {
                    end++;
                }
                return text.Substring(start, end - start);
            }

            /// <summary>Un morceau sans tabulation est dessiné là où la TextBox place son premier caractère.</summary>
            private void Draw(DrawingContext dc, string content, int lineStart, int from, int to, Tok kind, double top, double dip)
            {
                var brush = _ed.BrushOf(kind);
                var i = from;
                while (i < to)
                {
                    while (i < to && (content[i] == '\t' || content[i] == ' '))
                    {
                        i++;
                    }
                    if (i >= to)
                    {
                        break;
                    }
                    var j = i;
                    while (j < to && content[j] != '\t')
                    {
                        j++;
                    }
                    var piece = content.Substring(i, j - i);
                    var r = _ed.Box.GetRectFromCharacterIndex(lineStart + i);
                    if (!r.IsEmpty)
                    {
                        var ft = new FormattedText(piece, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, _ed.Face, FontSize, brush, null, TextFormattingMode.Display, dip);
                        if (kind == Tok.Heading || kind == Tok.Section)
                        {
                            ft.SetFontWeight(FontWeights.SemiBold);
                        }
                        if (kind == Tok.Comment)
                        {
                            ft.SetFontStyle(FontStyles.Italic);
                        }
                        dc.DrawText(ft, new Point(r.Left, top));
                    }
                    i = j;
                }
            }
        }

        private sealed class Gutter : FrameworkElement
        {
            private readonly CodeEditor _ed;
            public Gutter(CodeEditor ed)
            {
                _ed = ed;
                ClipToBounds = true;
                IsHitTestVisible = false;
            }

            private double DigitWidth()
            {
                var ft = new FormattedText("0", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, _ed.Face, FontSize - 1, Brushes.Black, _ed.Dip);
                return ft.WidthIncludingTrailingWhitespace;
            }

            protected override Size MeasureOverride(Size available)
            {
                var digits = Math.Max(3, _ed.LineCount.ToString(CultureInfo.InvariantCulture).Length);
                return new Size(Math.Ceiling(digits * DigitWidth() + 18), 0);
            }

            protected override void OnRender(DrawingContext dc)
            {
                var t = ThemeManager.Current;
                dc.DrawRectangle(ThemeManager.Brush(t.Text, .03), null, new Rect(0, 0, ActualWidth, ActualHeight));
                dc.DrawRectangle(ThemeManager.Brush(t.Text, .08), null, new Rect(ActualWidth - 1, 0, 1, ActualHeight));
                if (_ed.Box.ActualWidth < 1)
                {
                    return;
                }
                var view = _ed.Viewport();
                dc.PushClip(new RectangleGeometry(new Rect(0, view.Top, ActualWidth, view.Height)));
                var caret = _ed.Box.GetLineIndexFromCharacterIndex(_ed.Box.CaretIndex);
                var dim = ThemeManager.Brush(t.Dim, .75);
                var hi = ThemeManager.Brush(t.Text);
                var dip = _ed.Dip;
                foreach (var (line, _, top) in _ed.VisibleLines())
                {
                    var ft = new FormattedText((line + 1).ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture, FlowDirection.LeftToRight, _ed.Face, FontSize - 1, line == caret ? hi : dim, dip);
                    dc.DrawText(ft, new Point(ActualWidth - 10 - ft.WidthIncludingTrailingWhitespace, top + 1));
                }
                dc.Pop();
                // La largeur suit le nombre de chiffres : 999 → 1000 lignes élargit la marge.
                if (Math.Abs(MeasureOverride(Size.Empty).Width - ActualWidth) > .5)
                {
                    InvalidateMeasure();
                }
            }
        }
    }
}
