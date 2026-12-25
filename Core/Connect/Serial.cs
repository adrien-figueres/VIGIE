using System;
using System.Globalization;
using System.IO.Ports;
using System.Text.RegularExpressions;

namespace Vigie.Core.Connect
{
    /// <summary>Port COM vu comme un terminal : routeur, automate, carte embarquée. La liaison est locale, rien ne sort sur le réseau.</summary>
    public sealed class SerialTransport : StreamTransport
    {
        private static readonly Regex PortRx = new Regex(@"^COM[0-9]{1,3}\z", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private readonly SerialPort _port;
        private readonly bool _echo;
        private readonly byte[] _enter;

        private SerialTransport(SerialPort port, bool echo, string newline)
        {
            _port = port;
            _echo = echo;
            _enter = newline == "crlf" ? new byte[] { 13, 10 } : newline == "lf" ? new byte[] { 10 } : new byte[] { 13 };
        }

        public static bool IsPortName(string s) => s != null && PortRx.IsMatch(s);

        public static SerialTransport Open(ConnEntry e)
        {
            var name = e.Opt("com").Trim().ToUpperInvariant();
            if (!IsPortName(name))
            {
                throw new ArgumentException("Port série refusé : COM1, COM3…");
            }
            if (!int.TryParse(e.Opt("baud", "115200"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var baud) || baud < 50 || baud > 4000000)
            {
                throw new ArgumentException("Débit refusé.");
            }

            var port = new SerialPort(name, baud)
            {
                DataBits = e.Opt("databits", "8") == "7" ? 7 : 8,
                Parity = Parity(e.Opt("parity", "none")),
                StopBits = e.Opt("stopbits", "1") == "2" ? StopBits.Two : e.Opt("stopbits", "1") == "1.5" ? StopBits.OnePointFive : StopBits.One,
                Handshake = e.Opt("flow", "none") == "xonxoff" ? Handshake.XOnXOff : e.Opt("flow", "none") == "rtscts" ? Handshake.RequestToSend : Handshake.None,
                ReadTimeout = SerialPort.InfiniteTimeout,
                WriteTimeout = 5000,
            };
            try
            {
                port.Open();
                port.DtrEnable = true;
                var t = new SerialTransport(port, e.Flag("localecho"), e.Opt("newline", "cr"));
                t.Run(port.BaseStream, "série");
                return t;
            }
            catch
            {
                port.Dispose();
                throw;
            }
        }

        private static Parity Parity(string p)
        {
            switch (p)
            {
                case "even": return System.IO.Ports.Parity.Even;
                case "odd": return System.IO.Ports.Parity.Odd;
                case "mark": return System.IO.Ports.Parity.Mark;
                case "space": return System.IO.Ports.Parity.Space;
                default: return System.IO.Ports.Parity.None;
            }
        }

        protected override byte[] Encode(byte[] data)
        {
            if (_echo)
            {
                var shown = MapEnter(data, new byte[] { 13, 10 });
                Emit(shown, shown.Length);
            }
            return MapEnter(data, _enter);
        }

        protected override void Received(byte[] data, int length) => Emit(data, length);

        protected override void Close() => _port.Dispose();
    }
}
