using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Vigie.Core.Connect
{
    /// <summary>
    /// Client SFTP version 3 sur l'entrée et la sortie d'un ssh.exe lancé en sous-système (-s … sftp).
    /// ssh.exe garde l'authentification et la vérification de l'hôte ; ici, on ne fait que parler le protocole de fichiers.
    /// Le serveur n'est pas digne de confiance : toute longueur reçue est plafonnée avant d'allouer quoi que ce soit.
    /// </summary>
    public sealed class SftpFs : IRemoteFs
    {
        private const byte Init = 1, Version = 2, OpenReq = 3, CloseReq = 4, ReadReq = 5, WriteReq = 6, LstatReq = 7,
            OpenDir = 11, ReadDir = 12, RemoveReq = 13, MkDirReq = 14, RmDirReq = 15, RealPath = 16, StatReq = 17, RenameReq = 18;
        private const byte Status = 101, Handle = 102, Data = 103, Name = 104, Attrs = 105;
        private const uint StOk = 0, StEof = 1, StNoSuchFile = 2, StDenied = 3;
        private const uint FlRead = 1, FlWrite = 2, FlCreate = 8, FlTrunc = 0x10;
        private const uint AtSize = 1, AtUidGid = 2, AtPerms = 4, AtTime = 8, AtExtended = 0x80000000;
        private const int MaxPacket = 256 * 1024, Chunk = 32 * 1024, Window = 16, MaxEntries = 50000, MaxStderr = 64;

        private static readonly Encoding Utf8 = new UTF8Encoding(false);
        private readonly ProcessStartInfo _psi;
        private readonly SemaphoreSlim _gate = new SemaphoreSlim(1, 1);
        private readonly LinkedList<string> _stderr = new LinkedList<string>();
        private Process _process;
        private Stream _in, _out;
        private uint _nextId;
        private int _disposed;

        public string Title { get; }

        /// <summary>Dernières lignes d'erreur de ssh.exe : empreinte changée, refus d'authentification…</summary>
        public string LastError
        {
            get
            {
                lock (_stderr)
                {
                    return string.Join("\n", _stderr);
                }
            }
        }

        /// <summary>Chaque ligne d'erreur de ssh.exe, sur un fil d'arrière-plan.</summary>
        public event Action<string> Diagnostic;

        public SftpFs(string title, ProcessStartInfo psi)
        {
            Title = title;
            _psi = psi ?? throw new ArgumentNullException(nameof(psi));
        }

        public Task Open(CancellationToken ct) => Task.Run(() =>
        {
            _process = new Process { StartInfo = _psi, EnableRaisingEvents = true };
            _process.ErrorDataReceived += (s, e) =>
            {
                if (e.Data == null)
                {
                    return;
                }
                var line = e.Data.Length > 500 ? e.Data.Substring(0, 500) : e.Data;
                lock (_stderr)
                {
                    _stderr.AddLast(line);
                    while (_stderr.Count > MaxStderr)
                    {
                        _stderr.RemoveFirst();
                    }
                }
                try
                {
                    Diagnostic?.Invoke(line);
                }
                catch (Exception) { }
            };
            _process.Start();
            SshLaunch.Adopt(_process); // ssh caché : il meurt avec Vigie, même fermée brutalement
            _process.BeginErrorReadLine();
            _in = _process.StandardOutput.BaseStream;
            _out = _process.StandardInput.BaseStream;

            using (ct.Register(Kill))
            {
                try
                {
                    var w = new PacketWriter(Init);
                    w.U32(3);
                    Send(w);
                    var p = Receive();
                    if (p.Type != Version)
                    {
                        throw new IOException("Réponse SFTP inattendue à l'ouverture.");
                    }
                    if (p.U32() < 3)
                    {
                        throw new IOException("Version SFTP du serveur trop ancienne.");
                    }
                }
                catch (Exception ex) when (ex is IOException || ex is ObjectDisposedException || ex is InvalidOperationException)
                {
                    ct.ThrowIfCancellationRequested();
                    throw new IOException(Failure("La session SFTP n'a pas pu s'ouvrir."), ex);
                }
            }
        }, ct);

        // ---------- Opérations ----------

        public Task<string> Home(CancellationToken ct = default) => Call(ct, () => Real("."));

        public Task<List<RemoteItem>> List(string path, CancellationToken ct = default) => Call(ct, () =>
        {
            var handle = OpenHandle(OpenDir, w => w.Str(path));
            var items = new List<RemoteItem>();
            try
            {
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    var p = Request(ReadDir, w => w.Bytes(handle));
                    if (p.Type == Status)
                    {
                        var code = p.U32();
                        if (code == StEof)
                        {
                            break;
                        }
                        throw StatusError(code, p, path);
                    }
                    if (p.Type != Name)
                    {
                        throw Unexpected();
                    }
                    var count = p.U32();
                    for (uint i = 0; i < count; i++)
                    {
                        var name = p.Str();
                        var longName = p.Str();
                        var a = ReadAttrs(p);
                        if (name == "." || name == ".." || name.Length == 0 || name.IndexOf('/') >= 0)
                        {
                            continue;
                        }
                        if (items.Count >= MaxEntries)
                        {
                            continue;
                        }
                        items.Add(new RemoteItem
                        {
                            Name = name,
                            Path = Join(path, name),
                            Dir = a.IsDir,
                            Link = a.IsLink,
                            Size = a.Size,
                            Modified = a.Time,
                            Perms = longName.Length > 10 ? longName.Substring(0, 10) : longName,
                        });
                    }
                }
            }
            finally
            {
                CloseHandle(handle);
            }

            // Un lien vers un dossier doit s'ouvrir comme un dossier : seul STAT suit le lien.
            foreach (var link in items.Where(i => i.Link).Take(500))
            {
                var p = Request(StatReq, w => w.Str(link.Path));
                if (p.Type == Attrs)
                {
                    link.Dir = ReadAttrs(p).IsDir;
                }
            }
            return items.OrderByDescending(i => i.Dir).ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ToList();
        });

        public Task Download(RemoteItem item, string localFile, IProgress<long> progress, CancellationToken ct) => Call(ct, () =>
        {
            if (item.Dir)
            {
                throw new IOException("Seuls les fichiers se téléchargent.");
            }
            var part = localFile + ".part";
            var handle = OpenHandle(OpenReq, w =>
            {
                w.Str(item.Path);
                w.U32(FlRead);
                w.U32(0);
            });
            var ok = false;
            try
            {
                using (var f = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    var pending = new Dictionary<uint, (ulong Offset, int Length)>();
                    ulong next = 0, end = 0;
                    long done = 0;
                    var eof = false;
                    while (true)
                    {
                        while (!eof && pending.Count < Window)
                        {
                            var id = Ask(ReadReq, w =>
                            {
                                w.Bytes(handle);
                                w.U64(next);
                                w.U32(Chunk);
                            });
                            pending[id] = (next, Chunk);
                            next += Chunk;
                        }
                        if (pending.Count == 0)
                        {
                            break;
                        }
                        ct.ThrowIfCancellationRequested();
                        var p = Receive();
                        if (!pending.TryGetValue(p.Id, out var req))
                        {
                            throw Unexpected();
                        }
                        pending.Remove(p.Id);
                        if (p.Type == Status)
                        {
                            var code = p.U32();
                            if (code != StEof)
                            {
                                throw StatusError(code, p, item.Path);
                            }
                            eof = true;
                            continue;
                        }
                        if (p.Type != Data)
                        {
                            throw Unexpected();
                        }
                        var n = p.DataInto(out var buf, out var at);
                        if (n > req.Length)
                        {
                            throw Unexpected();
                        }
                        f.Position = (long)req.Offset;
                        f.Write(buf, at, n);
                        end = Math.Max(end, req.Offset + (ulong)n);
                        done += n;
                        progress?.Report(done);
                        // Lecture courte avant la fin : on redemande le reste.
                        if (n > 0 && n < req.Length && !eof)
                        {
                            var rest = req.Length - n;
                            var off = req.Offset + (ulong)n;
                            var id = Ask(ReadReq, w =>
                            {
                                w.Bytes(handle);
                                w.U64(off);
                                w.U32((uint)rest);
                            });
                            pending[id] = (off, rest);
                        }
                        else if (n == 0)
                        {
                            eof = true;
                        }
                    }
                    f.SetLength((long)end);
                }
                ok = true;
            }
            finally
            {
                CloseHandle(handle);
                if (!ok)
                {
                    TryDelete(part);
                }
            }
            if (File.Exists(localFile))
            {
                File.Delete(localFile);
            }
            File.Move(part, localFile);
            return true;
        });

        public Task<string> Upload(string localFile, string remoteDir, IProgress<long> progress, CancellationToken ct) => Call(ct, () =>
        {
            var target = Join(remoteDir, CheckName(Path.GetFileName(localFile)));
            var handle = OpenHandle(OpenReq, w =>
            {
                w.Str(target);
                w.U32(FlWrite | FlCreate | FlTrunc);
                w.U32(0);
            });
            try
            {
                using var f = new FileStream(localFile, FileMode.Open, FileAccess.Read, FileShare.Read);
                var buf = new byte[Chunk];
                var pending = new HashSet<uint>();
                ulong offset = 0;
                long done = 0;
                var more = true;
                while (more || pending.Count > 0)
                {
                    while (more && pending.Count < Window)
                    {
                        ct.ThrowIfCancellationRequested();
                        var n = f.Read(buf, 0, buf.Length);
                        if (n <= 0)
                        {
                            more = false;
                            break;
                        }
                        var off = offset;
                        pending.Add(Ask(WriteReq, w =>
                        {
                            w.Bytes(handle);
                            w.U64(off);
                            w.Bytes(buf, 0, n);
                        }));
                        offset += (ulong)n;
                    }
                    if (pending.Count == 0)
                    {
                        break;
                    }
                    var p = Receive();
                    if (!pending.Remove(p.Id) || p.Type != Status)
                    {
                        throw Unexpected();
                    }
                    var code = p.U32();
                    if (code != StOk)
                    {
                        throw StatusError(code, p, target);
                    }
                    done = Math.Min((long)offset, done + Chunk);
                    progress?.Report(done);
                }
                progress?.Report((long)offset);
            }
            finally
            {
                CloseHandle(handle);
            }
            return target;
        });

        public Task MakeDir(string parent, string name, CancellationToken ct = default) => Call(ct, () =>
        {
            var path = Join(parent, CheckName(name));
            Expect(Request(MkDirReq, w =>
            {
                w.Str(path);
                w.U32(0);
            }), path);
            return true;
        });

        public Task Delete(RemoteItem item, CancellationToken ct = default) => Call(ct, () =>
        {
            if (item.Dir && !item.Link)
            {
                var p = Request(RmDirReq, w => w.Str(item.Path));
                if (p.Type == Status)
                {
                    var code = p.U32();
                    if (code == StOk)
                    {
                        return true;
                    }
                    // RMDIR n'efface jamais un contenu : un échec vient le plus souvent d'un dossier non vide.
                    throw new IOException("Le dossier « " + item.Name + " » n'a pas pu être supprimé : il doit être vide.");
                }
                throw Unexpected();
            }
            Expect(Request(RemoveReq, w => w.Str(item.Path)), item.Path);
            return true;
        });

        public Task Rename(RemoteItem item, string newName, CancellationToken ct = default) => Call(ct, () =>
        {
            var target = Join(Parent(item.Path) ?? "/", CheckName(newName));
            Expect(Request(RenameReq, w =>
            {
                w.Str(item.Path);
                w.Str(target);
            }), item.Path);
            return true;
        });

        public string Parent(string path)
        {
            if (string.IsNullOrEmpty(path))
            {
                return null;
            }
            var p = path.TrimEnd('/');
            if (p.Length == 0)
            {
                return null;
            }
            var cut = p.LastIndexOf('/');
            if (cut < 0)
            {
                return null;
            }
            return cut == 0 ? "/" : p.Substring(0, cut);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }
            Kill();
            try
            {
                _process?.Dispose();
            }
            catch (Exception) { }
            _gate.Dispose();
        }

        // ---------- Outils ----------

        private static string Join(string dir, string name) => (string.IsNullOrEmpty(dir) ? "." : dir.TrimEnd('/')) + "/" + name;

        private static string CheckName(string name)
        {
            if (string.IsNullOrEmpty(name) || name == "." || name == ".." || name.IndexOf('/') >= 0 || name.IndexOf('\0') >= 0)
            {
                throw new IOException("Nom refusé : ni « / », ni « . » ou « .. ».");
            }
            return name;
        }

        private string Real(string path)
        {
            var p = Request(RealPath, w => w.Str(path));
            if (p.Type == Status)
            {
                throw StatusError(p.U32(), p, path);
            }
            if (p.Type != Name || p.U32() < 1)
            {
                throw Unexpected();
            }
            return p.Str();
        }

        private async Task<T> Call<T>(CancellationToken ct, Func<T> body)
        {
            if (_in == null)
            {
                throw new InvalidOperationException("Session SFTP non ouverte.");
            }
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                return await Task.Run(() =>
                {
                    try
                    {
                        return body();
                    }
                    catch (Exception ex) when (ex is ObjectDisposedException || ex is InvalidOperationException && Exited)
                    {
                        throw new IOException(Failure("La session SFTP s'est fermée."), ex);
                    }
                    catch (EndOfStreamException ex)
                    {
                        throw new IOException(Failure("La session SFTP s'est fermée."), ex);
                    }
                }, ct).ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }

        private Task Call(CancellationToken ct, Func<bool> body) => Call<bool>(ct, body);

        private bool Exited
        {
            get
            {
                try
                {
                    return _process == null || _process.HasExited;
                }
                catch (InvalidOperationException)
                {
                    return true;
                }
            }
        }

        private string Failure(string head)
        {
            if (_process != null && Exited)
            {
                // L'attente sans délai garantit que les dernières lignes d'erreur sont arrivées.
                try
                {
                    _process.WaitForExit(2000);
                    _process.WaitForExit();
                }
                catch (Exception) { }
            }
            var err = LastError;
            return err.Length == 0 ? head : head + "\n" + err;
        }

        private void Kill()
        {
            try
            {
                if (_process != null && !_process.HasExited)
                {
                    _process.Kill();
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException || ex is System.ComponentModel.Win32Exception) { }
        }

        private byte[] OpenHandle(byte type, Action<PacketWriter> fill)
        {
            var p = Request(type, fill);
            if (p.Type == Status)
            {
                throw StatusError(p.U32(), p, null);
            }
            if (p.Type != Handle)
            {
                throw Unexpected();
            }
            var h = p.Bytes();
            if (h.Length > 256)
            {
                throw Unexpected();
            }
            return h;
        }

        private void CloseHandle(byte[] handle)
        {
            try
            {
                Request(CloseReq, w => w.Bytes(handle));
            }
            catch (IOException) { }
        }

        private void Expect(Packet p, string path)
        {
            if (p.Type != Status)
            {
                throw Unexpected();
            }
            var code = p.U32();
            if (code != StOk)
            {
                throw StatusError(code, p, path);
            }
        }

        private static IOException StatusError(uint code, Packet p, string path)
        {
            var message = "";
            try
            {
                message = p.Str();
            }
            catch (IOException) { }
            if (message.Length > 300)
            {
                message = message.Substring(0, 300);
            }
            var what = code == StNoSuchFile ? "introuvable" : code == StDenied ? "accès refusé" : code == StEof ? "fin de fichier" : "échec (" + code + ")";
            return new IOException((path == null ? "SFTP : " : path + " : ") + what + (message.Length > 0 ? " — " + message : ""));
        }

        private static IOException Unexpected() => new IOException("Réponse SFTP inattendue du serveur.");

        private static FileAttrs ReadAttrs(Packet p)
        {
            var a = new FileAttrs();
            var flags = p.U32();
            if ((flags & AtSize) != 0)
            {
                a.Size = (long)Math.Min(p.U64(), long.MaxValue);
            }
            if ((flags & AtUidGid) != 0)
            {
                p.U32();
                p.U32();
            }
            if ((flags & AtPerms) != 0)
            {
                a.Perms = p.U32();
            }
            if ((flags & AtTime) != 0)
            {
                p.U32();
                a.Time = DateTimeOffset.FromUnixTimeSeconds(p.U32()).UtcDateTime;
            }
            if ((flags & AtExtended) != 0)
            {
                var n = p.U32();
                if (n > 1000)
                {
                    throw Unexpected();
                }
                for (uint i = 0; i < n; i++)
                {
                    p.Bytes();
                    p.Bytes();
                }
            }
            return a;
        }

        private sealed class FileAttrs
        {
            public long Size;
            public uint? Perms;
            public DateTime? Time;
            public bool IsDir => Perms is uint v && (v & 0xF000) == 0x4000;
            public bool IsLink => Perms is uint v && (v & 0xF000) == 0xA000;
        }

        // ---------- Paquets ----------

        private Packet Request(byte type, Action<PacketWriter> fill)
        {
            var id = Ask(type, fill);
            var p = Receive();
            if (p.Id != id)
            {
                throw Unexpected();
            }
            return p;
        }

        private uint Ask(byte type, Action<PacketWriter> fill)
        {
            var id = ++_nextId;
            var w = new PacketWriter(type);
            w.U32(id);
            fill(w);
            Send(w);
            return id;
        }

        private void Send(PacketWriter w)
        {
            var body = w.ToArray();
            var head = new byte[4];
            Be(head, 0, (uint)body.Length);
            _out.Write(head, 0, 4);
            _out.Write(body, 0, body.Length);
            _out.Flush();
        }

        private Packet Receive()
        {
            var head = ReadExact(4);
            var len = (head[0] << 24) | (head[1] << 16) | (head[2] << 8) | head[3];
            // Longueur annoncée par le serveur : plafonnée avant toute allocation.
            if (len < 1 || len > MaxPacket)
            {
                throw new IOException("Paquet SFTP refusé : taille annoncée " + (uint)len + " octets.");
            }
            var body = ReadExact(len);
            var p = new Packet(body);
            if (p.Type != Version)
            {
                p.Id = p.U32();
            }
            return p;
        }

        private byte[] ReadExact(int n)
        {
            var buf = new byte[n];
            var got = 0;
            while (got < n)
            {
                var r = _in.Read(buf, got, n - got);
                if (r <= 0)
                {
                    throw new EndOfStreamException();
                }
                got += r;
            }
            return buf;
        }

        private static void Be(byte[] b, int at, uint v)
        {
            b[at] = (byte)(v >> 24);
            b[at + 1] = (byte)(v >> 16);
            b[at + 2] = (byte)(v >> 8);
            b[at + 3] = (byte)v;
        }

        private static void TryDelete(string file)
        {
            try
            {
                File.Delete(file);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
        }

        private sealed class PacketWriter
        {
            private readonly MemoryStream _m = new MemoryStream();
            public PacketWriter(byte type) { _m.WriteByte(type); }

            public void U32(uint v)
            {
                var b = new byte[4];
                Be(b, 0, v);
                _m.Write(b, 0, 4);
            }

            public void U64(ulong v)
            {
                U32((uint)(v >> 32));
                U32((uint)v);
            }

            public void Bytes(byte[] b) => Bytes(b, 0, b.Length);

            public void Bytes(byte[] b, int at, int n)
            {
                U32((uint)n);
                _m.Write(b, at, n);
            }

            public void Str(string s) => Bytes(Utf8.GetBytes(s ?? ""));
            public byte[] ToArray() => _m.ToArray();
        }

        private sealed class Packet
        {
            private readonly byte[] _b;
            private int _at;
            public byte Type;
            public uint Id;

            public Packet(byte[] body)
            {
                _b = body;
                Type = body[0];
                _at = 1;
            }

            private void Need(int n)
            {
                if (n < 0 || _at + n > _b.Length)
                {
                    throw new IOException("Paquet SFTP tronqué.");
                }
            }

            public uint U32()
            {
                Need(4);
                var v = (uint)(_b[_at] << 24 | _b[_at + 1] << 16 | _b[_at + 2] << 8 | _b[_at + 3]);
                _at += 4;
                return v;
            }

            public ulong U64() => ((ulong)U32() << 32) | U32();

            private int Length()
            {
                var n = U32();
                if (n > int.MaxValue)
                {
                    throw new IOException("Paquet SFTP tronqué.");
                }
                Need((int)n);
                return (int)n;
            }

            public byte[] Bytes()
            {
                var n = Length();
                var r = new byte[n];
                Buffer.BlockCopy(_b, _at, r, 0, n);
                _at += n;
                return r;
            }

            public string Str()
            {
                var n = Length();
                var s = Utf8.GetString(_b, _at, n);
                _at += n;
                return s;
            }

            /// <summary>Données d'un paquet DATA, sans copie.</summary>
            public int DataInto(out byte[] buf, out int at)
            {
                var n = Length();
                buf = _b;
                at = _at;
                _at += n;
                return n;
            }
        }
    }
}
