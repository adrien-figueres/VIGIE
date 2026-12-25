using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Vigie.Core.Term
{
    [Flags]
    public enum CellAttr : byte { None = 0, Bold = 1, Dim = 2, Italic = 4, Underline = 8, Inverse = 16, Strike = 32, Hidden = 64 }

    public struct Cell
    {
        /// <summary>0 : case vide. -1 : seconde moitié d'un caractère double largeur.</summary>
        public int Code;
        public int Fg, Bg;
        public CellAttr Attr;
    }

    public sealed class VtLine
    {
        public Cell[] Cells;
        /// <summary>La ligne se poursuit sur la suivante : la copie les recolle sans saut.</summary>
        public bool Wrapped;

        public VtLine(int cols, int bg = VtColor.Default)
        {
            Cells = new Cell[cols];
            Clear(0, cols, bg);
        }

        public void Clear(int from, int to, int bg)
        {
            for (var i = from; i < to && i < Cells.Length; i++)
            {
                Cells[i] = new Cell { Fg = VtColor.Default, Bg = bg };
            }
        }
    }

    /// <summary>Couleur d'une cellule : défaut, index de palette 0 à 255, ou RVB marqué par <see cref="Rgb"/>.</summary>
    public static class VtColor
    {
        public const int Default = -1, Rgb = 0x1000000;
        public static bool IsRgb(int c) => c >= Rgb;
        public static int FromRgb(int r, int g, int b) => Rgb | (Clamp(r) << 16) | (Clamp(g) << 8) | Clamp(b);
        private static int Clamp(int v) => v < 0 ? 0 : v > 255 ? 255 : v;
    }

    /// <summary>
    /// État d'un terminal : écran principal et défilement, écran alternatif, curseur, attributs.
    /// Toute lecture ou écriture se fait sous <see cref="Sync"/> : le flux arrive sur le fil de lecture, le rendu sur le fil UI.
    /// Seuls DA et DSR répondent à l'invité : une réponse est une frappe injectée, le reste n'a donc aucune réponse possible.
    /// </summary>
    public sealed class VtGrid : IVtHandler
    {
        public const int Scrollback = 10000;
        private const int MaxTitle = 200, MaxRepeat = 4096;

        public readonly object Sync = new object();

        private readonly List<VtLine> _history = new List<VtLine>();
        private VtLine[] _main, _alt;
        private bool _onAlt;
        private int _top, _bottom;
        private int _col, _row;
        private bool _wrapPending, _autoWrap = true, _originMode, _insert, _newLineMode;
        private int _fg = VtColor.Default, _bg = VtColor.Default;
        private CellAttr _attr;
        private bool _g0Graphics;
        private int _lastPrinted = ' ';
        private Saved _savedMain, _savedAlt;
        private long _dropped;

        private sealed class Saved
        {
            public int Col, Row, Fg, Bg;
            public CellAttr Attr;
            public bool Graphics;
        }

        public int Cols { get; private set; }
        public int Rows { get; private set; }
        public int CursorCol => Math.Min(_col, Cols - 1);
        public int CursorRow => _row;
        public bool CursorVisible { get; private set; } = true;
        public bool AppCursorKeys { get; private set; }
        public bool AppKeypad { get; private set; }
        public bool BracketedPaste { get; private set; }
        public bool OnAltScreen => _onAlt;
        public string Title { get; private set; } = "";
        public int HistoryCount => _history.Count;

        /// <summary>Lignes retirées de l'historique : garde la sélection calée sur le texte quand il défile.</summary>
        public long Dropped => _dropped;

        /// <summary>Incrémenté à chaque changement visible. Le rendu compare et ne redessine que si besoin.</summary>
        public long Revision { get; private set; }

        /// <summary>Réponse destinée à l'invité.</summary>
        public event Action<string> Reply;

        public VtGrid(int cols, int rows)
        {
            Cols = Math.Max(2, cols);
            Rows = Math.Max(2, rows);
            _main = NewScreen();
            _alt = NewScreen();
            _bottom = Rows - 1;
        }

        private VtLine[] Screen => _onAlt ? _alt : _main;

        private VtLine[] NewScreen()
        {
            var s = new VtLine[Rows];
            for (var i = 0; i < Rows; i++)
            {
                s[i] = new VtLine(Cols);
            }
            return s;
        }

        // ---------- Lecture pour le rendu et la copie ----------

        /// <summary>Ligne affichée. scroll : nombre de lignes remontées dans l'historique.</summary>
        public VtLine ViewLine(int row, int scroll)
        {
            if (_onAlt)
            {
                return _alt[row];
            }
            var i = _history.Count - scroll + row;
            return i < _history.Count ? (i >= 0 ? _history[i] : null) : _main[i - _history.Count];
        }

        /// <summary>Numéro absolu et stable d'une ligne affichée.</summary>
        public long AbsoluteOf(int row, int scroll) => _onAlt ? row : _dropped + _history.Count - scroll + row;

        private VtLine AtAbsolute(long abs)
        {
            if (_onAlt)
            {
                return abs >= 0 && abs < Rows ? _alt[abs] : null;
            }
            var i = abs - _dropped;
            if (i < 0)
            {
                return null;
            }
            if (i < _history.Count)
            {
                return _history[(int)i];
            }
            i -= _history.Count;
            return i < Rows ? _main[i] : null;
        }

        /// <summary>Texte entre deux positions absolues, sans les espaces de fin, lignes repliées recollées.</summary>
        public string TextBetween(long fromLine, int fromCol, long toLine, int toCol)
        {
            var sb = new StringBuilder();
            for (var l = fromLine; l <= toLine; l++)
            {
                var line = AtAbsolute(l);
                if (line == null)
                {
                    continue;
                }
                var start = l == fromLine ? fromCol : 0;
                var end = l == toLine ? Math.Min(toCol, line.Cells.Length - 1) : line.Cells.Length - 1;
                var text = new StringBuilder();
                for (var c = start; c <= end; c++)
                {
                    var code = line.Cells[c].Code;
                    if (code == -1)
                    {
                        continue;
                    }
                    text.Append(code == 0 ? " " : char.ConvertFromUtf32(code));
                }
                var keepTail = l < toLine && line.Wrapped;
                sb.Append(keepTail ? text.ToString() : text.ToString().TrimEnd(' '));
                if (l < toLine && !line.Wrapped)
                {
                    sb.Append("\r\n");
                }
            }
            return sb.ToString();
        }

        public string AllText()
        {
            if (_onAlt)
            {
                return TextBetween(0, 0, Rows - 1, Cols - 1);
            }
            return TextBetween(_dropped, 0, _dropped + _history.Count + Rows - 1, Cols - 1).TrimEnd();
        }

        // ---------- Dimensions ----------

        public void Resize(int cols, int rows)
        {
            cols = Math.Max(2, cols);
            rows = Math.Max(2, rows);
            if (cols == Cols && rows == Rows)
            {
                return;
            }

            // L'écran principal garde le bas : le texte qui ne tient plus part dans l'historique, comme s'il avait défilé.
            // L'historique garde sa largeur d'origine : le rendu et la copie tolèrent des lignes de longueurs différentes.
            var shift = _onAlt ? 0 : Math.Max(0, _row - rows + 1);
            for (var i = 0; i < shift; i++)
            {
                PushHistory(_main[i]);
            }
            _main = Reframe(_main, cols, rows, shift);
            _alt = Reframe(_alt, cols, rows, 0);

            _row = Math.Max(0, _row - shift);
            Cols = cols;
            Rows = rows;
            _top = 0;
            _bottom = rows - 1;
            _col = Math.Min(_col, cols - 1);
            _row = Math.Min(_row, rows - 1);
            _wrapPending = false;
            Revision++;
        }

        private static VtLine[] Reframe(VtLine[] old, int cols, int rows, int shift)
        {
            var s = new VtLine[rows];
            for (var i = 0; i < rows; i++)
            {
                var src = i + shift < old.Length ? old[i + shift] : null;
                if (src == null)
                {
                    s[i] = new VtLine(cols);
                    continue;
                }
                Widen(src, cols);
                if (src.Cells.Length > cols)
                {
                    Array.Resize(ref src.Cells, cols);
                }
                s[i] = src;
            }
            return s;
        }

        private static void Widen(VtLine line, int cols)
        {
            var was = line.Cells.Length;
            if (was >= cols)
            {
                return;
            }
            Array.Resize(ref line.Cells, cols);
            line.Clear(was, cols, VtColor.Default);
        }

        // ---------- Impression ----------

        public void Print(int code)
        {
            _lastPrinted = code;
            if (_g0Graphics && code >= 0x5F && code <= 0x7E)
            {
                code = LineDrawing[code - 0x5F];
            }

            var category = code <= 0xFFFF ? CharUnicodeInfo.GetUnicodeCategory((char)code) : CharUnicodeInfo.GetUnicodeCategory(char.ConvertFromUtf32(code), 0);
            if (category == UnicodeCategory.NonSpacingMark || category == UnicodeCategory.EnclosingMark || category == UnicodeCategory.Format)
            {
                Combine(code);
                return;
            }

            var width = IsWide(code) ? 2 : 1;
            if (_wrapPending)
            {
                if (_autoWrap)
                {
                    Screen[_row].Wrapped = true;
                    _col = 0;
                    LineFeed();
                }
                _wrapPending = false;
            }
            if (_col + width > Cols)
            {
                if (_autoWrap)
                {
                    Screen[_row].Wrapped = true;
                    _col = 0;
                    LineFeed();
                }
                else
                {
                    _col = Math.Max(0, Cols - width);
                }
            }

            var line = Screen[_row];
            if (_insert)
            {
                ShiftRight(line, _col, width);
            }
            Put(line, _col, new Cell { Code = code, Fg = _fg, Bg = _bg, Attr = _attr });
            if (width == 2)
            {
                Put(line, _col + 1, new Cell { Code = -1, Fg = _fg, Bg = _bg, Attr = _attr });
            }

            if (_col + width >= Cols)
            {
                _col = Cols - 1;
                _wrapPending = true;
            }
            else
            {
                _col += width;
            }
            Revision++;
        }

        /// <summary>Écrase une case en effaçant l'autre moitié d'un caractère double qu'elle couperait.</summary>
        private static void Put(VtLine line, int col, Cell cell)
        {
            var cells = line.Cells;
            if (cells[col].Code == -1 && col > 0)
            {
                cells[col - 1].Code = 0;
            }
            if (col + 1 < cells.Length && cells[col + 1].Code == -1 && cell.Code != -1)
            {
                cells[col + 1].Code = 0;
            }
            cells[col] = cell;
        }

        /// <summary>Marque combinante : recomposée avec la lettre précédente si Unicode le permet, sinon ignorée.</summary>
        private void Combine(int mark)
        {
            if (mark > 0xFFFF)
            {
                return;
            }
            var col = _wrapPending ? _col : _col - 1;
            if (col < 0)
            {
                return;
            }
            var cells = Screen[_row].Cells;
            if (cells[col].Code <= 0 || cells[col].Code > 0xFFFF)
            {
                return;
            }
            var joined = new string(new[] { (char)cells[col].Code, (char)mark }).Normalize(NormalizationForm.FormC);
            if (joined.Length == 1)
            {
                cells[col].Code = joined[0];
                Revision++;
            }
        }

        public static bool IsWide(int c) =>
            c >= 0x1100 && (c <= 0x115F || c == 0x2329 || c == 0x232A
                || (c >= 0x2E80 && c <= 0xA4CF && c != 0x303F) || (c >= 0xAC00 && c <= 0xD7A3)
                || (c >= 0xF900 && c <= 0xFAFF) || (c >= 0xFE30 && c <= 0xFE6F) || (c >= 0xFF00 && c <= 0xFF60)
                || (c >= 0xFFE0 && c <= 0xFFE6) || (c >= 0x1F300 && c <= 0x1F64F) || (c >= 0x1F900 && c <= 0x1F9FF)
                || (c >= 0x20000 && c <= 0x3FFFD));

        // Jeu DEC Special Graphics, de U+005F à U+007E.
        private static readonly int[] LineDrawing =
        {
            0x00A0, 0x25C6, 0x2592, 0x2409, 0x240C, 0x240D, 0x240A, 0x00B0, 0x00B1, 0x2424, 0x240B, 0x2518, 0x2510, 0x250C, 0x2514, 0x253C,
            0x23BA, 0x23BB, 0x2500, 0x23BC, 0x23BD, 0x251C, 0x2524, 0x2534, 0x252C, 0x2502, 0x2264, 0x2265, 0x03C0, 0x2260, 0x00A3, 0x00B7
        };

        // ---------- Contrôles ----------

        public void Control(char c)
        {
            switch (c)
            {
                case '\b':
                    if (_col > 0)
                    {
                        _col--;
                    }
                    _wrapPending = false;
                    break;
                case '\t':
                    _col = Math.Min(Cols - 1, (_col / 8 + 1) * 8);
                    _wrapPending = false;
                    break;
                case '\n': case '\v': case '\f':
                    LineFeed();
                    if (_newLineMode)
                    {
                        _col = 0;
                    }
                    _wrapPending = false;
                    break;
                case '\r':
                    _col = 0;
                    _wrapPending = false;
                    break;
                case '\x0E': case '\x0F':
                    _g0Graphics = false;
                    break;
            }
            Revision++;
        }

        private void LineFeed()
        {
            if (_row == _bottom)
            {
                ScrollUp(1);
            }
            else if (_row < Rows - 1)
            {
                _row++;
            }
        }

        private void PushHistory(VtLine line)
        {
            _history.Add(line);
            if (_history.Count <= Scrollback)
            {
                return;
            }
            // Retirer par paquet : RemoveAt(0) à chaque ligne coûterait cher sur un flux soutenu.
            const int batch = 256;
            _history.RemoveRange(0, batch);
            _dropped += batch;
        }

        private void ScrollUp(int n)
        {
            var s = Screen;
            n = Math.Min(n, _bottom - _top + 1);
            for (var i = 0; i < n; i++)
            {
                var first = s[_top];
                if (!_onAlt && _top == 0)
                {
                    PushHistory(first);
                }
                Array.Copy(s, _top + 1, s, _top, _bottom - _top);
                s[_bottom] = new VtLine(Cols, _bg);
            }
            Revision++;
        }

        private void ScrollDown(int n)
        {
            var s = Screen;
            n = Math.Min(n, _bottom - _top + 1);
            for (var i = 0; i < n; i++)
            {
                Array.Copy(s, _top, s, _top + 1, _bottom - _top);
                s[_top] = new VtLine(Cols, _bg);
            }
            Revision++;
        }

        // ---------- Séquences ESC ----------

        public void Escape(char final, char intermediate)
        {
            if (intermediate == '(')
            {
                _g0Graphics = final == '0';
                return;
            }
            if (intermediate != '\0')
            {
                return;
            }
            switch (final)
            {
                case '7':
                    Save();
                    break;
                case '8':
                    Restore();
                    break;
                case 'D':
                    LineFeed();
                    break;
                case 'E':
                    _col = 0;
                    LineFeed();
                    break;
                case 'M':
                    if (_row == _top)
                    {
                        ScrollDown(1);
                    }
                    else if (_row > 0)
                    {
                        _row--;
                    }
                    break;
                case 'c':
                    Reset();
                    break;
                case '=':
                    AppKeypad = true;
                    break;
                case '>':
                    AppKeypad = false;
                    break;
            }
            _wrapPending = false;
            Revision++;
        }

        private void Save()
        {
            var s = new Saved { Col = _col, Row = _row, Fg = _fg, Bg = _bg, Attr = _attr, Graphics = _g0Graphics };
            if (_onAlt)
            {
                _savedAlt = s;
            }
            else
            {
                _savedMain = s;
            }
        }

        private void Restore()
        {
            var s = _onAlt ? _savedAlt : _savedMain;
            if (s == null)
            {
                _col = _row = 0;
                return;
            }
            _col = Math.Min(s.Col, Cols - 1);
            _row = Math.Min(s.Row, Rows - 1);
            _fg = s.Fg;
            _bg = s.Bg;
            _attr = s.Attr;
            _g0Graphics = s.Graphics;
        }

        private void Reset()
        {
            _onAlt = false;
            _main = NewScreen();
            _alt = NewScreen();
            _dropped += _history.Count;
            _history.Clear();
            _top = _col = _row = 0;
            _bottom = Rows - 1;
            _fg = _bg = VtColor.Default;
            _attr = CellAttr.None;
            _autoWrap = true;
            _originMode = _insert = _newLineMode = _g0Graphics = _wrapPending = false;
            CursorVisible = true;
            AppCursorKeys = AppKeypad = BracketedPaste = false;
            _savedMain = _savedAlt = null;
        }

        // ---------- Séquences CSI ----------

        private static int Arg(int[] a, int count, int i, int def) => i < count && a[i] != 0 ? a[i] : def;

        public void Csi(char final, char prefix, char intermediate, int[] a, int n)
        {
            if (prefix == '?')
            {
                Private(final, a, n);
                return;
            }
            if (prefix == '>' || prefix == '<' || prefix == '=')
            {
                if (prefix == '>' && final == 'c')
                {
                    Reply?.Invoke("\x1b[>0;10;1c");
                }
                return;
            }
            if (intermediate != '\0')
            {
                if (intermediate == '!' && final == 'p')
                {
                    SoftReset();
                }
                return;
            }

            var p = Arg(a, n, 0, 1);
            switch (final)
            {
                case 'A':
                    _row = Math.Max(_row < _top ? 0 : _top, _row - p);
                    break;
                case 'B':
                    _row = Math.Min(_row > _bottom ? Rows - 1 : _bottom, _row + p);
                    break;
                case 'C': case 'a':
                    _col = Math.Min(Cols - 1, _col + p);
                    break;
                case 'D':
                    _col = Math.Max(0, Math.Min(_col, Cols - 1) - p);
                    break;
                case 'E':
                    _col = 0;
                    _row = Math.Min(_bottom, _row + p);
                    break;
                case 'F':
                    _col = 0;
                    _row = Math.Max(_top, _row - p);
                    break;
                case 'G': case '`':
                    _col = Math.Min(Cols - 1, p - 1);
                    break;
                case 'd':
                    _row = RowFrom(p);
                    break;
                case 'H': case 'f':
                    _row = RowFrom(p);
                    _col = Math.Min(Cols - 1, Arg(a, n, 1, 1) - 1);
                    break;
                case 'J':
                    EraseDisplay(n > 0 ? a[0] : 0);
                    break;
                case 'K':
                    EraseLine(n > 0 ? a[0] : 0);
                    break;
                case 'L':
                    if (_row >= _top && _row <= _bottom)
                    {
                        InsertLines(p);
                    }
                    break;
                case 'M':
                    if (_row >= _top && _row <= _bottom)
                    {
                        DeleteLines(p);
                    }
                    break;
                case '@':
                    ShiftRight(Screen[_row], Math.Min(_col, Cols - 1), p);
                    break;
                case 'P':
                    DeleteChars(p);
                    break;
                case 'X':
                    Screen[_row].Clear(Math.Min(_col, Cols - 1), Math.Min(_col, Cols - 1) + p, _bg);
                    break;
                case 'S':
                    ScrollUp(p);
                    break;
                case 'T':
                    ScrollDown(p);
                    break;
                case 'b':
                    for (var i = Math.Min(p, MaxRepeat); i > 0; i--)
                    {
                        Print(_lastPrinted);
                    }
                    break;
                case 'r':
                    SetMargins(a, n);
                    break;
                case 's':
                    Save();
                    break;
                case 'u':
                    Restore();
                    break;
                case 'm':
                    Sgr(a, n);
                    break;
                case 'h': case 'l':
                    for (var i = 0; i < n; i++)
                    {
                        if (a[i] == 4)
                        {
                            _insert = final == 'h';
                        }
                        else if (a[i] == 20)
                        {
                            _newLineMode = final == 'h';
                        }
                    }
                    break;
                case 'n':
                    if (n > 0 && a[0] == 5)
                    {
                        Reply?.Invoke("\x1b[0n");
                    }
                    else if (n > 0 && a[0] == 6)
                    {
                        Reply?.Invoke("\x1b[" + (_row + 1 - (_originMode ? _top : 0)) + ";" + (CursorCol + 1) + "R");
                    }
                    break;
                case 'c':
                    if (n == 0 || a[0] == 0)
                    {
                        Reply?.Invoke("\x1b[?1;2c");
                    }
                    break;
            }
            _wrapPending = false;
            Revision++;
        }

        private int RowFrom(int p)
        {
            var r = p - 1 + (_originMode ? _top : 0);
            return Math.Max(0, Math.Min(_originMode ? _bottom : Rows - 1, r));
        }

        private void SetMargins(int[] a, int n)
        {
            var top = Arg(a, n, 0, 1) - 1;
            var bottom = Arg(a, n, 1, Rows) - 1;
            if (top < 0 || bottom >= Rows || top >= bottom)
            {
                return;
            }
            _top = top;
            _bottom = bottom;
            _col = 0;
            _row = _originMode ? _top : 0;
        }

        private void SoftReset()
        {
            _top = 0;
            _bottom = Rows - 1;
            _attr = CellAttr.None;
            _fg = _bg = VtColor.Default;
            _autoWrap = true;
            _originMode = _insert = _g0Graphics = false;
            CursorVisible = true;
        }

        private void EraseDisplay(int mode)
        {
            var s = Screen;
            var col = Math.Min(_col, Cols - 1);
            switch (mode)
            {
                case 0:
                    s[_row].Clear(col, Cols, _bg);
                    s[_row].Wrapped = false;
                    for (var i = _row + 1; i < Rows; i++)
                    {
                        s[i].Clear(0, Cols, _bg);
                        s[i].Wrapped = false;
                    }
                    break;
                case 1:
                    s[_row].Clear(0, col + 1, _bg);
                    for (var i = 0; i < _row; i++)
                    {
                        s[i].Clear(0, Cols, _bg);
                        s[i].Wrapped = false;
                    }
                    break;
                case 2:
                    foreach (var line in s)
                    {
                        line.Clear(0, Cols, _bg);
                        line.Wrapped = false;
                    }
                    break;
                case 3:
                    if (!_onAlt)
                    {
                        _dropped += _history.Count;
                        _history.Clear();
                    }
                    break;
            }
        }

        private void EraseLine(int mode)
        {
            var line = Screen[_row];
            var col = Math.Min(_col, Cols - 1);
            if (mode == 0)
            {
                line.Clear(col, Cols, _bg);
                line.Wrapped = false;
            }
            else if (mode == 1)
            {
                line.Clear(0, col + 1, _bg);
            }
            else if (mode == 2)
            {
                line.Clear(0, Cols, _bg);
                line.Wrapped = false;
            }
        }

        private void InsertLines(int n)
        {
            var s = Screen;
            n = Math.Min(n, _bottom - _row + 1);
            for (var i = 0; i < n; i++)
            {
                Array.Copy(s, _row, s, _row + 1, _bottom - _row);
                s[_row] = new VtLine(Cols, _bg);
            }
            _col = 0;
        }

        private void DeleteLines(int n)
        {
            var s = Screen;
            n = Math.Min(n, _bottom - _row + 1);
            for (var i = 0; i < n; i++)
            {
                Array.Copy(s, _row + 1, s, _row, _bottom - _row);
                s[_bottom] = new VtLine(Cols, _bg);
            }
            _col = 0;
        }

        private void ShiftRight(VtLine line, int col, int n)
        {
            n = Math.Min(n, Cols - col);
            Array.Copy(line.Cells, col, line.Cells, col + n, Cols - col - n);
            line.Clear(col, col + n, _bg);
        }

        private void DeleteChars(int n)
        {
            var col = Math.Min(_col, Cols - 1);
            var cells = Screen[_row].Cells;
            n = Math.Min(n, Cols - col);
            Array.Copy(cells, col + n, cells, col, Cols - col - n);
            Screen[_row].Clear(Cols - n, Cols, _bg);
        }

        private void Private(char final, int[] a, int n)
        {
            if (final != 'h' && final != 'l')
            {
                return;
            }
            var on = final == 'h';
            for (var i = 0; i < n; i++)
            {
                switch (a[i])
                {
                    case 1:
                        AppCursorKeys = on;
                        break;
                    case 6:
                        _originMode = on;
                        _col = 0;
                        _row = on ? _top : 0;
                        break;
                    case 7:
                        _autoWrap = on;
                        break;
                    case 25:
                        CursorVisible = on;
                        break;
                    case 47: case 1047:
                        Alternate(on, false);
                        break;
                    case 1049:
                        Alternate(on, true);
                        break;
                    case 2004:
                        BracketedPaste = on;
                        break;
                }
            }
            _wrapPending = false;
            Revision++;
        }

        private void Alternate(bool on, bool withCursor)
        {
            if (on == _onAlt)
            {
                return;
            }
            if (on && withCursor)
            {
                Save();
            }
            _onAlt = on;
            if (on)
            {
                foreach (var line in _alt)
                {
                    line.Clear(0, Cols, VtColor.Default);
                    line.Wrapped = false;
                }
            }
            _top = 0;
            _bottom = Rows - 1;
            if (!on && withCursor)
            {
                Restore();
            }
        }

        private void Sgr(int[] a, int n)
        {
            if (n == 0)
            {
                ResetAttr();
                return;
            }
            for (var i = 0; i < n; i++)
            {
                var p = a[i];
                switch (p)
                {
                    case 0:
                        ResetAttr();
                        break;
                    case 1:
                        _attr |= CellAttr.Bold;
                        break;
                    case 2:
                        _attr |= CellAttr.Dim;
                        break;
                    case 3:
                        _attr |= CellAttr.Italic;
                        break;
                    case 4: case 21:
                        _attr |= CellAttr.Underline;
                        break;
                    case 7:
                        _attr |= CellAttr.Inverse;
                        break;
                    case 8:
                        _attr |= CellAttr.Hidden;
                        break;
                    case 9:
                        _attr |= CellAttr.Strike;
                        break;
                    case 22:
                        _attr &= ~(CellAttr.Bold | CellAttr.Dim);
                        break;
                    case 23:
                        _attr &= ~CellAttr.Italic;
                        break;
                    case 24:
                        _attr &= ~CellAttr.Underline;
                        break;
                    case 27:
                        _attr &= ~CellAttr.Inverse;
                        break;
                    case 28:
                        _attr &= ~CellAttr.Hidden;
                        break;
                    case 29:
                        _attr &= ~CellAttr.Strike;
                        break;
                    case 39:
                        _fg = VtColor.Default;
                        break;
                    case 49:
                        _bg = VtColor.Default;
                        break;
                    case 38:
                        _fg = Extended(a, n, ref i, _fg);
                        break;
                    case 48:
                        _bg = Extended(a, n, ref i, _bg);
                        break;
                    default:
                        if (p >= 30 && p <= 37)
                        {
                            _fg = p - 30;
                        }
                        else if (p >= 40 && p <= 47)
                        {
                            _bg = p - 40;
                        }
                        else if (p >= 90 && p <= 97)
                        {
                            _fg = p - 90 + 8;
                        }
                        else if (p >= 100 && p <= 107)
                        {
                            _bg = p - 100 + 8;
                        }
                        break;
                }
            }
        }

        private void ResetAttr()
        {
            _attr = CellAttr.None;
            _fg = _bg = VtColor.Default;
        }

        private static int Extended(int[] a, int n, ref int i, int keep)
        {
            if (i + 1 >= n)
            {
                return keep;
            }
            if (a[i + 1] == 5 && i + 2 < n)
            {
                i += 2;
                return Math.Min(a[i], 255);
            }
            if (a[i + 1] == 2 && i + 4 < n)
            {
                i += 4;
                return VtColor.FromRgb(a[i - 2], a[i - 1], a[i]);
            }
            return keep;
        }

        // ---------- OSC ----------

        /// <summary>Seul le titre est retenu, et il n'est jamais renvoyé. OSC 52 (presse-papiers) n'a volontairement aucune réalisation.</summary>
        public void Osc(int code, string text)
        {
            if (code != 0 && code != 2)
            {
                return;
            }
            var clean = new string(text.Where(c => !char.IsControl(c)).Take(MaxTitle).ToArray());
            if (clean == Title)
            {
                return;
            }
            Title = clean;
            Revision++;
        }
    }
}
