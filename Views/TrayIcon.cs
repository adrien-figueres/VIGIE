using System;
using System.Reflection;
using System.Windows;
using Vigie.Core;
using Forms = System.Windows.Forms;

namespace Vigie.Views
{
    /// <summary>
    /// Vigie réduit quitte la barre des tâches de Windows pour la zone de notification : un clic sur la chouette le rend
    /// tel qu'il était, un clic droit offre quelques raccourcis. Terminaux, connexions et tâches continuent ; le fond animé,
    /// devenu invisible, s'arrête de lui-même. La croix, elle, ferme vraiment Vigie.
    /// </summary>
    internal sealed class TrayIcon : IDisposable
    {
        private readonly MainWindow _win;
        private Forms.NotifyIcon _icon;
        private Forms.ToolStripMenuItem _load;
        private WindowState _restore = WindowState.Normal;
        private bool _told;

        public TrayIcon(MainWindow win)
        {
            _win = win;
            _restore = win.WindowState == WindowState.Minimized ? WindowState.Normal : win.WindowState;
            win.StateChanged += OnState;
            win.Closed += (s, e) => Dispose();
        }

        /// <summary>Vigie est caché dans la zone de notification.</summary>
        public bool Hidden { get; private set; }

        private void OnState(object s, EventArgs e)
        {
            if (_win.WindowState != WindowState.Minimized)
            {
                _restore = _win.WindowState;
                return;
            }
            if (!Settings.Current.MinimizeToTray || Hidden)
            {
                return;
            }
            Make();
            _icon.Visible = true;
            Hidden = true;
            _win.Hide();
            if (_told)
            {
                return;
            }
            // Une seule bulle par lancement : sans elle, on croirait Vigie fermé.
            _told = true;
            _icon.ShowBalloonTip(4000, "Vigie continue de tourner", "Cliquez sur la chouette pour le rouvrir. La croix de la fenêtre ferme vraiment Vigie.", Forms.ToolTipIcon.Info);
        }

        /// <summary>Rend la fenêtre telle qu'elle était avant d'être réduite, au premier plan.</summary>
        public void Restore()
        {
            if (!Hidden)
            {
                return;
            }
            Hidden = false;
            if (_icon != null)
            {
                _icon.Visible = false;
            }
            _win.Show();
            _win.WindowState = _restore;
            _win.Activate();
        }

        private void Make()
        {
            if (_icon != null)
            {
                return;
            }
            System.Drawing.Icon art;
            try
            {
                art = System.Drawing.Icon.ExtractAssociatedIcon(Assembly.GetEntryAssembly().Location);
            }
            catch (ArgumentException)
            {
                art = System.Drawing.SystemIcons.Application;
            }

            var menu = new Forms.ContextMenuStrip();
            var open = new Forms.ToolStripMenuItem("Ouvrir Vigie") { Font = new System.Drawing.Font(menu.Font, System.Drawing.FontStyle.Bold) };
            open.Click += (s, e) => Restore();
            _load = new Forms.ToolStripMenuItem("") { Enabled = false };
            menu.Items.Add(open);
            menu.Items.Add(_load);
            menu.Items.Add(new Forms.ToolStripSeparator());
            menu.Items.Add(Go("Pont", () => Nav.Go(Nav.HomeId)));
            menu.Items.Add(Go("Diagnostic", () => Nav.Go("triage")));
            menu.Items.Add(Go("Boîte noire", () => _win.OpenBlackbox()));
            menu.Items.Add(new Forms.ToolStripSeparator());
            var quit = new Forms.ToolStripMenuItem("Quitter Vigie");
            quit.Click += (s, e) =>
            {
                Restore();
                _win.Close();
            };
            menu.Items.Add(quit);
            menu.Opening += (s, e) => _load.Text = "CPU " + Fmt.Pct(Telemetry.Cpu) + " · RAM " + Fmt.Pct(Telemetry.Ram);

            var tip = "Vigie · " + Environment.MachineName;
            _icon = new Forms.NotifyIcon { Icon = art, Text = tip.Length > 63 ? tip.Substring(0, 63) : tip, ContextMenuStrip = menu };
            _icon.MouseClick += (s, e) =>
            {
                if (e.Button == Forms.MouseButtons.Left)
                {
                    Restore();
                }
            };
            _icon.BalloonTipClicked += (s, e) => Restore();
        }

        private Forms.ToolStripMenuItem Go(string text, Action run)
        {
            var item = new Forms.ToolStripMenuItem(text);
            item.Click += (s, e) =>
            {
                Restore();
                run();
            };
            return item;
        }

        public void Dispose()
        {
            if (_icon == null)
            {
                return;
            }
            _icon.Visible = false;
            _icon.ContextMenuStrip?.Dispose();
            _icon.Dispose();
            _icon = null;
        }
    }
}
