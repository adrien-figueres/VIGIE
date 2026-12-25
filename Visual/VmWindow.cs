using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Vigie.Visual
{
    /// <summary>
    /// Fenêtre qui reçoit l'écran d'une VM hors de la fenêtre principale : détachée, pour la poser sur un autre moniteur, ou en plein écran.
    /// C'est une fenêtre WinForms, et non WPF : l'écran y passe d'un parent natif à l'autre sans recréer le contrôle RDP, donc sans couper la session.
    /// </summary>
    internal sealed class VmWindow : Form
    {
        private static readonly Color BarBack = Color.FromArgb(30, 31, 36);
        private static readonly Color BtnBack = Color.FromArgb(52, 54, 62);

        private readonly FlowLayoutPanel _bar;
        private readonly Button _fullBtn;
        private readonly Timer _hover = new Timer { Interval = 150 };
        private Control _body;
        private Rectangle _normal;
        private FormWindowState _normalState = FormWindowState.Normal;
        private bool _closing;

        public bool Full { get; private set; }

        /// <summary>Croix de la fenêtre ou bouton « Rattacher » : l'écran doit revenir dans Vigie. La fenêtre ne se ferme pas seule.</summary>
        public event Action DockRequested;
        public event Action FullScreenRequested;
        public event Action CtrlAltDelRequested;

        public VmWindow(string title, Rectangle normal)
        {
            Text = title;
            BackColor = Color.Black;
            StartPosition = FormStartPosition.Manual;
            Bounds = _normal = normal;
            MinimumSize = new Size(480, 360);
            try
            {
                Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            }
            catch (Exception ex) when (ex is ArgumentException || ex is System.IO.IOException) { }

            _bar = new FlowLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                WrapContents = false,
                BackColor = BarBack,
                Padding = new Padding(6, 4, 6, 4),
                FlowDirection = FlowDirection.RightToLeft, // même ordre que la barre de Vigie, depuis la droite
            };
            _fullBtn = Btn("Plein écran", "Ctrl+Alt+Pause bascule aussi le plein écran.", () => FullScreenRequested?.Invoke());
            _bar.Controls.Add(_fullBtn);
            _bar.Controls.Add(Btn("Rattacher à Vigie", "Remet l'écran dans la fenêtre principale, sans couper la session.", () => DockRequested?.Invoke()));
            _bar.Controls.Add(Btn("Ctrl+Alt+Suppr", "Envoie la combinaison à la VM.", () => CtrlAltDelRequested?.Invoke()));
            Controls.Add(_bar);
            _hover.Tick += (s, e) => Hover();
        }

        private static Button Btn(string text, string tip, Action click)
        {
            var b = new Button
            {
                Text = text,
                AutoSize = true,
                FlatStyle = FlatStyle.Flat,
                BackColor = BtnBack,
                ForeColor = Color.White,
                Font = new Font("Segoe UI", 9f),
                Margin = new Padding(3),
                Padding = new Padding(6, 1, 6, 1),
                TabStop = false, // le clavier reste à la VM
                Cursor = Cursors.Hand,
            };
            b.FlatAppearance.BorderSize = 0;
            new ToolTip().SetToolTip(b, tip);
            b.Click += (s, e) => click();
            return b;
        }

        /// <summary>Accueille le cadre de l'écran. Il doit être rendu par <see cref="Release"/> avant la fermeture, qui détruirait ses contrôles.</summary>
        public void Host(Control body)
        {
            _body = body;
            body.Dock = DockStyle.Fill;
            Controls.Add(body);
            body.BringToFront(); // remplissage calculé après la barre
        }

        public void Release(Control body)
        {
            Controls.Remove(body);
            body.Dock = DockStyle.None;
            if (_body == body)
            {
                _body = null;
            }
        }

        /// <summary>Plein écran sur ce moniteur, sans bordure, barre affichée seulement quand la souris touche le haut de l'écran.</summary>
        public void SetFull(bool on, Screen screen)
        {
            if (on == Full)
            {
                return;
            }
            Full = on;
            SuspendLayout();
            if (on)
            {
                if (Visible)
                {
                    _normalState = WindowState == FormWindowState.Maximized ? FormWindowState.Maximized : FormWindowState.Normal;
                    _normal = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
                }
                WindowState = FormWindowState.Normal;
                FormBorderStyle = FormBorderStyle.None;
                Bounds = (screen ?? Screen.FromControl(this)).Bounds;
                _bar.Dock = DockStyle.None;
                _bar.Visible = false;
                _fullBtn.Text = "Quitter le plein écran";
                _hover.Start();
            }
            else
            {
                _hover.Stop();
                FormBorderStyle = FormBorderStyle.Sizable;
                Bounds = _normal;
                WindowState = _normalState;
                _bar.Dock = DockStyle.Top;
                _bar.Visible = true;
                _fullBtn.Text = "Plein écran";
                _body?.BringToFront();
            }
            ResumeLayout(true);
        }

        private void Hover()
        {
            var p = Cursor.Position;
            var b = Bounds;
            if (!_bar.Visible)
            {
                if (p.Y > b.Top + 2 || p.X < b.Left || p.X >= b.Right || !ContainsFocus)
                {
                    return;
                }
                _bar.Location = new Point((ClientSize.Width - _bar.PreferredSize.Width) / 2, 0);
                _bar.Visible = true;
                _bar.BringToFront();
                return;
            }
            var keep = RectangleToScreen(_bar.Bounds);
            keep.Inflate(24, 24);
            if (!keep.Contains(p))
            {
                _bar.Visible = false;
            }
        }

        public void CloseNow()
        {
            _closing = true;
            _hover.Stop();
            Close();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!_closing && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                DockRequested?.Invoke();
            }
            base.OnFormClosing(e);
        }

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            var dark = 1;
            DwmSetWindowAttribute(Handle, 20, ref dark, sizeof(int)); // barre de titre sombre, assortie à l'écran noir
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _hover.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
