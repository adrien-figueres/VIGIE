using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;
using Vigie.Core.Connect;

namespace Vigie.Core.Term
{
    /// <summary>
    /// Processus console dans une pseudo-console Windows (ConPTY, Windows 10 1809+).
    /// Lecture et écriture ont chacune leur fil : la documentation Microsoft prévient qu'un seul fil peut bloquer
    /// dès qu'un tampon est plein. La fermeture suit un ordre imposé, voir <see cref="Dispose"/>.
    /// </summary>
    public sealed class ConPty : ITermTransport
    {
        private const uint ExtendedStartupInfoPresent = 0x00080000, CreateUnicodeEnvironment = 0x00000400, CreateSuspended = 0x00000004;
        private const int UseStdHandles = 0x100;
        private static readonly IntPtr AttributePseudoConsole = new IntPtr(0x20016);
        private const int JobExtendedLimit = 9;
        private const uint KillOnJobClose = 0x2000;
        private const uint Infinite = 0xFFFFFFFF;

        private static int _active;

        /// <summary>Terminaux vivants. Une relance élevée de Vigie les tuerait : <see cref="Elevation"/> le vérifie.</summary>
        public static int Active => Volatile.Read(ref _active);

        public static bool Supported { get; } = Probe();

        private readonly BlockingCollection<byte[]> _writes = new BlockingCollection<byte[]>(256);
        private IntPtr _console, _process, _job;
        private SafeFileHandle _toConsole, _fromConsole;
        private Thread _reader, _writer, _waiter;
        private int _closed;

        /// <summary>Appelé sur le fil de lecture. Le tampon est réutilisé : le consommer avant de rendre la main.</summary>
        public event Action<byte[], int> Output;
        public event Action Exited;

        /// <summary>Identifiant du processus lancé, 0 avant le démarrage : sert à suivre ses connexions réseau.</summary>
        public int ProcessId { get; private set; }

        /// <param name="exe">Chemin absolu : jamais de recherche, qui commencerait à côté de Vigie.</param>
        /// <param name="args">Arguments déjà échappés, sans le nom de l'exécutable.</param>
        /// <param name="env">Variables ajoutées à celles de Vigie, ou qui les remplacent. Null : l'environnement de Vigie tel quel.</param>
        public void Start(string exe, string args, int cols, int rows, string cwd = null, IDictionary<string, string> env = null)
        {
            if (!Path.IsPathRooted(exe))
            {
                throw new ArgumentException("Chemin absolu requis.", nameof(exe));
            }
            if (!CreatePipe(out var childIn, out _toConsole, IntPtr.Zero, 0))
            {
                throw new Win32Exception();
            }
            if (!CreatePipe(out _fromConsole, out var childOut, IntPtr.Zero, 0))
            {
                childIn.Dispose();
                throw new Win32Exception();
            }

            var attrs = IntPtr.Zero;
            var block = IntPtr.Zero;
            try
            {
                var hr = CreatePseudoConsole(new Coord(cols, rows), childIn, childOut, 0, out _console);
                if (hr != 0)
                {
                    throw new Win32Exception(hr);
                }
                attrs = AttributeList(_console);

                var si = new StartupInfoEx { Attributes = attrs };
                si.Info.Size = Marshal.SizeOf<StartupInfoEx>();
                // Sans ceci, un parent aux sorties redirigées les ferait hériter à l'enfant, qui contournerait la pseudo-console.
                si.Info.Flags = UseStdHandles;

                var line = "\"" + exe + "\" " + args;
                if (env != null)
                {
                    block = Marshal.StringToHGlobalUni(EnvironmentBlock(env));
                }
                if (!CreateProcess(exe, line, IntPtr.Zero, IntPtr.Zero, false,
                        ExtendedStartupInfoPresent | CreateUnicodeEnvironment | CreateSuspended,
                        block, cwd, ref si, out var pi))
                {
                    throw new Win32Exception();
                }

                _process = pi.Process;
                ProcessId = pi.ProcessId;
                _job = KillWithVigie(pi.Process);
                ResumeThread(pi.Thread);
                CloseHandle(pi.Thread);
            }
            catch
            {
                Release(attrs);
                if (block != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(block);
                }
                childIn.Dispose();
                childOut.Dispose();
                Dispose();
                throw;
            }
            Release(attrs);
            if (block != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(block);
            }
            // Les extrémités enfant appartiennent désormais à la pseudo-console : les garder empêcherait la fin de flux.
            childIn.Dispose();
            childOut.Dispose();

            Interlocked.Increment(ref _active);
            _reader = Run(ReadLoop, "pty-lecture");
            _writer = Run(WriteLoop, "pty-écriture");
            _waiter = Run(WaitLoop, "pty-attente");
        }

