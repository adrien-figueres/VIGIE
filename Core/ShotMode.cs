using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Vigie.Views;

namespace Vigie.Core
{
    /// <summary>
    /// Banc d'essai visuel : « Vigie.exe --shots=dossier [--theme=id] » parcourt chaque page,
    /// en écrit une capture PNG puis quitte. Sert à valider l'interface sans intervention humaine.
    /// </summary>
    public static class ShotMode
    {
        private static string _dir;
        private static Window _win;

        /// <summary>Travaux qui retiennent la fermeture : un assistant mené en pilote automatique, par exemple.</summary>
        public static int Holds;

        /// <summary>Capture nommée à la demande, en mode capture seulement.</summary>
        public static void Capture(string name)
        {
            if (_dir != null && _win != null)
            {
                Save(_win, Path.Combine(_dir, ThemeManager.Current.Id + "-" + name + ".png"));
            }
        }

        public static void RunIfAsked(string[] args, MainWindow win)
        {
            var arg = args.FirstOrDefault(a => a.StartsWith("--shots=", StringComparison.OrdinalIgnoreCase));
            if (arg == null)
            {
                return;
            }
            _ = Run(arg.Substring(8), args, win);
        }

        private static async Task Run(string dir, string[] args, MainWindow win)
        {
            Directory.CreateDirectory(dir);
            _dir = dir;
            _win = win;
            var theme = args.FirstOrDefault(a => a.StartsWith("--theme=", StringComparison.OrdinalIgnoreCase));
            if (theme != null)
            {
                ThemeManager.Apply(theme.Substring(8));
            }
            var only = args.FirstOrDefault(a => a.StartsWith("--only=", StringComparison.OrdinalIgnoreCase))?.Substring(7).Split(',');
            // --wait=<secondes> : pour une page qui lit des machines lentes à répondre (Docker, SSH).
            var wait = int.TryParse(args.FirstOrDefault(a => a.StartsWith("--wait=", StringComparison.OrdinalIgnoreCase))?.Substring(7), out var w) ? Math.Max(1, Math.Min(60, w)) * 1000 : 3500;

            await Task.Delay(2500);
            // --editor=<dossier> : chaque fichier du dossier dans l'éditeur, une modification enregistrée, et le terminal coloré.
            var editor = args.FirstOrDefault(a => a.StartsWith("--editor=", StringComparison.OrdinalIgnoreCase));
            if (editor != null)
            {
                await EditorBench(dir, editor.Substring(9));
                File.WriteAllText(Path.Combine(dir, "journal.txt"), Journal.ExportText());
                Application.Current.Shutdown();
                return;
            }
            // --atelier=<dossier> : projet ouvert, un fichier, une session qui contacte quelques serveurs, puis l'analyseur réseau.
#if VIGIE_TEST
            var atelier = args.FirstOrDefault(a => a.StartsWith("--atelier=", StringComparison.OrdinalIgnoreCase));
            if (atelier != null)
            {
                await AtelierBench(dir, win, atelier.Substring(10));
                File.WriteAllText(Path.Combine(dir, "journal.txt"), Journal.ExportText());
                Application.Current.Shutdown();
                return;
            }
#endif
            // --update : la notification de mise à jour, en Dock, dans les Réglages puis en Bureau.
#if VIGIE_TEST
            if (args.Any(a => a.Equals("--update", StringComparison.OrdinalIgnoreCase)))
            {
                await UpdateBench(dir, win);
                Application.Current.Shutdown();
                return;
            }
#endif
            // --welcome : chaque page de l'assistant de bienvenue, puis on quitte.
            if (args.Any(a => a.Equals("--welcome", StringComparison.OrdinalIgnoreCase)))
            {
                win.ShowWelcome(true);
                var wiz = win.Root.Children.OfType<WelcomeWizard>().First();
                for (var i = 0; i < 5; i++)
                {
                    wiz.Goto(i);
                    await Task.Delay(i == 0 ? 2600 : 900);
                    Save(win, Path.Combine(dir, ThemeManager.Current.Id + "-welcome-" + i + ".png"));
                }
                // Le feu d'artifice de « C'est parti ! », saisi en pleine gerbe.
                win.Root.Children.Remove(wiz);
                Visual.Fireworks.Play(win.Root, ThemeManager.Current.Accent, ThemeManager.Current.Accent2);
                await Task.Delay(1900);
                Save(win, Path.Combine(dir, ThemeManager.Current.Id + "-welcome-fireworks.png"));
                Application.Current.Shutdown();
                return;
            }
            // --tray : réduire range Vigie dans la zone de notification, un clic sur la chouette le rend tel qu'il était.
            if (args.Any(a => a.Equals("--tray", StringComparison.OrdinalIgnoreCase)))
            {
                var before = win.WindowState;
                win.WindowState = WindowState.Minimized;
                await Task.Delay(1500);
                var hidden = !win.IsVisible && win.Tray.Hidden;
                win.Tray.Restore();
                await Task.Delay(1500);
                var back = win.IsVisible && !win.Tray.Hidden && win.WindowState == before;
                Journal.Note("Banc zone de notification", "Caché après réduction : " + hidden + "\nRendu tel qu'avant (" + before + ") : " + back,
                    hidden && back ? JournalLevel.Success : JournalLevel.Error);
                Save(win, Path.Combine(dir, ThemeManager.Current.Id + "-tray-rendu.png"));
                File.WriteAllText(Path.Combine(dir, "journal.txt"), Journal.ExportText());
                Application.Current.Shutdown();
                return;
            }
            // --fond : choix du fond d'écran du Bureau, dégradé, fond de Windows, image adoptée, voile et ajustement, puis retour au fond animé.
            if (args.Any(a => a.Equals("--fond", StringComparison.OrdinalIgnoreCase)))
            {
                try
                {
                    await WallpaperBench(dir, win);
                }
                catch (Exception ex)
                {
                    Journal.Note("Banc du fond d'écran interrompu", ex.ToString(), JournalLevel.Error);
                }
                File.WriteAllText(Path.Combine(dir, "journal.txt"), Journal.ExportText());
                Application.Current.Shutdown();
                return;
            }
            // --bureau : disposition Bureau, menu Démarrer, dossier, fenêtres superposées, réduites, agrandies, puis retour au dock.
            if (args.Any(a => a.Equals("--bureau", StringComparison.OrdinalIgnoreCase)))
            {
                try
                {
                    await DesktopBench(dir, win);
                }
                catch (Exception ex)
                {
                    Journal.Note("Banc du bureau interrompu", ex.ToString(), JournalLevel.Error);
                }
                File.WriteAllText(Path.Combine(dir, "journal.txt"), Journal.ExportText());
                Application.Current.Shutdown();
                return;
            }
            foreach (var m in Nav.Modules.Where(m => only == null || only.Contains(m.Id)))
            {
                Nav.Go(m.Id);
                await Task.Delay(wait);
                Save(win, Path.Combine(dir, ThemeManager.Current.Id + "-" + m.Id + ".png"));
            }
            while (Holds > 0)
            {
                await Task.Delay(500);
            }
            if (args.Any(a => a.Equals("--smoke", StringComparison.OrdinalIgnoreCase)))
            {
                await Smoke(dir, win);
            }
            File.WriteAllText(Path.Combine(dir, "journal.txt"), Journal.ExportText());
            Application.Current.Shutdown();
        }

#if VIGIE_TEST
        private static async Task UpdateBench(string dir, MainWindow win)
        {
            string prefix = Path.Combine(dir, ThemeManager.Current.Id + "-update-");
            string address = "https://github.com/" + Updates.UpdateRelease.Repository + "/releases/download/v9.999.99/Vigie.exe";
            string json = "{\"tag_name\":\"v9.999.99\",\"assets\":[{\"name\":\"Vigie.exe\",\"size\":1,\"digest\":\"sha256:" + new string('0', 64)
                + "\",\"browser_download_url\":\"" + address + "\"}]}";

            foreach (WelcomeWizard wizard in win.Root.Children.OfType<WelcomeWizard>().ToList())
            {
                win.Root.Children.Remove(wizard);
            }
            win.SetLayout("dock");
            Updates.UpdateService.ShowForBench(Updates.UpdateRelease.Parse(json));
            // Plusieurs instants : l'opacité doit varier d'une image à l'autre.
            for (int index = 1; index <= 3; index++)
            {
                await Task.Delay(700);
                Save(win, prefix + "dock-" + index + ".png");
            }
            Nav.Go("settings");
            await Task.Delay(1500);
            ((System.Windows.Controls.ScrollViewer)win.Stage.Children.OfType<Views.Pages.SettingsPage>().First().Content).ScrollToEnd();
            await Task.Delay(700);
            Save(win, prefix + "reglages.png");
            win.SetLayout("bureau");
            await Task.Delay(1500);
            Save(win, prefix + "bureau.png");
        }
#endif

