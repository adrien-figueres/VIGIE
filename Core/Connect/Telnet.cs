using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Vigie.Core.Connect
{
    /// <summary>
    /// Socket ou port série vu comme un terminal. Lecture et écriture ont chacune leur fil, comme <see cref="Term.ConPty"/> :
    /// une écriture ne bloque jamais le fil UI, même quand l'autre bout ne lit plus.
    /// </summary>
    public abstract class StreamTransport : ITermTransport
    {
        private readonly BlockingCollection<byte[]> _writes = new BlockingCollection<byte[]>(256);
        private Stream _stream;
        private int _closed, _ended;

        public event Action<byte[], int> Output;
        public event Action Exited;

        protected void Run(Stream stream, string name)
        {
            _stream = stream;
            Thread(ReadLoop, name + "-lecture");
            Thread(WriteLoop, name + "-écriture");
        }

        private static void Thread(ThreadStart body, string name) =>
            new Thread(body) { IsBackground = true, Name = name }.Start();

        /// <summary>Frappes de l'utilisateur : traduites par <see cref="Encode"/>, puis envoyées dans l'ordre.</summary>
        public void Write(byte[] data)
        {
            if (Volatile.Read(ref _closed) != 0 || data == null || data.Length == 0)
            {
                return;
            }
            var wire = Encode(data);
            if (wire == null || wire.Length == 0)
            {
                return;
            }
            Send(wire);
        }

        /// <summary>Octets déjà prêts pour le fil, sans traduction : réponses de négociation, taille de fenêtre.</summary>
        protected void Send(byte[] wire)
        {
            if (Volatile.Read(ref _closed) != 0)
            {
                return;
            }
            try
            {
                _writes.Add(wire);
            }
            catch (InvalidOperationException) { }
        }

        // L'écho local part du fil de l'appelant, la réception de son propre fil : le décodeur de la session n'en voit qu'un à la fois.
        private readonly object _emit = new object();

        protected void Emit(byte[] data, int length)
        {
            if (length <= 0)
            {
                return;
            }
            lock (_emit)
            {
                Output?.Invoke(data, length);
            }
        }

        public virtual void Resize(int cols, int rows) { }

        protected virtual byte[] Encode(byte[] data) => data;

        /// <summary>Filtre le flux reçu ; appelle <see cref="Emit"/> pour ce qui va au terminal.</summary>
        protected abstract void Received(byte[] data, int length);

        /// <summary>Lecture d'un bloc ; 0 en fin de flux. Rlogin la remplace pour guetter les données urgentes.</summary>
        protected virtual int ReadSome(Stream s, byte[] buf) => s.Read(buf, 0, buf.Length);

        private void ReadLoop()
        {
            var buf = new byte[1 << 14];
            try
            {
                int n;
                while ((n = ReadSome(_stream, buf)) > 0)
                {
                    Received(buf, n);
                }
            }
            catch (Exception ex) when (ex is IOException || ex is ObjectDisposedException || ex is InvalidOperationException
                || ex is SocketException || ex is UnauthorizedAccessException || ex is TimeoutException) { }
            catch (Exception ex)
            {
                Journal.Note("Connexion : lecture interrompue", ex.ToString(), JournalLevel.Error);
            }
            End();
        }

        private void WriteLoop()
        {
            try
            {
                foreach (var data in _writes.GetConsumingEnumerable())
                {
                    _stream.Write(data, 0, data.Length);
                    _stream.Flush();
                }
            }
            catch (Exception ex) when (ex is IOException || ex is ObjectDisposedException || ex is InvalidOperationException
                || ex is SocketException || ex is UnauthorizedAccessException || ex is TimeoutException) { }
            catch (Exception ex)
            {
                Journal.Note("Connexion : écriture interrompue", ex.ToString(), JournalLevel.Error);
            }
            End();
        }

        // Fin de flux, erreur ou fermeture demandée : Exited n'est levé qu'une fois.
        private void End()
        {
            Dispose();
            if (Interlocked.Exchange(ref _ended, 1) != 0)
            {
                return;
            }
            try
            {
                Exited?.Invoke();
            }
            catch (Exception ex)
            {
                Journal.Note("Connexion : fin de session", ex.ToString(), JournalLevel.Error);
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0)
            {
                return;
            }
            _writes.CompleteAdding();
            Close();
        }

        /// <summary>Ferme le support : la lecture bloquée se termine alors d'elle-même.</summary>
        protected abstract void Close();

        /// <summary>Touche Entrée, envoyée par le terminal sous la forme CR, traduite selon le réglage de la session.</summary>
        protected static byte[] MapEnter(byte[] data, byte[] enter)
        {
            if (Array.IndexOf(data, (byte)'\r') < 0)
            {
                return data;
            }
            var outp = new List<byte>(data.Length + 8);
            foreach (var b in data)
            {
                if (b == '\r')
                {
                    outp.AddRange(enter);
                }
                else
                {
                    outp.Add(b);
                }
            }
            return outp.ToArray();
        }

        internal static async Task<TcpClient> Dial(string host, int port, CancellationToken ct)
        {
            if (!ConnCheck.IsHost(host))
            {
                throw new ArgumentException("Hôte refusé.");
            }
            if (!ConnCheck.IsPort(port))
            {
                throw new ArgumentException("Port refusé.");
            }
            var client = new TcpClient(System.Net.Sockets.AddressFamily.InterNetworkV6) { NoDelay = true };
            client.Client.DualMode = true;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                var connect = client.ConnectAsync(host, port);
                var done = await Task.WhenAny(connect, Task.Delay(Timeout.Infinite, timeout.Token)).ConfigureAwait(false);
                if (done != connect)
                {
                    ct.ThrowIfCancellationRequested();
                    throw new TimeoutException("Aucune réponse de " + host + " sur le port " + port + " en 10 s.");
                }
                await connect.ConfigureAwait(false);
                return client;
            }
            catch
            {
                client.Dispose();
                throw;
            }
        }
    }

    /// <summary>
    /// Client Telnet (RFC 854). Rien n'est chiffré : le mot de passe tapé passe en clair sur le réseau.
    /// Seules quatre options sont acceptées (ECHO, SGA, NAWS, TTYPE) ; toute autre demande du serveur est refusée,
    /// une seule fois par option pour qu'un serveur ne puisse pas entretenir une boucle de négociation.
    /// </summary>
    public sealed class TelnetTransport : StreamTransport
    {
        private const byte Se = 240, Sb = 250, Will = 251, Wont = 252, Do = 253, Dont = 254, Iac = 255;
        private const byte OptEcho = 1, OptSga = 3, OptTtype = 24, OptNaws = 31;
        private const int MaxSub = 512;
        private static readonly Regex TermRx = new Regex(@"^[A-Za-z0-9\-]{1,40}\z", RegexOptions.Compiled);

        private enum St { Data, Iac, Opt, Sub, SubIac }

        private readonly TcpClient _client;
        private readonly byte[] _term, _enter;
        private readonly object _sync = new object();
        // Options en vigueur de chaque côté, et refus déjà envoyés.
        private readonly bool[] _remote = new bool[256], _local = new bool[256], _refusedRemote = new bool[256], _refusedLocal = new bool[256];
        private readonly List<byte> _sub = new List<byte>(MaxSub);
        private readonly byte[] _out = new byte[1 << 14];
        private St _st;
        private byte _cmd;
        private bool _subOverflow, _afterCr;
        private int _cols = 80, _rows = 24;

        private TelnetTransport(TcpClient client, string term, string newline)
        {
            _client = client;
            _term = Encoding.ASCII.GetBytes(term != null && TermRx.IsMatch(term) ? term : "xterm-256color");
            _enter = newline == "cr" ? new byte[] { 13, 0 } : newline == "lf" ? new byte[] { 10 } : new byte[] { 13, 10 };
        }

        public static async Task<TelnetTransport> Connect(string host, int port, string term, string newline, CancellationToken ct)
        {
            var client = await Dial(host, port, ct).ConfigureAwait(false);
            var t = new TelnetTransport(client, term, newline);
            t.Run(client.GetStream(), "telnet");
            return t;
        }

        public override void Resize(int cols, int rows)
        {
            lock (_sync)
            {
                _cols = cols;
                _rows = rows;
                if (_local[OptNaws])
                {
                    SendSize();
                }
            }
        }

        protected override byte[] Encode(byte[] data)
        {
            // Sans écho du serveur, l'écran ne montrerait rien de ce qui est tapé : Vigie l'affiche lui-même.
            bool echo;
            lock (_sync)
            {
                echo = !_remote[OptEcho];
            }
            if (echo)
            {
                var shown = MapEnter(data, new byte[] { 13, 10 });
                Emit(shown, shown.Length);
            }
            data = MapEnter(data, _enter);
            if (Array.IndexOf(data, Iac) < 0)
            {
                return data;
            }
            var wire = new List<byte>(data.Length + 4);
            foreach (var b in data)
            {
                wire.Add(b);
                if (b == Iac)
                {
                    wire.Add(Iac);
                }
            }
            return wire.ToArray();
        }

        protected override void Received(byte[] data, int length)
        {
            var n = 0;
            lock (_sync)
            {
                for (var i = 0; i < length; i++)
                {
                    var b = data[i];
                    switch (_st)
                    {
                        case St.Data:
                            if (b == Iac)
                            {
                                _st = St.Iac;
                                break;
                            }
                            // CR NUL veut dire CR seul : le NUL n'a pas à atteindre le terminal.
                            if (!(b == 0 && _afterCr))
                            {
                                _out[n++] = b;
                            }
                            _afterCr = b == 13;
                            break;
                        case St.Iac:
                            if (b == Iac)
                            {
                                _out[n++] = Iac;
                                _st = St.Data;
                            }
                            else if (b >= Will && b <= Dont)
                            {
                                _cmd = b;
                                _st = St.Opt;
                            }
                            else if (b == Sb)
                            {
                                _sub.Clear();
                                _subOverflow = false;
                                _st = St.Sub;
                            }
                            else
                            {
                                _st = St.Data; // NOP, GA, AYT… sans effet ici
                            }
                            break;
                        case St.Opt:
                            Negotiate(_cmd, b);
                            _st = St.Data;
                            break;
                        case St.Sub:
                            if (b == Iac)
                            {
                                _st = St.SubIac;
                            }
                            else
                            {
                                Collect(b);
                            }
                            break;
                        case St.SubIac:
                            if (b == Se)
                            {
                                if (!_subOverflow)
                                {
                                    SubOption();
                                }
                                _st = St.Data;
                            }
                            else if (b == Iac)
                            {
                                Collect(Iac);
                                _st = St.Sub;
                            }
                            else
                            {
                                _st = St.Data; // sous-négociation mal formée : abandonnée
                            }
                            break;
                    }
                    if (n == _out.Length)
                    {
                        Emit(_out, n);
                        n = 0;
                    }
                }
            }
            Emit(_out, n);
        }

        private void Collect(byte b)
        {
            if (_sub.Count < MaxSub)
            {
                _sub.Add(b);
            }
            else
            {
                _subOverflow = true;
            }
        }

        private void Negotiate(byte cmd, byte opt)
        {
            switch (cmd)
            {
                case Will:
                    if (opt == OptEcho || opt == OptSga)
                    {
                        if (!_remote[opt])
                        {
                            _remote[opt] = true;
                            Reply(Do, opt);
                        }
                    }
                    else if (!_refusedRemote[opt])
                    {
                        _refusedRemote[opt] = true;
                        Reply(Dont, opt);
                    }
                    break;
                case Wont:
                    if (_remote[opt])
                    {
                        _remote[opt] = false;
                        Reply(Dont, opt);
                    }
                    break;
                case Do:
                    if (opt == OptSga || opt == OptNaws || opt == OptTtype)
                    {
                        if (!_local[opt])
                        {
                            _local[opt] = true;
                            Reply(Will, opt);
                            if (opt == OptNaws)
                            {
                                SendSize();
                            }
                        }
                    }
                    else if (!_refusedLocal[opt])
                    {
                        _refusedLocal[opt] = true;
                        Reply(Wont, opt);
                    }
                    break;
                case Dont:
                    if (_local[opt])
                    {
                        _local[opt] = false;
                        Reply(Wont, opt);
                    }
                    break;
            }
        }

        private void SubOption()
        {
            // TTYPE SEND : seule sous-négociation à laquelle Vigie répond.
            if (_sub.Count >= 2 && _sub[0] == OptTtype && _sub[1] == 1 && _local[OptTtype])
            {
                var msg = new List<byte> { Iac, Sb, OptTtype, 0 };
                msg.AddRange(_term);
                msg.Add(Iac);
                msg.Add(Se);
                Send(msg.ToArray());
            }
        }

        private void SendSize()
        {
            var msg = new List<byte> { Iac, Sb, OptNaws };
            foreach (var v in new[] { _cols, _rows })
            {
                var w = (ushort)Math.Max(1, Math.Min(v, ushort.MaxValue));
                foreach (var b in new[] { (byte)(w >> 8), (byte)w })
                {
                    msg.Add(b);
                    if (b == Iac)
                    {
                        msg.Add(Iac);
                    }
                }
            }
            msg.Add(Iac);
            msg.Add(Se);
            Send(msg.ToArray());
        }

        private void Reply(byte cmd, byte opt) => Send(new[] { Iac, cmd, opt });

        protected override void Close() => _client.Dispose();
    }
}
