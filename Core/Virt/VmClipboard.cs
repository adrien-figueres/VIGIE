using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Vigie.Core.Virt
{
    /// <summary>Disposition du clavier de l'invité. Une image cloud reste en QWERTY US tant qu'on ne l'a pas changée.</summary>
    public enum GuestKeyboard { Host, UsQwerty }

    /// <summary>État de la session améliorée d'une VM, lu sur Hyper-V.</summary>
    public enum EnhancedState { Unknown, HostOff, Available, NotReady, Unsupported }

    /// <summary>
    /// Presse-papiers entre l'hôte et une VM.
    /// Console de base : le texte est tapé touche par touche par WMI (Msvm_Keyboard), donc hôte vers VM seulement, mais avec n'importe
    /// quel invité, même sans pilotes ni session ouverte. Session améliorée : le presse-papiers RDP circule dans les deux sens.
    /// </summary>
    public static class VmClipboard
    {
        /// <summary>Au-delà, la frappe durerait plusieurs minutes : un fichier passe mieux par le réseau.</summary>
        public const int MaxChars = 20000;

        private const string Ns = @"root\virtualization\v2";
        private const int Chunk = 96; // octets par appel, coupé entre deux touches seulement

        // ---------- Session améliorée ----------

        /// <summary>Lit l'état de la VM et de l'hôte. WMI direct : le Guid ne laisse rien injecter dans la requête.</summary>
        public static Task<EnhancedState> Enhanced(Guid vm) => Task.Run(() =>
        {
            try
            {
                var scope = new ManagementScope(Ns);
                using (var hs = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT EnhancedSessionModeEnabled FROM Msvm_VirtualSystemManagementServiceSettingData")))
                {
                    foreach (ManagementObject o in hs.Get())
                    {
                        using (o)
                        {
                            if (o["EnhancedSessionModeEnabled"] is bool on && !on)
                            {
                                return EnhancedState.HostOff;
                            }
                        }
                    }
                }
                using (var s = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT EnhancedSessionModeState FROM Msvm_ComputerSystem WHERE Name='" + vm + "'")))
                {
                    foreach (ManagementObject o in s.Get())
                    {
                        using (o)
                        {
                            switch (Convert.ToInt32(o["EnhancedSessionModeState"] ?? 0))
                            {
                                case 2: return EnhancedState.Available;
                                case 6: return EnhancedState.NotReady;
                                default: return EnhancedState.Unsupported;
                            }
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is ManagementException || ex is COMException || ex is UnauthorizedAccessException)
            {
                Journal.Note("Session améliorée : lecture impossible", ex.ToString(), JournalLevel.Warning);
            }
            return EnhancedState.Unknown;
        });

        public static async Task<bool> EnableOnHost()
        {
            var r = await HyperV.Ps("Set-VMHost -EnableEnhancedSessionMode $true");
            Journal.Note("Session améliorée activée sur l'hôte", r.Out + r.Err, r.Ok ? JournalLevel.Success : JournalLevel.Error);
            return r.Ok;
        }

        // ---------- Frappe du texte ----------

        [DllImport("user32.dll")] private static extern IntPtr GetKeyboardLayout(uint thread);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern short VkKeyScanExW(char ch, IntPtr hkl);
        [DllImport("user32.dll")] private static extern uint MapVirtualKeyExW(uint code, uint type, IntPtr hkl);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int ToUnicodeEx(uint vk, uint sc, byte[] state, StringBuilder buf, int size, uint flags, IntPtr hkl);

        private const byte Shift = 0x2A, Ctrl = 0x1D, Alt = 0x38, Enter = 0x1C, Tab = 0x0F, Space = 0x39;

        /// <summary>Marques combinantes vers la touche morte qui les produit.</summary>
        private static readonly Dictionary<char, char> DeadOf = new Dictionary<char, char>
        {
            ['\u0300'] = '`', ['\u0301'] = '\u00B4', ['\u0302'] = '^', ['\u0303'] = '~', ['\u0308'] = '\u00A8',
        };

        /// <summary>Résultat de la conversion : touches par caractère et caractères qu'aucune touche ne produit.</summary>
        public sealed class Keys
        {
            public readonly List<byte[]> Strokes = new List<byte[]>();
            public int Skipped;
            public int Bytes => Strokes.Sum(s => s.Length);
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetKeyboardLayoutNameW(StringBuilder klid);

        /// <summary>Dispositions Windows courantes et leur nom XKB, celui que cloud-init et localectl comprennent.</summary>
        private static readonly Dictionary<string, string> Xkb = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["0000040C"] = "fr", ["0000080C"] = "be", ["0000100C"] = "ch", ["00001009"] = "ca", ["00000407"] = "de", ["00000807"] = "ch",
            ["00000409"] = "us", ["00000809"] = "gb", ["0000040A"] = "es", ["00000410"] = "it", ["00000816"] = "pt", ["00000413"] = "nl",
        };

        /// <summary>Nom XKB de la disposition active de cet ordinateur (« fr »), ou null si elle n'a pas d'équivalent connu.</summary>
        public static string HostXkb()
        {
            var b = new StringBuilder(9);
            return GetKeyboardLayoutNameW(b) && Xkb.TryGetValue(b.ToString(), out var x) ? x : null;
        }

        /// <summary>
        /// Lettres de la rangée du haut de la disposition de l'hôte (AZERTY, QWERTZ…), pour nommer le choix.
        /// </summary>
        public static string HostName(IntPtr hkl = default)
        {
            if (hkl == IntPtr.Zero)
            {
                hkl = GetKeyboardLayout(0);
            }
            var b = new StringBuilder(6);
            for (uint sc = 0x10; sc <= 0x15; sc++)
            {
                var c = (char)(MapVirtualKeyExW(MapVirtualKeyExW(sc, 1, hkl), 2, hkl) & 0xFFFF);
                if (!char.IsLetter(c))
                {
                    return "clavier de ce PC";
                }
                b.Append(char.ToUpperInvariant(c));
            }
            return b.ToString();
        }

        /// <summary>
        /// Traduit le texte en codes de touches : les codes désignent des positions physiques, que l'invité lit avec sa propre
        /// disposition. Il faut donc celle de l'invité, sinon un « q » tapé pour une VM en QWERTY y devient un « a ».
        /// </summary>
        public static Keys Translate(string text, GuestKeyboard guest, IntPtr hkl = default)
        {
            if (hkl == IntPtr.Zero)
            {
                hkl = GetKeyboardLayout(0);
            }
            if (guest == GuestKeyboard.UsQwerty)
            {
                hkl = UsLayout;
            }
            var keys = new Keys();
            text = (text ?? "").Replace("\r\n", "\n").Replace('\r', '\n');
            foreach (var ch in text)
            {
                if (ch == '\n')
                {
                    keys.Strokes.Add(Tap(Enter, 0));
                    continue;
                }
                if (ch == '\t')
                {
                    keys.Strokes.Add(Tap(Tab, 0));
                    continue;
                }
                var k = Key(ch, hkl);
                if (k != null)
                {
                    keys.Strokes.Add(k);
                    continue;
                }
                // Lettre accentuée absente du clavier (ê, ë en AZERTY) : touche morte puis lettre de base.
                var d = ch.ToString().Normalize(NormalizationForm.FormD);
                if (d.Length == 2 && DeadOf.TryGetValue(d[1], out var mark) && Press(mark, hkl, out var dead) && dead.Dead && Key(d[0], hkl) is byte[] b)
                {
                    keys.Strokes.Add(Tap(dead.Sc, dead.Mods).Concat(b).ToArray());
                    continue;
                }
                if (!char.IsControl(ch))
                {
                    keys.Skipped++;
                }
            }
            return keys;
        }

        private struct KeyPress
        {
            public byte Sc;
            public int Mods;
            public bool Dead;
        }

        /// <summary>Repère de la table intégrée : aucune disposition n'est chargée dans Windows, ce qui l'ajouterait à la barre des langues.</summary>
        private static readonly IntPtr UsLayout = new IntPtr(-1);

        private const string UsRows = "1234567890-=\0\0qwertyuiop[]\0\0asdfghjkl;'`\0\\zxcvbnm,./";
        private const string UsShift = "!@#$%^&*()_+\0\0QWERTYUIOP{}\0\0ASDFGHJKL:\"~\0|ZXCVBNM<>?";

        /// <summary>QWERTY US : codes 0x02 à 0x35, sans touche morte ni AltGr.</summary>
        private static bool PressUs(char ch, out KeyPress k)
        {
            k = default;
            if (ch == ' ')
            {
                k.Sc = Space;
                return true;
            }
            if (ch == '\0')
            {
                return false;
            }
            var i = UsRows.IndexOf(ch);
            var mods = 0;
            if (i < 0)
            {
                i = UsShift.IndexOf(ch);
                mods = 1;
            }
            if (i < 0)
            {
                return false;
            }
            k = new KeyPress { Sc = (byte)(0x02 + i), Mods = mods };
            return true;
        }

        private static bool Press(char ch, IntPtr hkl, out KeyPress k)
        {
            if (hkl == UsLayout)
            {
                return PressUs(ch, out k);
            }
            k = default;
            var r = VkKeyScanExW(ch, hkl);
            if (r == -1)
            {
                return false;
            }
            uint vk = (uint)(r & 0xFF);
            int mods = (r >> 8) & 0xFF;
            // Ctrl seul ou Alt seul ne produisent pas de caractère : ce serait un raccourci dans l'invité.
            if ((mods & 6) == 2 || (mods & 6) == 4 || (mods & ~7) != 0)
            {
                return false;
            }
            var sc = MapVirtualKeyExW(vk, 0, hkl);
            if (sc == 0 || sc > 0x7F)
            {
                return false;
            }
            var state = new byte[256];
            if ((mods & 1) != 0)
            {
                state[0x10] = 0x80;
            }
            if ((mods & 2) != 0)
            {
                state[0x11] = 0x80;
            }
            if ((mods & 4) != 0)
            {
                state[0x12] = 0x80;
            }
            var buf = new StringBuilder(8);
            // Drapeau 4 : n'altère pas l'état du clavier de Vigie (Windows 10 1607 et suivants).
            var n = ToUnicodeEx(vk, sc, state, buf, buf.Capacity, 4, hkl);
            k = new KeyPress { Sc = (byte)sc, Mods = mods, Dead = n < 0 };
            return true;
        }

        /// <summary>Codes d'un caractère ; une touche morte est suivie d'une espace pour sortir le signe seul.</summary>
        private static byte[] Key(char ch, IntPtr hkl)
        {
            if (!Press(ch, hkl, out var k))
            {
                return null;
            }
            var tap = Tap(k.Sc, k.Mods);
            return k.Dead ? tap.Concat(Tap(Space, 0)).ToArray() : tap;
        }

        /// <summary>Appui puis relâche, encadrés des modificateurs. AltGr passe par Alt droite (E0 38), compris de Windows comme de Linux.</summary>
        private static byte[] Tap(byte sc, int mods)
        {
            bool shift = (mods & 1) != 0, altGr = (mods & 6) == 6;
            var b = new List<byte>(10);
            if (shift)
            {
                b.Add(Shift);
            }
            if (altGr)
            {
                b.Add(0xE0);
                b.Add(Alt);
            }
            b.Add(sc);
            b.Add((byte)(sc | 0x80));
            if (altGr)
            {
                b.Add(0xE0);
                b.Add(Alt | 0x80);
            }
            if (shift)
            {
                b.Add(Shift | 0x80);
            }
            return b.ToArray();
        }

        /// <summary>Tape les touches dans la VM. Retourne le nombre de caractères envoyés.</summary>
        public static Task<int> Type(Guid vm, Keys keys, CancellationToken ct = default) => Task.Run(() =>
        {
            var scope = new ManagementScope(Ns);
            ManagementObject kb;
            using (var s = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT * FROM Msvm_Keyboard WHERE SystemName='" + vm + "'")))
            {
                kb = s.Get().Cast<ManagementObject>().FirstOrDefault();
            }
            if (kb == null)
            {
                throw new InvalidOperationException("Clavier de la VM introuvable : est-elle démarrée ?");
            }
            using (kb)
            {
                int sent = 0, i = 0;
                while (i < keys.Strokes.Count)
                {
                    ct.ThrowIfCancellationRequested();
                    var batch = new List<byte>();
                    int count = 0;
                    while (i < keys.Strokes.Count && (batch.Count == 0 || batch.Count + keys.Strokes[i].Length <= Chunk))
                    {
                        batch.AddRange(keys.Strokes[i++]);
                        count++;
                    }
                    var p = kb.GetMethodParameters("TypeScancodes");
                    p["ScanCodes"] = batch.ToArray();
                    using (var r = kb.InvokeMethod("TypeScancodes", p, null))
                    {
                        if (Convert.ToUInt32(r?["ReturnValue"] ?? 1u) != 0)
                        {
                            throw new InvalidOperationException("La VM a refusé la frappe après " + sent + " caractères.");
                        }
                    }
                    sent += count;
                    // Laisse l'invité vider sa file : une console Linux perd des touches envoyées trop vite.
                    Thread.Sleep(15);
                }
                return sent;
            }
        }, ct);
    }
}