        private static async Task DesktopBench(string dir, MainWindow win)
        {
            void Shot(string name) => Save(win, Path.Combine(dir, ThemeManager.Current.Id + "-bureau-" + name + ".png"));
            var desk = win.Desk;
            // L'assistant de bienvenue du premier lancement (mode Fantôme) masquerait les fenêtres.
            foreach (var w in win.Root.Children.OfType<WelcomeWizard>().ToList())
            {
                win.Root.Children.Remove(w);
            }
            win.SetLayout("bureau");
            await Task.Delay(1500);
            Shot("1-vide");
            desk.ToggleStart();
            await Task.Delay(800);
            Shot("2-demarrer");
            desk.CloseStart();
            win.OpenPalette();
            win.PaletteInput.Text = "disque";
            await Task.Delay(600);
            Shot("3-recherche");
            win.ClosePalette();
            Nav.Go("disks");
            await Task.Delay(2500);
            Nav.Go("network");
            await Task.Delay(2500);
            Nav.Go("clean");
            await Task.Delay(2000);
            Nav.Go("planner");
            await Task.Delay(2500);
            Shot("4-fenetres");
            win.ToggleCmd(desk.CmdButton);
            await Task.Delay(2000);
            Shot("4b-cmd");
            win.ToggleCmd(desk.CmdButton);
            desk.Arrange(1);
            await Task.Delay(1000);
            Shot("5-agrandie");
            Nav.Go("settings");
            await Task.Delay(1500);
            Shot("6-reglages");
            win.SetLayout("dock");
            await Task.Delay(1500);
            Shot("7-retour-dock");
            win.SetLayout("bureau");
            await Task.Delay(1500);
            Shot("8-rebureau");
        }

