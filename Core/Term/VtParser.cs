using System.Text;

namespace Vigie.Core.Term
{
    /// <summary>Ce que le flux d'un terminal peut demander. Tout ce qui n'y figure pas est ignoré, par construction.</summary>
    public interface IVtHandler
    {
        void Print(int codePoint);
        void Control(char c);
        void Escape(char final, char intermediate);
        void Csi(char final, char prefix, char intermediate, int[] args, int count);
        void Osc(int code, string text);
    }

    /// <summary>
    /// Machine à états du flux VT, d'après le modèle de Paul Williams. Sans état graphique ni WPF.
    /// Longueurs plafonnées : le flux vient de l'invité, il n'est pas digne de confiance.
    /// </summary>
    public sealed class VtParser
    {
        public const int MaxArgs = 16, MaxOsc = 4096, MaxArgValue = 65535;

        private enum State { Ground, Escape, Intermediate, Csi, CsiIgnore, Osc, OscEscape, Dcs, DcsEscape }

        private readonly IVtHandler _h;
        private readonly int[] _args = new int[MaxArgs];
        private readonly StringBuilder _osc = new StringBuilder();
        private State _state;
        private int _count, _current, _high;
        private bool _hasDigit;
        private char _prefix, _intermediate;

        public VtParser(IVtHandler handler) { _h = handler; }

        public void Feed(char[] text, int length)
        {
            for (var i = 0; i < length; i++)
            {
                Step(text[i]);
            }
        }

        public void Feed(string text)
        {
            foreach (var c in text)
            {
                Step(c);
            }
        }

        private void Step(char c)
        {
            // CAN et SUB annulent toute séquence. ESC en relance une, sauf dans OSC et DCS où il peut clore.
            if (c == '\x18' || c == '\x1A')
            {
                _state = State.Ground;
                return;
            }
            if (c == '\x1B' && _state != State.Osc && _state != State.Dcs)
            {
                Begin(State.Escape);
                return;
            }

            switch (_state)
            {
                case State.Ground:
                    Ground(c);
                    break;
                case State.Escape:
                    AfterEscape(c);
                    break;
                case State.Intermediate:
                    if (c >= 0x20 && c <= 0x2F)
                    {
                        _intermediate = c;
                    }
                    else if (c >= 0x30 && c <= 0x7E)
                    {
                        _h.Escape(c, _intermediate);
                        _state = State.Ground;
                    }
                    else if (c < 0x20)
                    {
                        _h.Control(c);
                    }
                    break;
                case State.Csi:
                    InCsi(c);
                    break;
                case State.CsiIgnore:
                    if (c >= 0x40 && c <= 0x7E)
                    {
                        _state = State.Ground;
                    }
                    else if (c < 0x20)
                    {
                        _h.Control(c);
                    }
                    break;
                case State.Osc:
                    if (c == '\x07')
                    {
                        EndOsc();
                    }
                    else if (c == '\x1B')
                    {
                        _state = State.OscEscape;
                    }
                    else if (_osc.Length < MaxOsc)
                    {
                        _osc.Append(c);
                    }
                    break;
                case State.OscEscape:
                    // ESC \ termine la chaîne ; tout autre caractère après ESC ouvre une nouvelle séquence.
                    EndOsc();
                    if (c != '\\')
                    {
                        Begin(State.Escape);
                        AfterEscape(c);
                    }
                    break;
                case State.Dcs:
                    if (c == '\x1B')
                    {
                        _state = State.DcsEscape;
                    }
                    break;
                case State.DcsEscape:
                    _state = State.Ground;
                    if (c != '\\')
                    {
                        Begin(State.Escape);
                        AfterEscape(c);
                    }
                    break;
            }
        }

        private void Ground(char c)
        {
            if (char.IsHighSurrogate(c))
            {
                _high = c;
                return;
            }
            if (char.IsLowSurrogate(c))
            {
                if (_high != 0)
                {
                    _h.Print(char.ConvertToUtf32((char)_high, c));
                }
                _high = 0;
                return;
            }
            _high = 0;
            if (c < 0x20)
            {
                _h.Control(c);
            }
            // DEL et C1 n'impriment rien. Dans un flux UTF-8, U+009B n'a pas à faire office de CSI.
            else if (c < 0x7F || c >= 0xA0)
            {
                _h.Print(c);
            }
        }

        private void Begin(State s)
        {
            _state = s;
            _count = _current = 0;
            _hasDigit = false;
            _prefix = _intermediate = '\0';
            _osc.Clear();
        }

        private void AfterEscape(char c)
        {
            switch (c)
            {
                case '[':
                    Begin(State.Csi);
                    return;
                case ']':
                    Begin(State.Osc);
                    return;
                // DCS, SOS, PM, APC : ignorés jusqu'à la fin de chaîne. Rien n'y est interprété.
                case 'P': case 'X': case '^': case '_':
                    Begin(State.Dcs);
                    return;
            }
            if (c >= 0x20 && c <= 0x2F)
            {
                _intermediate = c;
                _state = State.Intermediate;
            }
            else if (c >= 0x30 && c <= 0x7E)
            {
                _h.Escape(c, '\0');
                _state = State.Ground;
            }
            else if (c < 0x20)
            {
                _h.Control(c);
            }
            else
            {
                _state = State.Ground;
            }
        }

        private void InCsi(char c)
        {
            if (c >= '0' && c <= '9')
            {
                if (_current < MaxArgValue)
                {
                    _current = _current * 10 + (c - '0');
                }
                _hasDigit = true;
            }
            // Le deux-points sépare les sous-paramètres (38:2::r:g:b) ; on les traite comme des paramètres.
            else if (c == ';' || c == ':')
            {
                PushArg();
            }
            else if (c >= '<' && c <= '?')
            {
                if (_count == 0 && !_hasDigit && _prefix == '\0')
                {
                    _prefix = c;
                }
                else
                {
                    _state = State.CsiIgnore;
                }
            }
            else if (c >= 0x20 && c <= 0x2F)
            {
                _intermediate = c;
            }
            else if (c >= 0x40 && c <= 0x7E)
            {
                if (_hasDigit || _count > 0)
                {
                    PushArg();
                }
                _h.Csi(c, _prefix, _intermediate, _args, _count);
                _state = State.Ground;
            }
            else if (c < 0x20)
            {
                _h.Control(c);
            }
        }

        private void PushArg()
        {
            if (_count < MaxArgs)
            {
                _args[_count++] = _current > MaxArgValue ? MaxArgValue : _current;
            }
            _current = 0;
            _hasDigit = false;
        }

        private void EndOsc()
        {
            _state = State.Ground;
            var s = _osc.ToString();
            var semi = s.IndexOf(';');
            if (semi > 0 && semi <= 5 && int.TryParse(s.Substring(0, semi), out var code))
            {
                _h.Osc(code, s.Substring(semi + 1));
            }
        }
    }
}
