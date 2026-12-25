using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Threading;

namespace Vigie.Core
{
    public enum JournalLevel { Info, Running, Success, Warning, Error }

    public sealed class JournalEntry : INotifyPropertyChanged
    {
        private readonly StringBuilder _out = new StringBuilder();
        private volatile bool _dirty;
        private JournalLevel _level;
        private bool _expanded;

        public DateTime Time { get; } = DateTime.Now;
        public string TimeText => Time.ToString("HH:mm:ss");
        public string Title { get; set; }
        public CancellationTokenSource Cancel { get; set; }

        public JournalLevel Level
        {
            get => _level;
            set
            {
                _level = value;
                Raise(nameof(Level));
                Raise(nameof(IsRunning));
            }
        }

        public bool IsRunning => _level == JournalLevel.Running;

        public bool Expanded
        {
            get => _expanded;
            set
            {
                _expanded = value;
                Raise(nameof(Expanded));
            }
        }

        public string Output
        {
            get
            {
                lock (_out)
                {
                    return _out.ToString();
                }
            }
        }

        public void Append(string line)
        {
            lock (_out)
            {
                // Plafond : une sortie de plusieurs Mo figerait le TextBox sans rien apporter.
                if (_out.Length > 400_000)
                {
                    _out.Remove(0, 100_000);
                }
                _out.AppendLine(line);
            }
            _dirty = true;
        }

        internal void FlushIfDirty()
        {
            if (!_dirty)
            {
                return;
            }
            _dirty = false;
            Raise(nameof(Output));
        }

        public event PropertyChangedEventHandler PropertyChanged;
        private void Raise(string n) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
    }

    /// <summary>
    /// Boîte noire : tout ce que Vigie fait sur la machine est tracé ici, avec la sortie complète.
    /// En mémoire uniquement ; persisté seulement si l'utilisateur exporte ou génère une fiche d'intervention.
    /// </summary>
    public static class Journal
    {
        public static ObservableCollection<JournalEntry> Entries { get; } = new ObservableCollection<JournalEntry>();
        public static event Action<JournalEntry> Started;

        private static readonly DispatcherTimer Flush = MakeTimer();

        private static DispatcherTimer MakeTimer()
        {
            var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
            t.Tick += (s, e) =>
            {
                foreach (var x in Entries.Where(x => x.IsRunning || x.Expanded))
                {
                    x.FlushIfDirty();
                }
            };
            t.Start();
            return t;
        }

        /// <summary>Ouvre une entrée « en cours ». À clore avec <see cref="JournalEntry.Level"/>. Sans <paramref name="reveal"/>, le tiroir reste fermé.</summary>
        public static JournalEntry Begin(string title, bool cancellable = false, bool reveal = true)
        {
            var e = new JournalEntry { Title = title, Level = JournalLevel.Running };
            if (cancellable)
            {
                e.Cancel = new CancellationTokenSource();
            }
            OnUi(() =>
            {
                Entries.Insert(0, e);
                if (reveal)
                {
                    Started?.Invoke(e);
                }
            });
            return e;
        }

        public static void Note(string title, string detail = null, JournalLevel level = JournalLevel.Info)
        {
            var e = new JournalEntry { Title = title, Level = level };
            if (!string.IsNullOrEmpty(detail))
            {
                e.Append(detail);
            }
            OnUi(() =>
            {
                Entries.Insert(0, e);
                e.FlushIfDirty();
            });
        }

        public static string ExportText()
        {
            var sb = new StringBuilder();
            foreach (var e in Entries.Reverse())
            {
                sb.AppendLine($"[{e.Time:yyyy-MM-dd HH:mm:ss}] [{e.Level}] {e.Title}");
                var o = e.Output;
                if (o.Length > 0)
                {
                    sb.AppendLine(o);
                }
            }
            return sb.ToString();
        }

        private static void OnUi(Action a)
        {
            var d = Application.Current?.Dispatcher;
            if (d == null || d.CheckAccess())
            {
                a();
            }
            else
            {
                d.BeginInvoke(a);
            }
        }
    }
}
