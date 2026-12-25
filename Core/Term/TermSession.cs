using System;
using System.Collections.Generic;
using System.Text;
using Vigie.Core.Connect;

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
                if (c == '\t' || c == '\r' || (c >= 0x20 && c != 0x7F && (c < 0x80 || c >= 0xA0)))
                {
                    sb.Append(c);
                }
            }
            return bracketed ? "\x1b[200~" + sb + "\x1b[201~" : sb.ToString();
        }
    }

    /// <summary>
    /// Un terminal complet : le transport (processus, socket ou port série), le décodage du flux et la grille qu'il remplit.
    /// La session envoie les frappes telles quelles : un transport qui doit traduire la touche Entrée le fait dans son Write.
    /// </summary>
    public sealed class TermSession : IDisposable
    {
        // À état : un caractère UTF-8 peut être coupé entre deux lectures.
        private readonly Decoder _utf8 = new UTF8Encoding(false).GetDecoder();
        private readonly char[] _chars = new char[(1 << 14) + 8];
        private readonly VtParser _parser;
        private readonly ITermTransport _transport;
        private readonly ConPty _pty;

        public VtGrid Grid { get; }
        public string Name { get; }
        public volatile bool HasExited;
        public event Action Ended;

        /// <summary>Processus racine sur pseudo-console, 0 pour un transport réseau.</summary>
        public int ProcessId => _pty?.ProcessId ?? 0;

        /// <summary>
        /// Texte décodé de chaque bloc reçu, sur le fil de lecture et hors du verrou de la grille : sert à repérer un avertissement
        /// (empreinte d'hôte changée…). Ce texte vient de l'autre bout : il se lit, il ne s'exécute jamais.
        /// </summary>
        public event Action<string> Text;

        /// <summary>Session sur pseudo-console : le processus part ensuite par <see cref="Start(string, string, string)"/>.</summary>
        public TermSession(string name, int cols, int rows) : this(name, cols, rows, new ConPty()) { }

        /// <summary>Session sur un transport déjà ouvert (Telnet, Rlogin, série…), ou sur une <see cref="ConPty"/> à démarrer.</summary>
        public TermSession(string name, int cols, int rows, ITermTransport transport)
        {
            Name = name;
            Grid = new VtGrid(cols, rows);
            _parser = new VtParser(Grid);
            _transport = transport ?? throw new ArgumentNullException(nameof(transport));
            _pty = transport as ConPty;
            Grid.Reply += Send;
            _transport.Output += OnOutput;
            _transport.Exited += OnExited;
        }

        public void Start(string exe, string args, string cwd = null) => Start(exe, args, cwd, null);

        public void Start(string exe, string args, string cwd, IDictionary<string, string> env)
        {
            if (_pty == null)
            {
                throw new InvalidOperationException("Cette session ne lance pas de processus.");
            }
            _pty.Start(exe, args, Grid.Cols, Grid.Rows, cwd, env);
        }

        public void Send(string text) => _transport.Write(Encoding.UTF8.GetBytes(text));

        public void Paste(string text) => Send(PasteFilter.Clean(text, Grid.BracketedPaste));

        public void Resize(int cols, int rows)
        {
            lock (Grid.Sync)
            {
                Grid.Resize(cols, rows);
            }
            _transport.Resize(Grid.Cols, Grid.Rows);
        }

        private void OnOutput(byte[] data, int length)
        {
            var n = _utf8.GetChars(data, 0, length, _chars, 0);
            lock (Grid.Sync)
            {
                _parser.Feed(_chars, n);
            }
            Text?.Invoke(new string(_chars, 0, n));
        }

        private void OnExited()
        {
            HasExited = true;
            Ended?.Invoke();
        }

        public void Dispose() => _transport.Dispose();
    }
}
