using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Vigie.Core;
using Vigie.Core.Term;
using Vigie.Visual;

namespace Vigie.Views
{
    public enum ShellKind { Cmd, PowerShell }

    /// <summary>
    /// Invite de commande intégrée, ouverte depuis le bandeau : plusieurs onglets, chacun un vrai shell sur pseudo-console.
    /// Masquer le panneau ne ferme rien ; seuls l'onglet fermé, la commande exit ou la sortie de Vigie arrêtent un shell.
    /// </summary>
    public sealed class ShellPanel : Border
    {
        private sealed class ShellTab
        {
            public int Number;
            public TermSession Session;
            public TerminalView View;
            public Border Head;
            public TextBlock Caption;
        }

        private readonly ShellKind _kind;
        private readonly List<ShellTab> _tabs = new List<ShellTab>();
        private readonly StackPanel _heads = new StackPanel { Orientation = Orientation.Horizontal };
        private readonly Grid _body = new Grid();
        private readonly TextBlock _empty;
        private ShellTab _current;
        private int _counter;

        /// <summary>Le dernier onglet fermé : le panneau n'a plus rien à montrer.</summary>
        public event Action Emptied;

        public string Label => _kind == ShellKind.Cmd ? "CMD" : "PowerShell";
        public bool HasTabs => _tabs.Count > 0;

        public ShellPanel(ShellKind kind)
        {
            _kind = kind;
            SetResourceReference(BackgroundProperty, "B.Bg");
            SetResourceReference(BorderBrushProperty, "B.Stroke");
            BorderThickness = new Thickness(1);
            CornerRadius = new CornerRadius(14);
            Padding = new Thickness(10, 8, 10, 10);
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 24, ShadowDepth = 4, Opacity = .35, Color = Colors.Black };

            var root = new Grid();
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition());

            var bar = new DockPanel { Margin = new Thickness(0, 0, 0, 8), LastChildFill = true };
            var right = new StackPanel { Orientation = Orientation.Horizontal };
            DockPanel.SetDock(right, Dock.Right);
            right.Children.Add(IconButton("", "Copier la sélection (Ctrl Maj C)", (s, e) => _current?.View.Copy()));
            right.Children.Add(IconButton("", "Coller (Ctrl Maj V)", async (s, e) =>
            {
                if (_current != null)
                {
                    await _current.View.Paste();
                }
            }));
            right.Children.Add(IconButton("", "Masquer (les shells restent ouverts)", (s, e) => Hidden?.Invoke()));
            bar.Children.Add(right);

            var title = new TextBlock
            {
                Text = Elevation.IsAdmin ? Label + " · administrateur" : Label,
                Style = Res<Style>("T.H2"),
                FontSize = 14,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(4, 0, 12, 0)
            };
            DockPanel.SetDock(title, Dock.Left);
            bar.Children.Add(title);

            var add = IconButton("", "Nouvel onglet " + Label, (s, e) => NewTab());
            var tabs = new StackPanel { Orientation = Orientation.Horizontal };
            tabs.Children.Add(_heads);
            tabs.Children.Add(add);
            bar.Children.Add(new ScrollViewer
            {
                Content = tabs,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Focusable = false
            });
            root.Children.Add(bar);

            var frame = new Border { CornerRadius = new CornerRadius(8), ClipToBounds = true, Child = _body, BorderThickness = new Thickness(1), Padding = new Thickness(4) };
            frame.SetResourceReference(Border.BorderBrushProperty, "B.Stroke");
            frame.SetResourceReference(Border.BackgroundProperty, "B.Bg");
            Grid.SetRow(frame, 1);
            root.Children.Add(frame);

            _empty = new TextBlock
            {
                Style = Res<Style>("T.Sub"),
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                MaxWidth = 380
            };
            _body.Children.Add(_empty);

