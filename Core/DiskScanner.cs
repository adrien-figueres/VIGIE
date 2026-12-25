using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace Vigie.Core
{
    public enum ContentKind : byte { Folder, Video, Image, Audio, Archive, Executable, Document, System, Other }

    /// <summary>
    /// Nœud de la carte. Pour tenir sur un volume de plusieurs millions de fichiers, seuls les fichiers
    /// notables d'un dossier sont gardés un par un ; le reste est replié dans un nœud « IsRest ».
    /// </summary>
    public sealed class DiskNode
    {
        public string Name;
        public DiskNode Parent;
        public List<DiskNode> Children;
        public long Size, FileCount;
        public long[] Kinds;
        public ContentKind Kind;
        public bool IsDir, IsRest, Denied;

        public string FullPath
        {
            get
            {
                if (IsRest)
                {
                    return Parent?.FullPath ?? Name;
                }
                if (Parent == null)
                {
                    return Name;
                }
                var parts = new List<string>();
                for (var n = this; n != null; n = n.Parent)
                {
                    parts.Add(n.Name);
                }
                parts.Reverse();
                var sb = new StringBuilder(parts[0].TrimEnd('\\'));
                for (var i = 1; i < parts.Count; i++)
                {
                    sb.Append('\\').Append(parts[i]);
                }
                return sb.ToString();
            }
        }

        public ContentKind Dominant
        {
            get
            {
                if (Kinds == null)
                {
                    return Kind;
                }
                var best = ContentKind.Other;
                long max = -1;
                for (var i = 1; i < Kinds.Length; i++)
                {
                    if (Kinds[i] > max)
                    {
                        max = Kinds[i];
                        best = (ContentKind)i;
                    }
                }
                return best;
            }
        }
    }

    public sealed class ScanResult
    {
        public DiskNode Root;
        public long Files, Dirs, DeniedDirs, ReparseSkipped, CloudBytes;
        public TimeSpan Elapsed;
        public bool Canceled;
    }

    public sealed class ScanProgress
    {
        public long Files, Dirs, Bytes, Denied;
        public string Current;
    }

    public sealed class FoundFile
    {
        public string Path;
        public long Size;
        public DateTime Modified;
        public FileAttributes Attr;
    }

    /// <summary>Parcours de dossiers maison : rapide, prudent, sans jamais suivre un point de réanalyse.</summary>
    public static class DiskScanner
    {
        public const int KindCount = 9;
        private const int KeepMax = 512, KeepSmall = 12, CompactAt = 1024;
        private const long NotableSize = 256 * 1024;

        private const uint AttrDir = 0x10, AttrSystem = 0x4, AttrReparse = 0x400, AttrOffline = 0x1000,
            AttrRecallOpen = 0x40000, AttrRecallAccess = 0x400000;

        private static readonly Dictionary<string, ContentKind> ByExt = BuildExt();

        private static Dictionary<string, ContentKind> BuildExt()
        {
            var d = new Dictionary<string, ContentKind>(StringComparer.OrdinalIgnoreCase);
            void Add(ContentKind k, string list)
            {
                foreach (var e in list.Split(' '))
                {
                    d[e] = k;
                }
            }
            Add(ContentKind.Video, "mp4 mkv avi mov wmv webm m4v mpg mpeg ts m2ts flv vob 3gp ogv");
            Add(ContentKind.Image, "jpg jpeg png gif bmp tif tiff webp heic heif avif ico svg raw cr2 cr3 nef arw dng psd xcf");
            Add(ContentKind.Audio, "mp3 flac wav ogg opus m4a aac wma aiff ape mid midi");
            Add(ContentKind.Archive, "zip rar 7z tar gz tgz bz2 xz zst cab iso img vhd vhdx vmdk wim esd qcow2 dmg lz4 jar nupkg");
            Add(ContentKind.Executable, "exe dll msi msix msixbundle appx appxbundle ocx cpl scr com bat cmd ps1 psm1 vbs js wsf jar node pyd so");
            Add(ContentKind.Document, "pdf doc docx docm xls xlsx xlsm ppt pptx odt ods odp rtf txt md csv epub mobi html htm xml json yml yaml log tex one msg eml pst ost");
            Add(ContentKind.System, "sys drv mui cat etl evtx dmp mdmp pdb lib obj ilk pch ipch nls ttf otf fon manifest mum regtrans-ms blf");
            d["js"] = ContentKind.Document;
            return d;
        }

        public static ContentKind KindOf(string name, uint attrs = 0)
        {
            if ((attrs & AttrSystem) != 0)
            {
                return ContentKind.System;
            }
            var dot = name.LastIndexOf('.');
            if (dot < 0 || dot == name.Length - 1)
            {
                return ContentKind.Other;
            }
            return ByExt.TryGetValue(name.Substring(dot + 1), out var k) ? k : ContentKind.Other;
        }

        public static string KindLabel(ContentKind k)
        {
            switch (k)
            {
                case ContentKind.Folder: return "Dossier";
                case ContentKind.Video: return "Vidéo";
                case ContentKind.Image: return "Image";
                case ContentKind.Audio: return "Audio";
                case ContentKind.Archive: return "Archive et image disque";
                case ContentKind.Executable: return "Exécutable";
                case ContentKind.Document: return "Document";
                case ContentKind.System: return "Système";
                default: return "Autre";
            }
        }

        /// <summary>Peu de fils sur un disque à plateaux : y multiplier les lectures le ralentit.</summary>
        public static int SuggestThreads(bool rotational)
            => rotational ? 2 : Math.Max(2, Math.Min(4, Environment.ProcessorCount / 2));

        private struct Work
        {
            public DiskNode Node;
            public string Path;
        }

        private sealed class Shared
        {
            public readonly ConcurrentStack<Work> Stack = new ConcurrentStack<Work>();
            public readonly SemaphoreSlim Signal = new SemaphoreSlim(0);
            public int Pending;
            public long Files, Dirs, Bytes, Denied, Reparse, Cloud;
            public volatile string Current;
        }

        public static Task<ScanResult> Scan(string root, int threads, Action<ScanProgress> progress, CancellationToken ct)
        {
            var tcs = new TaskCompletionSource<ScanResult>();
            var started = DateTime.UtcNow;
            var shared = new Shared();
            var rootNode = new DiskNode { Name = root, IsDir = true, Kinds = new long[KindCount], Kind = ContentKind.Folder };
            shared.Pending = 1;
            shared.Stack.Push(new Work { Node = rootNode, Path = root });
            shared.Signal.Release();

            var done = new CountdownEvent(threads);
            for (var i = 0; i < threads; i++)
            {
                var t = new Thread(() =>
                {
                    try
                    {
                        Worker(shared, threads, ct);
                    }
                    catch (Exception ex)
                    {
                        Journal.Note("Scanner de disque", ex.Message, JournalLevel.Warning);
                    }
                    finally
                    {
                        done.Signal();
                    }
                }, 256 * 1024) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "Vigie.Scan" };
                t.Start();
            }

            var finisher = new Thread(() =>
            {
                while (!done.Wait(200))
                {
                    progress?.Invoke(new ScanProgress
                    {
                        Files = Interlocked.Read(ref shared.Files), Dirs = Interlocked.Read(ref shared.Dirs),
                        Bytes = Interlocked.Read(ref shared.Bytes), Denied = Interlocked.Read(ref shared.Denied),
                        Current = shared.Current
                    });
                }
                done.Dispose();
                try
                {
                    Finish(rootNode);
                    tcs.TrySetResult(new ScanResult
                    {
                        Root = rootNode, Files = shared.Files, Dirs = shared.Dirs, DeniedDirs = shared.Denied,
                        ReparseSkipped = shared.Reparse, CloudBytes = shared.Cloud,
                        Elapsed = DateTime.UtcNow - started, Canceled = ct.IsCancellationRequested
                    });
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            }) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "Vigie.ScanEnd" };
            finisher.Start();
            return tcs.Task;
        }

        private static void Worker(Shared s, int threads, CancellationToken ct)
        {
            while (true)
            {
                s.Signal.Wait();
                if (ct.IsCancellationRequested || Volatile.Read(ref s.Pending) == 0)
                {
                    s.Signal.Release();
                    return;
                }
                if (!s.Stack.TryPop(out var w))
                {
                    continue;
                }
                try
                {
                    Visit(s, w);
                }
                catch (Exception ex) when (ex is IOException || ex is ArgumentException || ex is PathTooLongException) { }
                if (Interlocked.Decrement(ref s.Pending) == 0)
                {
                    s.Signal.Release(threads);
                }
            }
        }

        private sealed class Fold
        {
            public long Size, Count;
            public readonly long[] Kinds = new long[KindCount];
        }

        private static unsafe void Visit(Shared s, Work w)
        {
            var node = w.Node;
            s.Current = w.Path;
            var h = FindFirstFileExW(Long(w.Path) + (w.Path.EndsWith("\\", StringComparison.Ordinal) ? "*" : "\\*"), 1, out var d, 0, IntPtr.Zero, 2);
            if (h == new IntPtr(-1))
            {
                var err = Marshal.GetLastWin32Error();
                if (err == 5 || err == 32 || err == 1920)
                {
                    node.Denied = true;
                    Interlocked.Increment(ref s.Denied);
                }
                return;
            }

            var keep = new List<DiskNode>();
            var fold = new Fold();
            var dirs = 0L;
            var files = 0L;
            var bytes = 0L;
            try
            {
                do
                {
                    var name = new string((char*)d.Name);
                    if (name == "." || name == "..")
                    {
                        continue;
                    }

                    if ((d.Attributes & AttrDir) != 0)
                    {
                        // Jonctions et liens symboliques : les suivre compterait deux fois, voire bouclerait.
                        if ((d.Attributes & AttrReparse) != 0)
                        {
                            Interlocked.Increment(ref s.Reparse);
                            continue;
                        }
                        var child = new DiskNode { Name = name, Parent = node, IsDir = true, Kind = ContentKind.Folder, Kinds = new long[KindCount] };
                        if (node.Children == null)
                        {
                            node.Children = new List<DiskNode>();
                        }
                        node.Children.Add(child);
                        dirs++;
                        Interlocked.Increment(ref s.Pending);
                        s.Stack.Push(new Work { Node = child, Path = Join(w.Path, name) });
                        s.Signal.Release();
                        continue;
                    }

                    var size = ((long)d.SizeHigh << 32) | d.SizeLow;
                    // Fichier OneDrive et assimilés : présent en surface, absent du disque.
                    if ((d.Attributes & (AttrOffline | AttrRecallOpen | AttrRecallAccess)) != 0)
                    {
                        Interlocked.Add(ref s.Cloud, size);
                        continue;
                    }

                    var kind = KindOf(name, d.Attributes);
                    node.Kinds[(int)kind] += size;
                    node.Size += size;
                    node.FileCount++;
                    files++;
                    bytes += size;
                    keep.Add(new DiskNode { Name = name, Parent = node, Size = size, FileCount = 1, Kind = kind });
                    if (keep.Count >= CompactAt)
                    {
                        Compact(keep, fold);
                    }
                }
                while (FindNextFileW(h, out d));
            }
            finally
            {
                FindClose(h);
            }

            Compact(keep, fold);
            if (fold.Count > 0)
            {
                var rest = new DiskNode
                {
                    Name = fold.Count + " petits fichiers", Parent = node, IsRest = true, Size = fold.Size, FileCount = fold.Count,
                    Kind = Biggest(fold.Kinds)
                };
                keep.Add(rest);
            }
            if (keep.Count > 0)
            {
                if (node.Children == null)
                {
                    node.Children = keep;
                }
                else
                {
                    node.Children.AddRange(keep);
                }
            }
            Interlocked.Add(ref s.Files, files);
            Interlocked.Add(ref s.Dirs, dirs);
            Interlocked.Add(ref s.Bytes, bytes);
        }

        private static void Compact(List<DiskNode> keep, Fold fold)
        {
            if (keep.Count <= KeepSmall)
            {
                return;
            }
            keep.Sort((a, b) => b.Size.CompareTo(a.Size));
            for (var i = keep.Count - 1; i >= KeepSmall; i--)
            {
                var n = keep[i];
                if (i < KeepMax && n.Size >= NotableSize)
                {
                    break;
                }
                fold.Size += n.Size;
                fold.Count++;
                fold.Kinds[(int)n.Kind] += n.Size;
                keep.RemoveAt(i);
            }
        }

        private static ContentKind Biggest(long[] kinds)
        {
            var best = ContentKind.Other;
            long max = 0;
            for (var i = 1; i < kinds.Length; i++)
            {
                if (kinds[i] > max)
                {
                    max = kinds[i];
                    best = (ContentKind)i;
                }
            }
            return best;
        }

        // Cumul de bas en haut sans récursion : un chemin \\?\ peut empiler des milliers de niveaux.
        private static void Finish(DiskNode root)
        {
            var order = new List<DiskNode> { root };
            for (var i = 0; i < order.Count; i++)
            {
                var c = order[i].Children;
                if (c == null)
                {
                    continue;
                }
                foreach (var x in c)
                {
                    if (x.IsDir)
                    {
                        order.Add(x);
                    }
                }
            }
            for (var i = order.Count - 1; i >= 0; i--)
            {
                var n = order[i];
                if (n.Children == null)
                {
                    continue;
                }
                foreach (var c in n.Children)
                {
                    if (!c.IsDir)
                    {
                        continue;
                    }
                    n.Size += c.Size;
                    n.FileCount += c.FileCount;
                    for (var k = 0; k < KindCount; k++)
                    {
                        n.Kinds[k] += c.Kinds[k];
                    }
                }
                n.Children.Sort((a, b) => b.Size.CompareTo(a.Size));
                n.Children.TrimExcess();
            }
        }

        /// <summary>Les plus gros fichiers d'un sous-arbre. Fiable grâce à la règle de rétention : un dossier garde toujours ses plus gros.</summary>
        public static List<DiskNode> TopFiles(DiskNode root, int count)
        {
            var heap = new SortedSet<DiskNode>(Comparer<DiskNode>.Create((a, b) =>
            {
                var c = a.Size.CompareTo(b.Size);
                return c != 0 ? c : System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(a).CompareTo(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(b));
            }));
            var stack = new Stack<DiskNode>();
            stack.Push(root);
            while (stack.Count > 0)
            {
                var n = stack.Pop();
                if (n.Children == null)
                {
                    continue;
                }
                foreach (var c in n.Children)
                {
                    if (c.IsDir)
                    {
                        stack.Push(c);
                        continue;
                    }
                    if (c.IsRest)
                    {
                        continue;
                    }
                    if (heap.Count < count)
                    {
                        heap.Add(c);
                    }
                    else if (c.Size > heap.Min.Size)
                    {
                        heap.Remove(heap.Min);
                        heap.Add(c);
                    }
                }
            }
            return heap.Reverse().ToList();
        }

        /// <summary>Retire un nœud de l'arbre et corrige les cumuls jusqu'à la racine.</summary>
        public static void Detach(DiskNode n)
        {
            var kinds = n.IsDir ? n.Kinds : null;
            for (var p = n.Parent; p != null; p = p.Parent)
            {
                p.Size -= n.Size;
                p.FileCount -= n.FileCount;
                if (kinds != null)
                {
                    for (var k = 0; k < KindCount; k++)
                    {
                        p.Kinds[k] -= kinds[k];
                    }
                }
                else
                {
                    p.Kinds[(int)n.Kind] -= n.Size;
                }
            }
            n.Parent?.Children?.Remove(n);
        }

        /// <summary>Parcours séquentiel de tous les fichiers. Sert aux doublons et à la recherche d'un fichier de test.</summary>
        public static unsafe void Walk(string root, Func<string, bool> skipDir, Action<FoundFile> onFile, Action<string> onDenied, CancellationToken ct)
        {
            var stack = new Stack<string>();
            stack.Push(root);
            while (stack.Count > 0 && !ct.IsCancellationRequested)
            {
                var dir = stack.Pop();
                var h = FindFirstFileExW(Long(dir) + (dir.EndsWith("\\", StringComparison.Ordinal) ? "*" : "\\*"), 1, out var d, 0, IntPtr.Zero, 2);
                if (h == new IntPtr(-1))
                {
                    var err = Marshal.GetLastWin32Error();
                    if (err == 5 || err == 32 || err == 1920)
                    {
                        onDenied?.Invoke(dir);
                    }
                    continue;
                }
                try
                {
                    do
                    {
                        var name = new string((char*)d.Name);
                        if (name == "." || name == "..")
                        {
                            continue;
                        }
                        var full = Join(dir, name);
                        if ((d.Attributes & AttrDir) != 0)
                        {
                            if ((d.Attributes & AttrReparse) != 0)
                            {
                                continue;
                            }
                            if (skipDir == null || !skipDir(full))
                            {
                                stack.Push(full);
                            }
                            continue;
                        }
                        if ((d.Attributes & (AttrOffline | AttrRecallOpen | AttrRecallAccess)) != 0)
                        {
                            continue;
                        }
                        onFile(new FoundFile
                        {
                            Path = full,
                            Size = ((long)d.SizeHigh << 32) | d.SizeLow,
                            Modified = DateTime.FromFileTimeUtc(((long)d.WriteHigh << 32) | d.WriteLow),
                            Attr = (FileAttributes)d.Attributes
                        });
                    }
                    while (!ct.IsCancellationRequested && FindNextFileW(h, out d));
                }
                finally
                {
                    FindClose(h);
                }
            }
        }

        private static string Join(string dir, string name) => dir.EndsWith("\\", StringComparison.Ordinal) ? dir + name : dir + "\\" + name;

        /// <summary>Préfixe \\?\ pour franchir la limite de 260 caractères.</summary>
        public static string Long(string path)
        {
            if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
            {
                return path;
            }
            if (path.StartsWith(@"\\", StringComparison.Ordinal))
            {
                return @"\\?\UNC\" + path.Substring(2);
            }
            return @"\\?\" + path;
        }

        // ---------- Corbeille ----------

        private const uint FO_DELETE = 3;
        private const ushort FOF_NOCONFIRMATION = 0x10, FOF_ALLOWUNDO = 0x40, FOF_NOERRORUI = 0x400, FOF_WANTNUKEWARNING = 0x4000;

        /// <summary>
        /// Refuse ce dont la mise à la Corbeille casserait la machine. Vaut garde-fou, pas politique de sécurité.
        /// </summary>
        public static string Forbidden(string path)
        {
            var p = (path ?? "").TrimEnd('\\');
            if (p.Length <= 2)
            {
                return "La racine d'un volume ne se supprime pas.";
            }
            var win = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\');
            if (Under(p, win))
            {
                return "Ce chemin est sous " + win + ".";
            }
            foreach (var sf in new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.UserProfile, Environment.SpecialFolder.CommonApplicationData })
            {
                var x = Environment.GetFolderPath(sf).TrimEnd('\\');
                if (x.Length > 0 && p.Equals(x, StringComparison.OrdinalIgnoreCase))
                {
                    return "Ce dossier est essentiel à Windows.";
                }
            }
            if (Path.GetPathRoot(p + "\\").Length >= p.Length)
            {
                return "La racine d'un volume ne se supprime pas.";
            }
            return null;
        }

        private static bool Under(string p, string dir)
            => p.Equals(dir, StringComparison.OrdinalIgnoreCase) || p.StartsWith(dir + "\\", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Envoie à la Corbeille. FOF_WANTNUKEWARNING : si Windows ne peut pas recycler (trop gros, clé USB),
        /// il demande avant de détruire au lieu de le faire en silence. Renvoie les chemins encore présents.
        /// </summary>
        public static Task<List<string>> Recycle(IList<string> paths, IntPtr owner)
        {
            var tcs = new TaskCompletionSource<List<string>>();
            var t = new Thread(() =>
            {
                try
                {
                    for (var i = 0; i < paths.Count; i += 200)
                    {
                        ShellDelete(paths.Skip(i).Take(200).ToList(), owner);
                    }
                    tcs.TrySetResult(paths.Where(p => File.Exists(p) || Directory.Exists(p)).ToList());
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            }) { IsBackground = true };
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
            return tcs.Task;
        }

        private static void ShellDelete(IList<string> from, IntPtr owner)
        {
            var list = string.Join("\0", from) + "\0\0";
            const ushort Flags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_NOERRORUI | FOF_WANTNUKEWARNING;
            // Empaquetage différent en 32 bits : shellapi.h force pack(1) sur x86.
            if (IntPtr.Size == 4)
            {
                var op = new ShFileOp32 { hwnd = owner, wFunc = FO_DELETE, pFrom = list, fFlags = Flags };
                SHFileOperationW32(ref op);
            }
            else
            {
                var op = new ShFileOp64 { hwnd = owner, wFunc = FO_DELETE, pFrom = list, fFlags = Flags };
                SHFileOperationW64(ref op);
            }
        }

        // ---------- Débit réel ----------

        /// <summary>
        /// Lecture séquentielle sans cache, sur un fichier existant ou un volume brut (admin). N'écrit rien.
        /// Limité à 1 Gio ou 5 s : au-delà la mesure n'apprend plus rien et gêne la machine.
        /// </summary>
        public static Task<double> ReadBench(string path, Action<double> onRate, CancellationToken ct) => Task.Run(() =>
        {
            const int Chunk = 1024 * 1024;
            const uint GENERIC_READ = 0x80000000, ShareAll = 7, OPEN_EXISTING = 3, NO_BUFFERING = 0x20000000, SEQUENTIAL = 0x08000000;
            using var h = CreateFileW(path.StartsWith(@"\\.\", StringComparison.Ordinal) ? path : Long(path), GENERIC_READ, ShareAll, IntPtr.Zero, OPEN_EXISTING, NO_BUFFERING | SEQUENTIAL, IntPtr.Zero);
            if (h.IsInvalid)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }
            var buf = VirtualAlloc(IntPtr.Zero, (UIntPtr)Chunk, 0x3000, 0x04);
            if (buf == IntPtr.Zero)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }
            try
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                long total = 0;
                while (total < 1L << 30 && sw.Elapsed.TotalSeconds < 5 && !ct.IsCancellationRequested)
                {
                    if (!ReadFile(h, buf, Chunk, out var read, IntPtr.Zero))
                    {
                        var err = Marshal.GetLastWin32Error();
                        if (err == 38)
                        {
                            break;
                        }
                        throw new Win32Exception(err);
                    }
                    if (read == 0)
                    {
                        break;
                    }
                    total += read;
                    onRate?.Invoke(total / Math.Max(.001, sw.Elapsed.TotalSeconds));
                }
                return total / Math.Max(.001, sw.Elapsed.TotalSeconds);
            }
            finally
            {
                VirtualFree(buf, UIntPtr.Zero, 0x8000);
            }
        }, ct);

        /// <summary>Trouve vite un gros fichier lisible par l'utilisateur courant. Null si rien en 3 s.</summary>
        public static Task<string> FindBenchTarget(string root, long min, CancellationToken ct) => Task.Run(() =>
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(3000);
            string hit = null;
            Walk(root, null, f =>
            {
                if (hit != null || f.Size < min)
                {
                    return;
                }
                try
                {
                    using var s = new FileStream(Long(f.Path), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    hit = f.Path;
                    cts.Cancel();
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
            }, null, cts.Token);
            return hit;
        }, ct);

        // ---------- P/Invoke ----------

        [StructLayout(LayoutKind.Sequential)]
        private unsafe struct FindData
        {
            public uint Attributes;
            public uint CreateLow, CreateHigh, AccessLow, AccessHigh, WriteLow, WriteHigh;
            public uint SizeHigh, SizeLow;
            public uint Reserved0, Reserved1;
            public fixed ushort Name[260];
            public fixed ushort Alternate[14];
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
        private static extern IntPtr FindFirstFileExW(string name, int level, out FindData data, int op, IntPtr filter, int flags);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool FindNextFileW(IntPtr h, out FindData data);

        [DllImport("kernel32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool FindClose(IntPtr h);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
        private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr sa, uint disp, uint flags, IntPtr template);

        [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ReadFile(SafeFileHandle h, IntPtr buffer, int count, out int read, IntPtr overlapped);

        [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
        private static extern IntPtr VirtualAlloc(IntPtr addr, UIntPtr size, uint type, uint protect);

        [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool VirtualFree(IntPtr addr, UIntPtr size, uint type);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct ShFileOp64
        {
            public IntPtr hwnd;
            public uint wFunc;
            [MarshalAs(UnmanagedType.LPWStr)] public string pFrom;
            [MarshalAs(UnmanagedType.LPWStr)] public string pTo;
            public ushort fFlags;
            public int fAnyOperationsAborted;
            public IntPtr hNameMappings;
            [MarshalAs(UnmanagedType.LPWStr)] public string lpszProgressTitle;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode, Pack = 1)]
        private struct ShFileOp32
        {
            public IntPtr hwnd;
            public uint wFunc;
            [MarshalAs(UnmanagedType.LPWStr)] public string pFrom;
            [MarshalAs(UnmanagedType.LPWStr)] public string pTo;
            public ushort fFlags;
            public int fAnyOperationsAborted;
            public IntPtr hNameMappings;
            [MarshalAs(UnmanagedType.LPWStr)] public string lpszProgressTitle;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHFileOperationW")]
        private static extern int SHFileOperationW64(ref ShFileOp64 op);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHFileOperationW")]
        private static extern int SHFileOperationW32(ref ShFileOp32 op);
    }
}
