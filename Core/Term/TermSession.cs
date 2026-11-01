using System;
using System.Text;

namespace Vigie.Core.Term
{
    /// <summary>Texte collé rendu inoffensif : il ne doit jamais pouvoir se faire passer pour une séquence ou une frappe.</summary>
    public static class PasteFilter
    {
        public static bool IsMultiline(string text)
        {
            var t = (text ?? "").TrimEnd('\r', '\n');
            return t.IndexOf('\n') >= 0 || t.IndexOf('\r') >= 0;
        }

        /// <summary>
        /// ESC retiré, sinon un texte pourrait refermer lui-même le collage encadré et faire exécuter la suite.
        /// C1 aussi, car U+009B équivaut à ESC [. Les sauts de ligne deviennent le retour chariot attendu par un terminal.
        /// </summary>
        public static string Clean(string text, bool bracketed)
        {
            var sb = new StringBuilder((text ?? "").Length + 12);
            var t = (text ?? "").Replace("\r\n", "\n").Replace('\n', '\r');
            foreach (var c in t)
            {
                if (c == '\t' || c == '\r' || (c >= 0x20 && c != 0x7F && (c < 0x80 || c >= 0xA0))) sb.Append(c);
            }
            return bracketed ? "\x1b[200~" + sb + "\x1b[201~" : sb.ToString();
        }
    }

    /// <summary>Un terminal complet : le processus, le décodage du flux et la grille qu'il remplit.</summary>
    public sealed class TermSession : IDisposable
    {
        // À état : un caractère UTF-8 peut être coupé entre deux lectures.
        private readonly Decoder _utf8 = new UTF8Encoding(false).GetDecoder();
        private readonly char[] _chars = new char[(1 << 14) + 8];
        private readonly VtParser _parser;
        private readonly ConPty _pty = new ConPty();

        public VtGrid Grid { get; }
        public string Name { get; }
        public volatile bool HasExited;
        public event Action Ended;

        public TermSession(string name, int cols, int rows)
        {
            Name = name;
            Grid = new VtGrid(cols, rows);
            _parser = new VtParser(Grid);
            Grid.Reply += Send;
            _pty.Output += OnOutput;
            _pty.Exited += OnExited;
        }

        public void Start(string exe, string args, string cwd = null) => _pty.Start(exe, args, Grid.Cols, Grid.Rows, cwd);

        public void Send(string text) => _pty.Write(Encoding.UTF8.GetBytes(text));

        public void Paste(string text) => Send(PasteFilter.Clean(text, Grid.BracketedPaste));

        public void Resize(int cols, int rows)
        {
            lock (Grid.Sync) Grid.Resize(cols, rows);
            _pty.Resize(Grid.Cols, Grid.Rows);
        }

        private void OnOutput(byte[] data, int length)
        {
            var n = _utf8.GetChars(data, 0, length, _chars, 0);
            lock (Grid.Sync) _parser.Feed(_chars, n);
        }

        private void OnExited()
        {
            HasExited = true;
            Ended?.Invoke();
        }

        public void Dispose() => _pty.Dispose();
    }
}