            Child = root;
        }

        /// <summary>Demande de masquer le panneau (bouton de la barre).</summary>
        public event Action Hidden;

        /// <summary>À l'ouverture : un premier onglet s'il n'y en a pas, puis le focus dans le shell.</summary>
        public void Shown()
        {
            if (_tabs.Count == 0)
            {
                NewTab();
            }
            else
            {
                FocusCurrent();
            }
        }

        public void NewTab()
        {
            if (!ConPty.Supported)
            {
                _empty.Text = "Invite de commande intégrée indisponible : Windows 10 1809 ou plus récent requis.";
                _empty.Visibility = Visibility.Visible;
                return;
            }

            var (exe, args) = _kind == ShellKind.Cmd
                ? (Sh.System32("cmd.exe"), "")
                : (Sh.System32(@"WindowsPowerShell\v1.0\powershell.exe"), "-NoLogo");
            var tab = new ShellTab { Number = ++_counter };
            tab.Session = new TermSession(Label + " " + tab.Number, 100, 30);
            try
            {
                tab.Session.Start(exe, args, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
            }
            catch (Exception ex)
            {
                tab.Session.Dispose();
                _empty.Text = Label + " n'a pas pu démarrer : " + ex.Message;
                _empty.Visibility = _tabs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                Toast.Show(Label + " n'a pas pu démarrer : " + ex.Message, ToastKind.Error);
                return;
            }

            tab.View = new TerminalView(tab.Session) { Visibility = Visibility.Collapsed };
            _body.Children.Add(tab.View);
            tab.Head = Head(tab);
            _heads.Children.Add(tab.Head);
            _tabs.Add(tab);
            _empty.Visibility = Visibility.Collapsed;
            // exit dans le shell : l'onglet se ferme comme dans une console Windows.
            tab.Session.Ended += () => Dispatcher.BeginInvoke(new Action(() => CloseTab(tab)));
            Journal.Note(Label + " intégré ouvert", (Elevation.IsAdmin ? "En administrateur. " : "") + "Onglet " + tab.Number + ", dans " + Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + ".", JournalLevel.Info);
            Select(tab);
        }

        private Border Head(ShellTab tab)
        {
            var caption = new TextBlock { Text = Label + " " + tab.Number, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
            caption.SetResourceReference(TextBlock.ForegroundProperty, "B.Text");
            tab.Caption = caption;

            var close = new Button
            {
                Content = "",
                Style = Res<Style>("Btn.Icon"),
                FontSize = 8,
                Padding = new Thickness(5),
                Margin = new Thickness(6, 0, 0, 0),
                ToolTip = "Fermer cet onglet (arrête le shell)"
            };
            close.Click += (s, e) => CloseTab(tab);

            var glyph = new TextBlock { Text = "", Style = Res<Style>("T.Icon"), FontSize = 11, Margin = new Thickness(0, 0, 7, 0), VerticalAlignment = VerticalAlignment.Center };
            glyph.SetResourceReference(TextBlock.ForegroundProperty, "B.Accent");

            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(glyph);
            row.Children.Add(caption);
            row.Children.Add(close);

            var head = new Border
            {
                Child = row,
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(10, 3, 4, 3),
                Margin = new Thickness(0, 0, 4, 0),
                Cursor = Cursors.Hand,
                Background = Brushes.Transparent
            };
            head.MouseLeftButtonUp += (s, e) =>
            {
                if (!e.Handled)
                {
                    Select(tab);
                }
            };
            head.MouseDown += (s, e) =>
            {
                if (e.ChangedButton == MouseButton.Middle)
                {
                    CloseTab(tab);
                    e.Handled = true;
                }
            };
            return head;
        }

        private void Select(ShellTab tab)
        {
            _current = tab;
            foreach (var t in _tabs)
            {
                var on = t == tab;
                t.View.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
                if (on)
                {
                    t.Head.SetResourceReference(Border.BackgroundProperty, "B.AccentSoft");
                }
                else
                {
                    t.Head.Background = Brushes.Transparent;
                }
            }
            FocusCurrent();
        }

        private void FocusCurrent()
        {
            var view = _current?.View;
            if (view != null)
            {
                Dispatcher.BeginInvoke(new Action(() => view.Focus()), System.Windows.Threading.DispatcherPriority.Input);
            }
        }

        private void CloseTab(ShellTab tab)
        {
            var i = _tabs.IndexOf(tab);
            if (i < 0)
            {
                return;
            }
            _tabs.RemoveAt(i);
            tab.View.Detach();
            tab.Session.Dispose();
            _body.Children.Remove(tab.View);
            _heads.Children.Remove(tab.Head);
            if (_tabs.Count == 0)
            {
                _current = null;
                _counter = 0;
                Emptied?.Invoke();
                return;
            }
            if (_current == tab)
            {
                Select(_tabs[Math.Min(i, _tabs.Count - 1)]);
            }
        }

        /// <summary>À la fermeture de Vigie : chaque shell part avec elle.</summary>
        public void CloseAll()
        {
            foreach (var t in _tabs.ToList())
            {
                t.View.Detach();
                t.Session.Dispose();
            }
            _tabs.Clear();
        }

        private Button IconButton(string glyph, string tip, RoutedEventHandler click)
        {
            var b = new Button { Content = glyph, Style = Res<Style>("Btn.Icon"), FontSize = 12, Padding = new Thickness(7), ToolTip = tip };
            b.Click += click;
            return b;
        }

        private static T Res<T>(string key) where T : class => (T)Application.Current.FindResource(key);
    }
}