        /// <summary>Ne bloque jamais le fil appelant, même sur un collage très long.</summary>
        public void Write(byte[] data)
        {
            if (Volatile.Read(ref _closed) != 0 || data == null || data.Length == 0)
            {
                return;
            }
            try
            {
                _writes.Add(data);
            }
            catch (InvalidOperationException) { }
        }

        public void Resize(int cols, int rows)
        {
            if (Volatile.Read(ref _closed) == 0 && _console != IntPtr.Zero)
            {
                ResizePseudoConsole(_console, new Coord(cols, rows));
            }
        }

        /// <summary>
        /// Ferme la session sans bloquer l'appelant. ClosePseudoConsole attend que sa dernière sortie soit lue :
        /// il tourne donc sur son propre fil pendant que la lecture continue, et le tube de sortie ne se ferme qu'après.
        /// </summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0)
            {
                return;
            }
            if (_reader != null)
            {
                Interlocked.Decrement(ref _active);
            }
            Run(() =>
            {
                _writes.CompleteAdding();
                if (_console != IntPtr.Zero)
                {
                    ClosePseudoConsole(_console);
                }
                _console = IntPtr.Zero;
                _reader?.Join(2000);
                _toConsole?.Dispose();
                _fromConsole?.Dispose();
                // Fermer le Job termine ce qui resterait de l'arborescence du processus.
                if (_job != IntPtr.Zero)
                {
                    CloseHandle(_job);
                }
                if (_process != IntPtr.Zero)
                {
                    CloseHandle(_process);
                }
                _job = _process = IntPtr.Zero;
            }, "pty-fermeture");
        }

        private void ReadLoop()
        {
            var buf = new byte[1 << 14];
            try
            {
                using var f = new FileStream(_fromConsole, FileAccess.Read, 1, false);
                int n;
                while ((n = f.Read(buf, 0, buf.Length)) > 0)
                {
                    Output?.Invoke(buf, n);
                }
            }
            // Un fil d'arrière-plan qui lève ferait tomber Vigie entier.
            catch (Exception ex) when (ex is IOException || ex is ObjectDisposedException || ex is InvalidOperationException) { }
            catch (Exception ex)
            {
                Journal.Note("Terminal : lecture interrompue", ex.ToString(), JournalLevel.Error);
            }
        }

        private void WriteLoop()
        {
            try
            {
                using var f = new FileStream(_toConsole, FileAccess.Write, 1, false);
                foreach (var data in _writes.GetConsumingEnumerable())
                {
                    f.Write(data, 0, data.Length);
                    f.Flush();
                }
            }
            catch (Exception ex) when (ex is IOException || ex is ObjectDisposedException || ex is InvalidOperationException) { }
            catch (Exception ex)
            {
                Journal.Note("Terminal : écriture interrompue", ex.ToString(), JournalLevel.Error);
            }
        }

        private void WaitLoop()
        {
            WaitForSingleObject(_process, Infinite);
            try
            {
                Exited?.Invoke();
            }
            catch (Exception ex)
            {
                Journal.Note("Terminal : fin de session", ex.ToString(), JournalLevel.Error);
            }
        }

        private static Thread Run(ThreadStart body, string name)
        {
            var t = new Thread(body) { IsBackground = true, Name = name };
            t.Start();
            return t;
        }

        /// <summary>
        /// Bloc d'environnement Unicode : celui de Vigie, complété ou remplacé par <paramref name="extra"/>.
        /// Windows attend les noms triés sans distinction de casse, chaque « nom=valeur » terminé par un nul, et un nul final.
        /// </summary>
        internal static string EnvironmentBlock(IDictionary<string, string> extra)
        {
            var all = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (DictionaryEntry e in Environment.GetEnvironmentVariables())
            {
                all[(string)e.Key] = (string)e.Value;
            }
            foreach (var kv in extra)
            {
                // Un nom avec « = » ou un nul couperait le bloc et glisserait une autre variable.
                if (string.IsNullOrEmpty(kv.Key) || kv.Key.IndexOf('=') >= 0 || kv.Key.IndexOf('\0') >= 0 || (kv.Value ?? "").IndexOf('\0') >= 0)
                {
                    throw new ArgumentException("Variable d'environnement refusée.", nameof(extra));
                }
                if (kv.Value == null)
                {
                    all.Remove(kv.Key);
                }
                else
                {
                    all[kv.Key] = kv.Value;
                }
            }
            var sb = new System.Text.StringBuilder();
            foreach (var kv in all)
            {
                sb.Append(kv.Key).Append('=').Append(kv.Value).Append('\0');
            }
            if (all.Count == 0)
            {
                sb.Append('\0');
            }
            return sb.Append('\0').ToString();
        }

