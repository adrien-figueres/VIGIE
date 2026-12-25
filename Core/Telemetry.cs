using System;
using System.Diagnostics;
using System.Linq;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;

namespace Vigie.Core
{
    /// <summary>Pouls de la machine, échantillonné chaque seconde hors du fil UI. Uniquement des API natives légères.</summary>
    public static class Telemetry
    {
        public const int HistoryLength = 90;

        public static double Cpu { get; private set; }
        public static double Ram { get; private set; }
        public static long RamUsed { get; private set; }
        public static long RamTotal { get; private set; }
        public static double NetDown { get; private set; }
        public static double NetUp { get; private set; }
        public static int Processes { get; private set; }
        public static TimeSpan Uptime => TimeSpan.FromMilliseconds(GetTickCount64());

        public static readonly double[] CpuHistory = new double[HistoryLength];
        public static readonly double[] RamHistory = new double[HistoryLength];
        public static readonly double[] NetHistory = new double[HistoryLength];

        /// <summary>Levé sur le fil UI après chaque échantillon.</summary>
        public static event Action Tick;

        private static Timer _timer;
        private static long _idle, _kernel, _user;
        private static long _rx, _tx;
        private static int _tick;

        public static void Start()
        {
            _timer = new Timer(_ => Sample(), null, 0, 1000);
        }

        private static void Sample()
        {
            try
            {
                SampleCpu();
                SampleRam();
                SampleNet();
                if (_tick++ % 5 == 0)
                {
                    var all = Process.GetProcesses();
                    Processes = all.Length;
                    foreach (var p in all)
                    {
                        p.Dispose();
                    }
                }

                Push(CpuHistory, Cpu);
                Push(RamHistory, Ram);
                Push(NetHistory, NetDown + NetUp);

                Application.Current?.Dispatcher.BeginInvoke(new Action(() => Tick?.Invoke()));
            }
            catch { }
        }

        private static void Push(double[] h, double v)
        {
            Array.Copy(h, 1, h, 0, h.Length - 1);
            h[h.Length - 1] = v;
        }

        private static void SampleCpu()
        {
            if (!GetSystemTimes(out var idle, out var kernel, out var user))
            {
                return;
            }
            var i = idle - _idle;
            var k = kernel - _kernel;
            var u = user - _user;
            _idle = idle;
            _kernel = kernel;
            _user = user;
            var total = k + u;
            if (total > 0)
            {
                Cpu = Math.Max(0, Math.Min(1, (double)(total - i) / total));
            }
        }

        private static void SampleRam()
        {
            var m = new MemoryStatusEx { dwLength = (uint)Marshal.SizeOf(typeof(MemoryStatusEx)) };
            if (!GlobalMemoryStatusEx(ref m))
            {
                return;
            }
            RamTotal = (long)m.ullTotalPhys;
            RamUsed = (long)(m.ullTotalPhys - m.ullAvailPhys);
            Ram = RamTotal > 0 ? (double)RamUsed / RamTotal : 0;
        }

        private static void SampleNet()
        {
            long rx = 0, tx = 0;
            foreach (var n in NetworkInterface.GetAllNetworkInterfaces()
                         .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback))
            {
                var s = n.GetIPv4Statistics();
                rx += s.BytesReceived;
                tx += s.BytesSent;
            }
            if (_rx > 0)
            {
                NetDown = Math.Max(0, rx - _rx);
                NetUp = Math.Max(0, tx - _tx);
            }
            _rx = rx;
            _tx = tx;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MemoryStatusEx
        {
            public uint dwLength, dwMemoryLoad;
            public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
        }

        [DllImport("kernel32.dll")] private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
        [DllImport("kernel32.dll")] private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx m);
        [DllImport("kernel32.dll")] private static extern ulong GetTickCount64();
    }
}