        private static async Task WallpaperBench(string dir, MainWindow win)
        {
            void Shot(string name) => Save(win, Path.Combine(dir, ThemeManager.Current.Id + "-fond-" + name + ".png"));
            var desk = win.Desk;
            win.SetLayout("bureau");
            await Task.Delay(1500);
            desk.OpenWallpaper();
            await Task.Delay(900);
            Shot("1-choix");
            Wallpaper.Set("preset:aube");
            await Task.Delay(700);
            Shot("2-degrade");
            desk.CloseWallpaper();
            Nav.Go("disks");
            await Task.Delay(2000);
            Shot("3-degrade-fenetre");
            var winImage = Wallpaper.WindowsImage();
            Journal.Note("Fond de Windows", winImage ?? "(aucun fichier)", JournalLevel.Info);
            if (winImage != null)
            {
                Wallpaper.Set("windows");
                await Task.Delay(1000);
                Shot("4-windows");
                var copy = Path.Combine(dir, "fond-windows.jpg");
                File.Copy(winImage, copy, true);
                var refused = Wallpaper.Adopt(copy);
                Journal.Note("Image adoptée", refused ?? "acceptée, fond = " + Wallpaper.Current, refused == null ? JournalLevel.Success : JournalLevel.Error);
                Wallpaper.SetFill(false);
                Wallpaper.SetVeil(.6);
                desk.OpenWallpaper();
                await Task.Delay(1000);
                Shot("5-image-entiere-voile");
                desk.CloseWallpaper();
            }
            var bad = Path.Combine(dir, "pas-une-image.png");
            File.WriteAllText(bad, "texte");
            Journal.Note("Faux PNG refusé", Wallpaper.Adopt(bad) ?? "ACCEPTÉ À TORT", JournalLevel.Info);
            Wallpaper.SetFill(true);
            Wallpaper.SetVeil(.2);
            Wallpaper.Set("preset:ocean");
            Nav.Go("settings");
            desk.Arrange(1);
            await Task.Delay(1800);
            Shot("7-reglages");
            Wallpaper.Set("");
            await Task.Delay(1200);
            Shot("6-anime");
        }