        private static IntPtr AttributeList(IntPtr console)
        {
            var size = IntPtr.Zero;
            InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
            var list = Marshal.AllocHGlobal(size);
            if (!InitializeProcThreadAttributeList(list, 1, 0, ref size))
            {
                Marshal.FreeHGlobal(list);
                throw new Win32Exception();
            }
            if (!UpdateProcThreadAttribute(list, 0, AttributePseudoConsole, console, (IntPtr)IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
            {
                var error = Marshal.GetLastWin32Error();
                Release(list);
                throw new Win32Exception(error);
            }
            return list;
        }

        private static void Release(IntPtr list)
        {
            if (list == IntPtr.Zero)
            {
                return;
            }
            DeleteProcThreadAttributeList(list);
            Marshal.FreeHGlobal(list);
        }

        /// <summary>Job « tué à la fermeture » : si Vigie disparaît, même brutalement, aucun processus ne reste orphelin.</summary>
        private static IntPtr KillWithVigie(IntPtr process)
        {
            var job = CreateJobObject(IntPtr.Zero, null);
            if (job == IntPtr.Zero)
            {
                return IntPtr.Zero;
            }
            var info = new JobExtendedLimitInformation();
            info.Basic.LimitFlags = KillOnJobClose;
            if (SetInformationJobObject(job, JobExtendedLimit, ref info, Marshal.SizeOf<JobExtendedLimitInformation>())
                && AssignProcessToJobObject(job, process))
            {
                return job;
            }
            CloseHandle(job);
            return IntPtr.Zero;
        }

        private static bool Probe()
        {
            var k = GetModuleHandle("kernel32.dll");
            return k != IntPtr.Zero && GetProcAddress(k, "CreatePseudoConsole") != IntPtr.Zero;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Coord
        {
            public short X, Y;
            public Coord(int x, int y)
            {
                X = (short)x;
                Y = (short)y;
            }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct StartupInfo
        {
            public int Size;
            public string Reserved, Desktop, Title;
            public int X, Y, XSize, YSize, XCount, YCount, Fill, Flags;
            public short ShowWindow, Reserved2;
            public IntPtr Reserved3, StdIn, StdOut, StdErr;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct StartupInfoEx
        {
            public StartupInfo Info;
            public IntPtr Attributes;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessInformation
        {
            public IntPtr Process, Thread;
            public int ProcessId, ThreadId;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JobBasicLimitInformation
        {
            public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass, SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IoCounters
        {
            public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JobExtendedLimitInformation
        {
            public JobBasicLimitInformation Basic;
            public IoCounters Io;
            public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CreatePipe(out SafeFileHandle read, out SafeFileHandle write, IntPtr attributes, int size);
        [DllImport("kernel32.dll")]
        private static extern int CreatePseudoConsole(Coord size, SafeFileHandle input, SafeFileHandle output, uint flags, out IntPtr console);
        [DllImport("kernel32.dll")]
        private static extern int ResizePseudoConsole(IntPtr console, Coord size);
        [DllImport("kernel32.dll")]
        private static extern void ClosePseudoConsole(IntPtr console);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref IntPtr size);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, IntPtr attribute, IntPtr value, IntPtr size, IntPtr previous, IntPtr returned);
        [DllImport("kernel32.dll")]
        private static extern void DeleteProcThreadAttributeList(IntPtr list);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateProcessW")]
        private static extern bool CreateProcess(string application, string commandLine, IntPtr processAttributes, IntPtr threadAttributes, bool inherit,
            uint flags, IntPtr environment, string directory, ref StartupInfoEx startup, out ProcessInformation info);
        [DllImport("kernel32.dll")]
        private static extern uint ResumeThread(IntPtr thread);
        [DllImport("kernel32.dll")]
        private static extern uint WaitForSingleObject(IntPtr handle, uint ms);
        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr handle);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "CreateJobObjectW")]
        private static extern IntPtr CreateJobObject(IntPtr attributes, string name);
        [DllImport("kernel32.dll")]
        private static extern bool SetInformationJobObject(IntPtr job, int kind, ref JobExtendedLimitInformation info, int size);
        [DllImport("kernel32.dll")]
        private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetModuleHandleW")]
        private static extern IntPtr GetModuleHandle(string name);
        [DllImport("kernel32.dll", CharSet = CharSet.Ansi)]
        private static extern IntPtr GetProcAddress(IntPtr module, string name);
    }
}
