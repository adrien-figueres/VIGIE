using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Vigie.Core;
using Vigie.Core.Term;

namespace Vigie.Visual
{
    /// <summary>
    /// Affichage et saisie d'une <see cref="TermSession"/>. Le flux remplit la grille à son rythme ;
    /// un minuteur redessine au plus 30 fois par seconde, et seulement les lignes qui ont changé.
    /// </summary>
    public sealed class TerminalView : Grid
    {
        private const int FramesMs = 33, WheelLines = 3;

        private readonly TermSurface _surface;
        private readonly ScrollBar _bar = new ScrollBar { Orientation = Orientation.Vertical, Width = 10, SmallChange = 1, LargeChange = 10 };
        private readonly DispatcherTimer _timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(FramesMs) };
        private readonly TermSession _session;
        private int _scroll;
        private long _lastRevision = -1;
        private int _lastScroll = -1;
        private bool _updatingBar;

        private bool _selecting, _hasSelection;
        private long _anchorLine, _caretLine;
        private int _anchorCol, _caretCol;

        public TermSession Session => _session;

        /// <summary>Surbrillance des mots-clés (erreurs, succès, adresses…) sur le texte que le serveur laisse sans couleur.</summary>
        public bool Highlight
        {
            get => _surface.Highlight;
            set => _surface.Highlight = value;
        }

        public TerminalView(TermSession session)
        {
            _session = session;
            _surface = new TermSurface();
            Focusable = true;
            FocusVisualStyle = null;
            ClipToBounds = true;
            Cursor = Cursors.IBeam;
            SetResourceReference(BackgroundProperty, "B.Bg");

            ColumnDefinitions.Add(new ColumnDefinition());
            ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Children.Add(_surface);
            SetColumn(_bar, 1);
            Children.Add(_bar);

            _bar.Scroll += (s, e) =>
            {
                if (_updatingBar)
                {
                    return;
                }
                _scroll = (int)Math.Round(_bar.Maximum - _bar.Value);
                Focus();
            };
            _timer.Tick += (s, e) => Frame();
            IsVisibleChanged += (s, e) =>
            {
                if (IsVisible)
                {
                    _timer.Start();
                    _surface.Invalidate();
                }
                else
                {
                    _timer.Stop();
                }
            };
            ThemeManager.Changed += _surface.Invalidate;
            ContextMenu = BuildMenu();
        }

        /// <summary>À appeler à la fermeture de l'onglet : le thème garderait sinon la vue en vie.</summary>
        public void Detach()
        {
            _timer.Stop();
            ThemeManager.Changed -= _surface.Invalidate;
        }

        // ---------- Rendu ----------

        private void Frame()
        {
            if (_surface.ActualWidth < 1 || _surface.ActualHeight < 1)
            {
                return;
            }
            var cols = Math.Max(2, (int)(_surface.ActualWidth / _surface.CellWidth));
            var rows = Math.Max(2, (int)(_surface.ActualHeight / _surface.CellHeight));
            if (cols != _session.Grid.Cols || rows != _session.Grid.Rows)
            {
                _session.Resize(cols, rows);
            }

            var grid = _session.Grid;
            lock (grid.Sync)
            {
                _scroll = Math.Min(_scroll, grid.OnAltScreen ? 0 : grid.HistoryCount);
                if (grid.Revision == _lastRevision && _scroll == _lastScroll && !_surface.Stale)
                {
                    return;
                }
                _lastRevision = grid.Revision;
                _lastScroll = _scroll;
                _surface.Render(grid, _scroll, HasFocus(), Normalized());
                UpdateBar(grid);
            }
        }

        private bool HasFocus() => IsKeyboardFocusWithin;

        private void UpdateBar(VtGrid grid)
        {
            _updatingBar = true;
            _bar.Visibility = grid.OnAltScreen || grid.HistoryCount == 0 ? Visibility.Hidden : Visibility.Visible;
            _bar.Maximum = grid.HistoryCount;
            _bar.ViewportSize = grid.Rows;
            _bar.LargeChange = grid.Rows;
            _bar.Value = grid.HistoryCount - _scroll;
            _updatingBar = false;
        }

        protected override void OnGotKeyboardFocus(KeyboardFocusChangedEventArgs e)
        {
            base.OnGotKeyboardFocus(e);
            _surface.Invalidate();
        }

        protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e)
        {
            base.OnLostKeyboardFocus(e);
            _surface.Invalidate();
        }

        protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
        {
            base.OnDpiChanged(oldDpi, newDpi);
            _surface.Measure2(newDpi.PixelsPerDip);
        }

        // ---------- Clavier ----------

        protected override void OnPreviewKeyDown(KeyEventArgs e)
        {
            var key = e.Key == Key.System ? e.SystemKey : e.Key;
            if (HandleKey(key, Keyboard.Modifiers))
            {
                e.Handled = true;
            }
            base.OnPreviewKeyDown(e);
        }

        /// <summary>Vrai si la touche a été consommée. Le reste arrive par <see cref="OnTextInput"/>, seul à gérer AZERTY et touches mortes.</summary>
        internal bool HandleKey(Key key, ModifierKeys mods)
        {
            var ctrl = mods.HasFlag(ModifierKeys.Control);
            var shift = mods.HasFlag(ModifierKeys.Shift);
            var alt = mods.HasFlag(ModifierKeys.Alt);

            // AltGr se présente comme Ctrl+Alt : c'est du texte (@, #, €...).
            if (ctrl && alt)
            {
                return false;
            }

            if (ctrl && key == Key.C && (shift || _hasSelection))
            {
                Copy();
                return true;
            }
            if (ctrl && key == Key.V || shift && key == Key.Insert)
            {
                _ = Paste();
                return true;
            }
            if (shift && key == Key.PageUp)
            {
                ScrollBy(_session.Grid.Rows - 1);
                return true;
            }
            if (shift && key == Key.PageDown)
            {
                ScrollBy(-(_session.Grid.Rows - 1));
                return true;
            }

            if (ctrl && !shift && key >= Key.A && key <= Key.Z)
            {
                return Type(((char)(key - Key.A + 1)).ToString());
            }
            if (ctrl && key == Key.Space)
            {
                return Type("\0");
            }
            if (alt && !ctrl && key >= Key.A && key <= Key.Z)
            {
                return Type("\x1b" + (char)('a' + (key - Key.A)));
            }

            var seq = Encode(key, mods, _session.Grid.AppCursorKeys);
            return seq != null && Type(seq);
        }

        private static string Encode(Key key, ModifierKeys mods, bool appCursor)
        {
            var code = 1 + (mods.HasFlag(ModifierKeys.Shift) ? 1 : 0) + (mods.HasFlag(ModifierKeys.Alt) ? 2 : 0) + (mods.HasFlag(ModifierKeys.Control) ? 4 : 0);

            string Arrow(char c) => code > 1 ? "\x1b[1;" + code + c : (appCursor ? "\x1bO" : "\x1b[") + c;
            string Tilde(int n) => code > 1 ? "\x1b[" + n + ";" + code + "~" : "\x1b[" + n + "~";
            string Fn(char c) => code > 1 ? "\x1b[1;" + code + c : "\x1bO" + c;

            switch (key)
            {
                case Key.Up: return Arrow('A');
                case Key.Down: return Arrow('B');
                case Key.Right: return Arrow('C');
                case Key.Left: return Arrow('D');
                case Key.Home: return Arrow('H');
                case Key.End: return Arrow('F');
                case Key.Insert: return Tilde(2);
                case Key.Delete: return Tilde(3);
                case Key.PageUp: return Tilde(5);
                case Key.PageDown: return Tilde(6);
                case Key.F1: return Fn('P');
                case Key.F2: return Fn('Q');
                case Key.F3: return Fn('R');
                case Key.F4: return mods.HasFlag(ModifierKeys.Alt) ? null : Fn('S');
                case Key.F5: return Tilde(15);
                case Key.F6: return Tilde(17);
                case Key.F7: return Tilde(18);
                case Key.F8: return Tilde(19);
                case Key.F9: return Tilde(20);
                case Key.F10: return Tilde(21);
                case Key.F11: return Tilde(23);
                case Key.F12: return Tilde(24);
                case Key.Tab: return mods.HasFlag(ModifierKeys.Shift) ? "\x1b[Z" : "\t";
                case Key.Enter: return "\r";
                case Key.Escape: return "\x1b";
                case Key.Back: return mods.HasFlag(ModifierKeys.Control) ? "\b" : "\x7f";
                default: return null;
            }
        }

        protected override void OnTextInput(TextCompositionEventArgs e)
        {
            base.OnTextInput(e);
            var text = new string((e.Text ?? "").Where(c => c >= 0x20 && c != 0x7F).ToArray());
            if (text.Length > 0)
            {
                Type(text);
                e.Handled = true;
            }
        }

        private bool Type(string seq)
        {
            ClearSelection();
            _scroll = 0;
            _session.Send(seq);
            return true;
        }

        private void ScrollBy(int lines)
        {
            lock (_session.Grid.Sync)
            {
                _scroll = Math.Max(0, Math.Min(_session.Grid.HistoryCount, _scroll + lines));
            }
        }

        // ---------- Presse-papiers ----------

        public void Copy()
        {
            var text = SelectedText();
            if (string.IsNullOrEmpty(text))
            {
                return;
            }
            try
            {
                Clipboard.SetDataObject(text, true);
            }
            catch (System.Runtime.InteropServices.ExternalException)
            {
                Toast.Show("Presse-papiers occupé par une autre application.", ToastKind.Warn);
                return;
            }
            ClearSelection();
        }

        public async System.Threading.Tasks.Task Paste()
        {
            string text;
            try
            {
                text = Clipboard.GetText();
            }
            catch (System.Runtime.InteropServices.ExternalException)
            {
                return;
            }
            await PasteText(text);
        }

        /// <summary>Hors collage encadré, chaque saut de ligne exécuterait une commande : on prévient avant.</summary>
        internal async System.Threading.Tasks.Task PasteText(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return;
            }
            if (!_session.Grid.BracketedPaste && PasteFilter.IsMultiline(text))
            {
                var preview = text.Length > 400 ? text.Substring(0, 400) + "…" : text;
                var ok = await Dlg.Confirm("Coller plusieurs lignes ?", "Chaque ligne sera exécutée immédiatement :\n\n" + preview, "Coller", Risk.Caution);
                Focus();
                if (!ok)
                {
                    return;
                }
            }
            _scroll = 0;
            _session.Paste(text);
        }

        private ContextMenu BuildMenu()
        {
            var copy = new MenuItem { Header = "Copier", InputGestureText = "Ctrl+Maj+C" };
            var paste = new MenuItem { Header = "Coller", InputGestureText = "Ctrl+V" };
            var all = new MenuItem { Header = "Tout sélectionner" };
            var marks = new MenuItem { Header = "Surbrillance des mots-clés", IsCheckable = true, ToolTip = "Erreurs, avertissements, succès, adresses IP, liens et dates mis en couleur quand le serveur ne colore pas lui-même." };
            copy.Click += (s, e) => Copy();
            paste.Click += (s, e) => _ = Paste();
            all.Click += (s, e) => SelectAll();
            marks.Click += (s, e) => Highlight = marks.IsChecked;
            var menu = new ContextMenu { Items = { copy, paste, all, new Separator(), marks } };
            menu.Opened += (s, e) =>
            {
                copy.IsEnabled = _hasSelection;
                marks.IsChecked = Highlight;
            };
            return menu;
        }

        // ---------- Sélection et souris ----------

        private (long fromLine, int fromCol, long toLine, int toCol)? Normalized()
        {
            if (!_hasSelection)
            {
                return null;
            }
            var forward = _anchorLine < _caretLine || (_anchorLine == _caretLine && _anchorCol <= _caretCol);
            return forward ? (_anchorLine, _anchorCol, _caretLine, _caretCol) : (_caretLine, _caretCol, _anchorLine, _anchorCol);
        }

        internal string SelectedText()
        {
            var r = Normalized();
            if (r == null)
            {
                return "";
            }
            lock (_session.Grid.Sync)
            {
                return _session.Grid.TextBetween(r.Value.fromLine, r.Value.fromCol, r.Value.toLine, r.Value.toCol);
            }
        }

        private void ClearSelection()
        {
            if (!_hasSelection)
            {
                return;
            }
            _hasSelection = false;
            _surface.Invalidate();
        }

        public void SelectAll()
        {
            var g = _session.Grid;
            lock (g.Sync)
            {
                _anchorLine = g.AbsoluteOf(0, g.OnAltScreen ? 0 : g.HistoryCount);
                _anchorCol = 0;
                _caretLine = g.AbsoluteOf(g.Rows - 1, 0);
                _caretCol = g.Cols - 1;
            }
            _hasSelection = true;
            _surface.Invalidate();
        }

        private (long line, int col) Hit(Point p)
        {
            var g = _session.Grid;
            var row = Math.Max(0, Math.Min(g.Rows - 1, (int)(p.Y / _surface.CellHeight)));
            var col = Math.Max(0, Math.Min(g.Cols - 1, (int)(p.X / _surface.CellWidth)));
            lock (g.Sync)
            {
                return (g.AbsoluteOf(row, _scroll), col);
            }
        }

        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonDown(e);
            Focus();
            var (line, col) = Hit(e.GetPosition(_surface));
            if (e.ClickCount == 2)
            {
                SelectWord(line, col);
                return;
            }
            _anchorLine = _caretLine = line;
            _anchorCol = _caretCol = col;
            _hasSelection = false;
            _selecting = true;
            CaptureMouse();
            _surface.Invalidate();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (!_selecting)
            {
                return;
            }
            var p = e.GetPosition(_surface);
            if (p.Y < 0)
            {
                ScrollBy(1);
            }
            else if (p.Y > _surface.ActualHeight)
            {
                ScrollBy(-1);
            }
            (_caretLine, _caretCol) = Hit(p);
            _hasSelection = _caretLine != _anchorLine || _caretCol != _anchorCol;
            _surface.Invalidate();
        }

        protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonUp(e);
            if (!_selecting)
            {
                return;
            }
            _selecting = false;
            ReleaseMouseCapture();
        }

        private void SelectWord(long line, int col)
        {
            var g = _session.Grid;
            var row = line - g.AbsoluteOf(0, _scroll);
            VtLine l;
            lock (g.Sync)
            {
                l = row >= 0 && row < g.Rows ? g.ViewLine((int)row, _scroll) : null;
            }
            if (l == null || col >= l.Cells.Length)
            {
                return;
            }
            bool Word(int i) => i >= 0 && i < l.Cells.Length && l.Cells[i].Code != 0 && l.Cells[i].Code != ' ';
            if (!Word(col))
            {
                return;
            }
            var from = col;
            var to = col;
            while (Word(from - 1))
            {
                from--;
            }
            while (Word(to + 1))
            {
                to++;
            }
            _anchorLine = _caretLine = line;
            _anchorCol = from;
            _caretCol = to;
            _hasSelection = true;
            _surface.Invalidate();
        }

        protected override void OnMouseWheel(MouseWheelEventArgs e)
        {
            base.OnMouseWheel(e);
            e.Handled = true;
            // Sur l'écran alternatif il n'y a pas d'historique : less, man ou vim attendent des flèches.
            if (_session.Grid.OnAltScreen)
            {
                var arrow = Encode(e.Delta > 0 ? Key.Up : Key.Down, ModifierKeys.None, _session.Grid.AppCursorKeys);
                _session.Send(string.Concat(Enumerable.Repeat(arrow, WheelLines)));
            }
            else
            {
                ScrollBy(e.Delta > 0 ? WheelLines : -WheelLines);
            }
        }
    }

    /// <summary>Dessin de la grille : une <see cref="DrawingVisual"/> par ligne, retracée seulement si son contenu a changé.</summary>
    internal sealed class TermSurface : FrameworkElement
    {
        private const double FontSize = 13;
        private static readonly string[] Faces = { "Cascadia Mono", "Consolas", "Courier New" };
        private static readonly string[] Fallbacks = { "Segoe UI Symbol", "Segoe UI Emoji", "Yu Gothic", "Malgun Gothic", "Microsoft YaHei" };

        private readonly VisualCollection _kids;
        private readonly DrawingVisual _caret = new DrawingVisual();
        private readonly List<DrawingVisual> _rows = new List<DrawingVisual>();
        private readonly List<ulong> _hashes = new List<ulong>();
        private readonly Dictionary<int, Brush> _brushes = new Dictionary<int, Brush>();
        private GlyphTypeface _regular, _bold, _italic;
        private List<GlyphTypeface> _extra;
        private float _dip = 1;
        private bool _light, _highlight = true, _alt;

        public bool Highlight
        {
            get => _highlight;
            set
            {
                if (_highlight == value)
                {
                    return;
                }
                _highlight = value;
                Stale = true;
            }
        }

        public double CellWidth { get; private set; } = 8;
        public double CellHeight { get; private set; } = 17;
        public bool Stale { get; private set; } = true;

        public TermSurface()
        {
            _kids = new VisualCollection(this) { _caret };
            Loaded += (s, e) => Measure2(VisualTreeHelper.GetDpi(this).PixelsPerDip);
        }

        protected override int VisualChildrenCount => _kids.Count;
        protected override System.Windows.Media.Visual GetVisualChild(int index) => _kids[index];

        public void Invalidate() => Stale = true;

        public void Measure2(double pixelsPerDip)
        {
            _dip = (float)pixelsPerDip;
            var family = Faces.FirstOrDefault(f => Fonts.SystemFontFamilies.Any(x => x.Source.Equals(f, StringComparison.OrdinalIgnoreCase))) ?? "Consolas";
            _regular = Load(family, FontStyles.Normal, FontWeights.Normal);
            _bold = Load(family, FontStyles.Normal, FontWeights.Bold) ?? _regular;
            _italic = Load(family, FontStyles.Italic, FontWeights.Normal) ?? _regular;
            _extra = Fallbacks.Select(f => Load(f, FontStyles.Normal, FontWeights.Normal)).Where(f => f != null).ToList();
            if (_regular == null)
            {
                return;
            }

            // Calées sur le pixel physique : un cumul de fractions floute le texte et décale les colonnes.
            var glyph = _regular.CharacterToGlyphMap['M'];
            CellWidth = Math.Max(1, Math.Round(_regular.AdvanceWidths[glyph] * FontSize * _dip)) / _dip;
            CellHeight = Math.Ceiling(_regular.Height * FontSize * _dip) / _dip;
            for (var i = 0; i < _rows.Count; i++)
            {
                _rows[i].Offset = new Vector(0, i * CellHeight);
            }
            Stale = true;
            _hashes.Clear();
        }

        private static GlyphTypeface Load(string family, FontStyle style, FontWeight weight) =>
            new Typeface(new FontFamily(family), style, weight, FontStretches.Normal).TryGetGlyphTypeface(out var g) ? g : null;

        /// <summary>Appelé sous le verrou de la grille.</summary>
        public void Render(VtGrid grid, int scroll, bool focused, (long fromLine, int fromCol, long toLine, int toCol)? sel)
        {
            if (_regular == null)
            {
                return;
            }
            var theme = ThemeManager.Current;
            if (_light != theme.Light || Stale || _alt != grid.OnAltScreen)
            {
                _light = theme.Light;
                _alt = grid.OnAltScreen;
                _brushes.Clear();
                _hashes.Clear();
            }
            Stale = false;

            while (_rows.Count < grid.Rows)
            {
                var v = new DrawingVisual { Offset = new Vector(0, _rows.Count * CellHeight) };
                RenderOptions.SetEdgeMode(v, EdgeMode.Aliased);
                _kids.Insert(_rows.Count, v);
                _rows.Add(v);
            }
            while (_hashes.Count < _rows.Count)
            {
                _hashes.Add(0);
            }

            for (var r = 0; r < _rows.Count; r++)
            {
                if (r >= grid.Rows)
                {
                    if (_hashes[r] != 1)
                    {
                        using (_rows[r].RenderOpen()) { }
                        _hashes[r] = 1;
                    }
                    continue;
                }
                var line = grid.ViewLine(r, scroll);
                var abs = grid.AbsoluteOf(r, scroll);
                int from = -1, to = -1;
                if (sel.HasValue && abs >= sel.Value.fromLine && abs <= sel.Value.toLine)
                {
                    from = abs == sel.Value.fromLine ? sel.Value.fromCol : 0;
                    to = abs == sel.Value.toLine ? sel.Value.toCol : grid.Cols - 1;
                }
                var h = Hash(line, from, to);
                if (h == _hashes[r])
                {
                    continue;
                }
                _hashes[r] = h;
                DrawRow(_rows[r], line, from, to, grid.Cols);
            }
            DrawCaret(grid, scroll, focused);
        }

        private static ulong Hash(VtLine line, int from, int to)
        {
            var h = 14695981039346656037UL;
            void Mix(int v) { h = (h ^ (uint)v) * 1099511628211UL; }
            Mix(from);
            Mix(to);
            if (line == null)
            {
                return h | 2;
            }
            foreach (var c in line.Cells)
            {
                Mix(c.Code);
                Mix(c.Fg);
                Mix(c.Bg);
                Mix((int)c.Attr);
            }
            return h | 2;
        }

        private void DrawRow(DrawingVisual visual, VtLine line, int selFrom, int selTo, int cols)
        {
            using var dc = visual.RenderOpen();
            if (line == null)
            {
                return;
            }
            var theme = ThemeManager.Current;
            var cells = line.Cells;
            var n = Math.Min(cells.Length, cols);
            // Écran alternatif : vim, htop ou less dessinent leur propre interface, la surbrillance s'y effacerait mal.
            var roles = _highlight && !_alt ? TermHighlight.Mark(line, n) : null;
            int Fore(int i)
            {
                if (roles != null && roles[i] != TermHighlight.Role.None)
                {
                    var c = TermPalette.At(TermHighlight.PaletteIndex(roles[i]), _light);
                    return cells[i].Attr.HasFlag(CellAttr.Dim) ? c | unchecked((int)0x80000000) : c;
                }
                return ForeOf(cells[i], theme);
            }

            // Fonds d'abord, regroupés : un rectangle par case laisserait des joints visibles.
            for (var i = 0; i < n;)
            {
                var bg = BackOf(cells[i], i >= selFrom && i <= selTo && selFrom >= 0, theme);
                var j = i + 1;
                while (j < n && BackOf(cells[j], j >= selFrom && j <= selTo && selFrom >= 0, theme) == bg)
                {
                    j++;
                }
                if (bg != int.MinValue)
                {
                    dc.DrawRectangle(BrushOf(bg), null, new Rect(i * CellWidth, 0, (j - i) * CellWidth, CellHeight));
                }
                i = j;
            }

            var baseline = Math.Round(_regular.Baseline * FontSize * _dip) / _dip;
            var glyphs = new List<ushort>();
            var advances = new List<double>();
            for (var i = 0; i < n;)
            {
                var c = cells[i];
                if (c.Code == 0 || c.Code == ' ' || c.Code == -1)
                {
                    Decorate(dc, c, i, 1, theme);
                    i++;
                    continue;
                }
                var fg = Fore(i);
                var face = FaceFor(c.Code, c.Attr);
                if (face == null)
                {
                    i++;
                    continue;
                }

                glyphs.Clear();
                advances.Clear();
                var start = i;
                while (i < n)
                {
                    var d = cells[i];
                    if (d.Code == 0 || d.Code == ' ' || d.Code == -1 || d.Attr != c.Attr || Fore(i) != fg)
                    {
                        break;
                    }
                    if (FaceFor(d.Code, d.Attr) != face)
                    {
                        break;
                    }
                    var width = i + 1 < n && cells[i + 1].Code == -1 ? 2 : 1;
                    glyphs.Add(face.CharacterToGlyphMap[d.Code]);
                    advances.Add(width * CellWidth);
                    i += width;
                }
                var run = new GlyphRun(face, 0, false, FontSize, _dip, glyphs.ToArray(), new Point(start * CellWidth, baseline), advances.ToArray(),
                    null, null, null, null, null, null);
                dc.DrawGlyphRun(BrushOf(fg), run);
                Decorate(dc, c, start, i - start, theme);
            }
        }

        private void Decorate(DrawingContext dc, Cell c, int col, int width, ThemeDef theme)
        {
            if ((c.Attr & (CellAttr.Underline | CellAttr.Strike)) == 0)
            {
                return;
            }
            var brush = BrushOf(ForeOf(c, theme));
            var x = col * CellWidth;
            var w = width * CellWidth;
            if (c.Attr.HasFlag(CellAttr.Underline))
            {
                dc.DrawRectangle(brush, null, new Rect(x, CellHeight - 2, w, 1));
            }
            if (c.Attr.HasFlag(CellAttr.Strike))
            {
                dc.DrawRectangle(brush, null, new Rect(x, CellHeight / 2, w, 1));
            }
        }

        private void DrawCaret(VtGrid grid, int scroll, bool focused)
        {
            using var dc = _caret.RenderOpen();
            if (!grid.CursorVisible || scroll > 0)
            {
                return;
            }
            var rect = new Rect(grid.CursorCol * CellWidth, grid.CursorRow * CellHeight, CellWidth, CellHeight);
            var accent = ThemeManager.Current.Accent;
            if (focused)
            {
                dc.DrawRectangle(ThemeManager.Brush(accent, .55), null, rect);
            }
            else
            {
                dc.DrawRectangle(null, new Pen(ThemeManager.Brush(accent, .7), 1), rect);
            }
        }

        private GlyphTypeface FaceFor(int code, CellAttr attr)
        {
            var main = attr.HasFlag(CellAttr.Bold) ? _bold : attr.HasFlag(CellAttr.Italic) ? _italic : _regular;
            if (main.CharacterToGlyphMap.ContainsKey(code))
            {
                return main;
            }
            if (_regular.CharacterToGlyphMap.ContainsKey(code))
            {
                return _regular;
            }
            return _extra.FirstOrDefault(f => f.CharacterToGlyphMap.ContainsKey(code));
        }

        // ---------- Couleurs ----------

        private int ForeOf(Cell c, ThemeDef theme)
        {
            var fg = c.Attr.HasFlag(CellAttr.Inverse) ? Bg(c.Bg, theme) : Fg(c.Fg, theme);
            if (c.Attr.HasFlag(CellAttr.Hidden))
            {
                fg = Bg(c.Bg, theme);
            }
            return c.Attr.HasFlag(CellAttr.Dim) ? fg | unchecked((int)0x80000000) : fg;
        }

        /// <summary>int.MinValue : fond du terminal, donc rien à peindre.</summary>
        private int BackOf(Cell c, bool selected, ThemeDef theme)
        {
            if (selected)
            {
                return Pack(ThemeManager.Mix(theme.Bg, theme.Accent, .45));
            }
            if (c.Attr.HasFlag(CellAttr.Inverse))
            {
                return Fg(c.Fg, theme);
            }
            return c.Bg == VtColor.Default ? int.MinValue : Bg(c.Bg, theme);
        }

        private int Fg(int c, ThemeDef theme) => c == VtColor.Default ? Pack(theme.Text) : Index(c);
        private int Bg(int c, ThemeDef theme) => c == VtColor.Default ? Pack(theme.Bg) : Index(c);
        private int Index(int c) => VtColor.IsRgb(c) ? c & 0xFFFFFF : TermPalette.At(c, _light);
        private static int Pack(Color c) => (c.R << 16) | (c.G << 8) | c.B;

        private Brush BrushOf(int packed)
        {
            if (_brushes.TryGetValue(packed, out var b))
            {
                return b;
            }
            var dim = packed < 0;
            var c = Color.FromRgb((byte)(packed >> 16), (byte)(packed >> 8), (byte)packed);
            b = ThemeManager.Brush(c, dim ? .6 : 1);
            _brushes[packed] = b;
            return b;
        }
    }

    /// <summary>Palette ANSI lisible sur fond sombre ou clair, puis cube 256 couleurs standard.</summary>
    internal static class TermPalette
    {
        private static readonly int[] Dark =
        {
            0x1E2430, 0xFB5A6A, 0x34D399, 0xFBBF24, 0x5B9DFF, 0xC58AF9, 0x2FD6FF, 0xD5DCE6,
            0x6B7688, 0xFF8591, 0x6EE7B7, 0xFDE68A, 0x93C0FF, 0xDDB8FF, 0x7DE6FF, 0xFFFFFF
        };

        private static readonly int[] Light =
        {
            0x141A24, 0xC4233F, 0x0B7F58, 0x8F5E12, 0x1F4FD0, 0x7A2FC2, 0x0B7F8E, 0x8C95A3,
            0x5A6578, 0xD92D4A, 0x0E9F6E, 0xB7791F, 0x2558E8, 0x9333EA, 0x0E9F8E, 0x141A24
        };

        public static int At(int i, bool light)
        {
            if (i < 16)
            {
                return (light ? Light : Dark)[Math.Max(0, i)];
            }
            if (i >= 232)
            {
                var g = 8 + (i - 232) * 10;
                return (g << 16) | (g << 8) | g;
            }
            i -= 16;
            int Step(int v) => v == 0 ? 0 : 55 + v * 40;
            return (Step(i / 36) << 16) | (Step(i / 6 % 6) << 8) | Step(i % 6);
        }
    }
}