        /// <summary>Exerce la palette, la Boîte noire et les dialogues avec une action en lecture seule.</summary>
        private static async Task Smoke(string dir, MainWindow win)
        {
            Nav.Go("home");
            win.OpenPalette();
            win.PaletteInput.Text = "ipconfig";
            await Task.Delay(500);
            Save(win, Path.Combine(dir, "smoke-palette.png"));
            win.RunPaletteSelection();
            await Task.Delay(2500);
            Save(win, Path.Combine(dir, "smoke-blackbox.png"));
            var answer = Dlg.Confirm("Essai de dialogue", "Dialogue intégré, thème respecté.", "Compris", Risk.Danger);
            await Task.Delay(400);
            Save(win, Path.Combine(dir, "smoke-dialog.png"));
            win.DlgCancel.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            await answer;
        }

#if VIGIE_TEST
        private static async Task AtelierBench(string dir, MainWindow win, string folder)
        {
            folder = Path.GetFullPath(folder);
            Nav.Go("code");
            await Task.Delay(1500);
            // Banc de test seulement (absent de la version publique) : si le module masqué ne s'ouvre pas, la page est montée hors du dock.
            var page = win.Stage.Children.OfType<Views.Pages.CodePage>().FirstOrDefault();
            Window host = win;
            if (page == null)
            {
                page = new Views.Pages.CodePage();
                host = new Window { Width = 1600, Height = 960, Content = new System.Windows.Controls.Grid { Children = { page } }, Title = "Banc Atelier" };
                host.SetResourceReference(System.Windows.Controls.Control.BackgroundProperty, "B.Bg");
                host.Show();
                page.OnEnter();
                await Task.Delay(1000);
            }
            page.BenchReset();
            await Task.Delay(400);
            Save(host, Path.Combine(dir, ThemeManager.Current.Id + "-atelier-accueil.png"));
            page.BenchOpen(folder);
            var first = Directory.EnumerateFiles(folder).FirstOrDefault();
            if (first != null)
            {
                page.BenchFile(first);
            }
            await Task.Delay(1200);
            // Un « assistant » modifie le fichier ouvert et en crée un autre : l'onglet se recharge, l'arbre se relit.
            if (first != null)
            {
                File.AppendAllText(first, "\n# ligne ajoutée hors de l'éditeur\n");
            }
            File.WriteAllText(Path.Combine(folder, "cree-par-assistant.txt"), "nouveau");
            await Task.Delay(1500);
            Save(host, Path.Combine(dir, ThemeManager.Current.Id + "-atelier-editeur.png"));
            page.BenchSearch("def");
            await Task.Delay(1500);
            Save(host, Path.Combine(dir, ThemeManager.Current.Id + "-atelier-recherche.png"));
            page.BenchExplorer();
            page.BenchQuick("py");
            await Task.Delay(700);
            Save(host, Path.Combine(dir, ThemeManager.Current.Id + "-atelier-ouverture.png"));
            page.BenchQuickHide();
            page.BenchTerminal();
            await Task.Delay(2500);
            Save(host, Path.Combine(dir, ThemeManager.Current.Id + "-atelier-terminal.png"));
            page.BenchAgents();
            await Task.Delay(800);
            Save(host, Path.Combine(dir, ThemeManager.Current.Id + "-atelier-assistants.png"));
            // Une « session » qui contacte des serveurs connus : de quoi remplir l'analyseur sans assistant installé.
            var curl = Sh.System32("curl.exe");
            // Quelques conversations rangées en groupes : la liste de droite, ses points d'activité et ses groupes.
            page.BenchGroup("Refonte du calcul");
            page.BenchGroup("Bugs");
            page.BenchRun("Question rapide", "echo Bonjour");
            page.BenchRun("Revue de calc.py", "ping -n 3 127.0.0.1 > NUL & echo Analyse de calc.py terminee", "Refonte du calcul");
            page.BenchRun("Banc réseau", "\"" + curl + "\" -s -o NUL https://api.anthropic.com & \"" + curl + "\" -s -o NUL https://api.github.com & \"" + curl + "\" -s -o NUL https://registry.npmjs.org & ping -n 4 127.0.0.1 > NUL & \"" + curl + "\" -s -o NUL https://chatgpt.com", "Bugs");
            await Task.Delay(6000);
            Save(host, Path.Combine(dir, ThemeManager.Current.Id + "-atelier-session.png"));
            page.BenchView(2);
            await Task.Delay(2500);
            Save(host, Path.Combine(dir, ThemeManager.Current.Id + "-atelier-reseau.png"));
            // Aperçu Markdown côte à côte, puis un JSON tassé que le bouton de formatage remet en forme.
            var readme = Path.Combine(folder, "README.md");
            File.WriteAllText(readme, "# Projet de banc\n\nUn **petit** projet pour essayer l'*aperçu* de l'Atelier.\n\n## Étapes\n\n1. Ouvrir `calc.py`\n2. Lancer un assistant\n3. Relire le résultat\n\n- [x] Formatage JSON\n- [ ] Aperçu en thème clair\n\n> Une citation, pour voir.\n\n```python\ndef carre(x):\n    return x * x\n```\n\n| Fichier | Rôle |\n|---|---|\n| calc.py | calculs |\n| README.md | cette page |\n\nVoir [calc.py](calc.py) ou [le site](https://example.com).\n");
            page.BenchPreview(readme);
            await Task.Delay(1500);
            Save(host, Path.Combine(dir, ThemeManager.Current.Id + "-atelier-markdown.png"));
            var json = Path.Combine(folder, "reglages.json");
            File.WriteAllText(json, "{\"nom\":\"banc\",\"version\":2,\"options\":{\"actif\":true,\"seuils\":[1,2,3]},\"vide\":[]}");
            page.BenchFormat(json);
            await Task.Delay(1000);
            Save(host, Path.Combine(dir, ThemeManager.Current.Id + "-atelier-json.png"));
        }
#endif

        private static async Task EditorBench(string dir, string folder)
        {
            var fs = new Connect.LocalFs(Path.GetFullPath(folder));
            var report = new System.Text.StringBuilder();
            foreach (var item in (await fs.List(fs.Title)).Where(i => !i.Dir))
            {
                var error = await Views.Pages.RemoteEditor.Edit(fs, item);
                if (error != null)
                {
                    report.AppendLine(item.Name + " : " + error);
                    continue;
                }
                var w = Views.Pages.RemoteEditor.Last;
                w.Width = 900;
                w.Height = 560;
                await Task.Delay(1200);
                Save(w, Path.Combine(dir, ThemeManager.Current.Id + "-editor-" + item.Name + ".png"));
                report.AppendLine(item.Name + " : " + w.Editor.Lang.Name + ", tab = « " + w.Editor.IndentUnit.Replace("\t", "\\t") + " »");
                if (item.Name.EndsWith(".yml", StringComparison.Ordinal))
                {
                    var box = w.Editor.Box;
                    box.Focus();
                    box.CaretIndex = box.Text.Length;
                    box.SelectedText = "\nbanc: \"ajouté par le banc\"";
                    var ok = await w.SaveNow();
                    var back = File.ReadAllText(item.Path);
                    report.AppendLine("  enregistrement : " + ok + ", CRLF présents : " + back.Contains("\r\n") + ", ligne ajoutée : " + back.Contains("banc: \"ajouté par le banc\""));
                }
                w.Close();
            }

            var fake = new FakeTransport();
            var session = new Term.TermSession("banc", 100, 30, fake);
            var term = new Visual.TerminalView(session);
            var tw = new Window { Width = 900, Height = 420, Content = term, Title = "banc" };
            tw.SetResourceReference(Window.BackgroundProperty, "B.Bg");
            tw.Show();
            await Task.Delay(400);
            const string esc = "\u001b";
            fake.Emit(
                esc + "[1;32madrien@srv01" + esc + "[0m:" + esc + "[1;34m~" + esc + "[0m$ systemctl status nginx\r\n" +
                "● nginx.service - A high performance web server\r\n" +
                "     Active: active (running) since 2026-11-06 09:12:44 CET; 2h ago\r\n" +
                "Nov 06 09:12:44 srv01 nginx[812]: [warn] conflicting server name \"_\" on 0.0.0.0:80, ignored\r\n" +
                "Nov 06 10:01:02 srv01 nginx[812]: [error] connect() failed (111: Connection refused) while connecting to upstream 10.0.3.7:8080\r\n" +
                "Voir https://nginx.org/en/docs/ ; IPv6 fe80::1c2b:3ff:fe4a:12/64, MAC 00:15:5d:01:02:03\r\n" +
                esc + "[1;32madrien@srv01" + esc + "[0m:" + esc + "[1;34m~" + esc + "[0m$ ls --color\r\n" +
                esc + "[01;34mdocker" + esc + "[0m  " + esc + "[01;32mdeploy.sh" + esc + "[0m  error.log  notes.txt\r\n" +
                "Permission denied (publickey). Done. OK\r\n");
            await Task.Delay(800);
            Save(tw, Path.Combine(dir, ThemeManager.Current.Id + "-terminal.png"));
            term.Highlight = false;
            await Task.Delay(500);
            Save(tw, Path.Combine(dir, ThemeManager.Current.Id + "-terminal-sans.png"));
            tw.Close();
            File.WriteAllText(Path.Combine(dir, "editor.txt"), report.ToString());
        }

        private sealed class FakeTransport : Connect.ITermTransport
        {
            public event Action<byte[], int> Output;
            public event Action Exited;
            public void Emit(string s)
            {
                var b = System.Text.Encoding.UTF8.GetBytes(s);
                Output?.Invoke(b, b.Length);
            }
            public void Write(byte[] data) { }
            public void Resize(int cols, int rows) { }
            public void Dispose() => Exited?.Invoke();
        }

        private static void Save(Window win, string path)
        {
            var root = (FrameworkElement)win.Content;
            var dpi = VisualTreeHelper.GetDpi(win);
            var bmp = new RenderTargetBitmap((int)(root.ActualWidth * dpi.DpiScaleX), (int)(root.ActualHeight * dpi.DpiScaleY),
                dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
            bmp.Render(root);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(bmp));
            using var f = File.Create(path);
            enc.Save(f);
        }
    }
}
