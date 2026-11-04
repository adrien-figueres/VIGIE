using System;
using System.Globalization;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Vigie.Core;
using Vigie.Core.Licensing;

namespace Vigie.Views.Pages
{
    public partial class AccountPage : UserControl, IPage
    {
        private static readonly CultureInfo French = new CultureInfo("fr-FR");
        private bool _busy;

        public AccountPage()
        {
            InitializeComponent();
            LicenseManager.Changed += () => { Render(); _ = LoadDevices(); };
            AccountClient.ReachableChanged += () => Dispatcher.BeginInvoke(new Action(RenderReachable));
            Render();
        }

        public void OnEnter()
        {
            Render();
            _ = LoadDevices();
            // Ouvrir la page annonce une intention d'utiliser le compte : sans session, c'est le seul moment où l'on sonde.
            if (!LicenseManager.SignedIn) _ = AccountClient.Probe();
        }

        private void RenderReachable()
        {
            OfflineCard.Visibility = AccountClient.Reachable == false ? Visibility.Visible : Visibility.Collapsed;
            OfflineTitle.Text = LicenseConfig.Current.Host + " est injoignable";
        }

        private async void OnRetry(object s, RoutedEventArgs e)
        {
            RetryBtn.IsEnabled = false;
            try { await AccountClient.Probe(); }
            finally { RetryBtn.IsEnabled = true; }
            if (AccountClient.Reachable == true) Say("Le serveur répond de nouveau.");
        }

        public void OnLeave() { }

        private void Render()
        {
            var plan = Entitlements.PlanName(LicenseManager.Plan);
            Summary.Text = "Offre actuelle : " + plan;
            Promise.Text = Entitlements.Promise;
            SignedOut.Visibility = LicenseManager.SignedIn ? Visibility.Collapsed : Visibility.Visible;
            SignedIn.Visibility = LicenseManager.SignedIn ? Visibility.Visible : Visibility.Collapsed;
            AccountEmail.Text = LicenseManager.Email ?? "";

            var until = LicenseManager.ExpiresUtc;
            AccountState.Text = LicenseManager.DeviceLimit ? "Cet appareil n'a pas de place : libérez-en une dans la liste."
                : until.HasValue ? "Offre " + plan + ". Fonctionne hors ligne jusqu'au " + until.Value.ToLocalTime().ToString("d MMMM yyyy", French) + "."
                : "Offre " + plan + ".";
            DevicesHint.Text = LicenseManager.SignedIn
                ? "Une licence ne vaut que pour ce compte. Une place libérée redevient disponible après 24 heures."
                : "Connectez-vous pour voir les appareils de votre compte.";
            if (!LicenseManager.SignedIn) DeviceList.Children.Clear();
            RenderReachable();
            BuildServers();
            BuildOffers();
            BuildCompare();
        }

        private void BuildServers()
        {
            if (!LicenseConfig.Switchable) return;
            ServerCard.Visibility = Visibility.Visible;
            ServerState.Text = "Toutes les demandes partent vers " + LicenseConfig.Current.ApiUrl + ". Chaque serveur garde sa propre session.";
            ServerChoices.Children.Clear();
            foreach (var server in LicenseConfig.Servers)
            {
                var active = server == LicenseConfig.Current;
                var b = new Button { Content = server.Name + " · " + server.Host, Margin = new Thickness(8, 0, 0, 0) };
                b.SetResourceReference(StyleProperty, active ? "Btn.Primary" : "Btn");
                if (!active) b.Click += (s, e) => _ = Run(async () =>
                {
                    AccountClient.Forget();
                    await LicenseManager.UseServer(server);
                    if (AccountClient.Reachable == null) await AccountClient.Probe();
                    Say(null);
                });
                ServerChoices.Children.Add(b);
            }
        }

        private void BuildOffers()
        {
            Offers.Children.Clear();
            foreach (var offer in Entitlements.Offers)
            {
                var body = new DockPanel();
                var action = OfferButton(offer);
                action.Margin = new Thickness(0, 14, 0, 0);
                action.HorizontalAlignment = HorizontalAlignment.Stretch;
                DockPanel.SetDock(action, Dock.Bottom);
                body.Children.Add(action);

                var text = new StackPanel();
                var head = new DockPanel();
                var mine = offer.Tier == LicenseManager.Plan;
                if (mine || offer.Recommended)
                {
                    var chip = new Border { Child = Label(mine ? "Votre offre" : "Recommandée", "T.Label"), Margin = new Thickness(8, 0, 0, 0) };
                    chip.SetResourceReference(StyleProperty, "Chip");
                    chip.SetResourceReference(Border.BackgroundProperty, "B.AccentSoft");
                    DockPanel.SetDock(chip, Dock.Right);
                    head.Children.Add(chip);
                }
                head.Children.Add(Label(offer.Name, "T.H2"));
                text.Children.Add(head);

                if (Upgrading(offer))
                {
                    // Déjà Pro : le prix plein barré, puis la différence réellement facturée et la remise accordée.
                    var full = Label(offer.Price, "T.Sub");
                    full.FontSize = 16;
                    full.TextDecorations = TextDecorations.Strikethrough;
                    full.Margin = new Thickness(0, 6, 0, 0);
                    text.Children.Add(full);
                    var line = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 2) };
                    var due = Label(Entitlements.UpgradePrice, "T.Num");
                    due.FontSize = 26;
                    due.VerticalAlignment = VerticalAlignment.Center;
                    line.Children.Add(due);
                    var off = new Border { Child = Label("Remise " + Entitlements.ProDiscount + " · offre Pro", "T.Label"), Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
                    off.SetResourceReference(StyleProperty, "Chip");
                    off.SetResourceReference(Border.BackgroundProperty, "B.AccentSoft");
                    line.Children.Add(off);
                    text.Children.Add(line);
                }
                else
                {
                    var price = Label(offer.Price, "T.Num");
                    price.FontSize = 26;
                    price.Margin = new Thickness(0, 6, 0, 2);
                    text.Children.Add(price);
                }

                var tagline = Label(offer.Tagline, "T.Sub");
                tagline.Margin = new Thickness(0, 0, 0, 10);
                text.Children.Add(tagline);
                foreach (var point in offer.Points) text.Children.Add(Point(point));
                body.Children.Add(text);

                var card = new Border { Child = body, Margin = new Thickness(0, 0, offer.Tier == PlanTier.Ad ? 0 : 10, 0) };
                card.SetResourceReference(StyleProperty, "Glass");
                if (offer.Recommended)
                {
                    card.BorderThickness = new Thickness(2);
                    card.SetResourceReference(Border.BorderBrushProperty, "B.Accent");
                }
                Offers.Children.Add(card);
            }
        }

        private static UIElement Point(string text)
        {
            var line = new DockPanel { Margin = new Thickness(0, 0, 0, 5) };
            var mark = Check();
            mark.Margin = new Thickness(0, 2, 8, 0);
            mark.VerticalAlignment = VerticalAlignment.Top;
            DockPanel.SetDock(mark, Dock.Left);
            line.Children.Add(mark);
            line.Children.Add(Label(text, "T.Body"));
            return line;
        }

        private static TextBlock Check()
        {
            var mark = Label("\uE73E", "T.Icon");
            mark.SetResourceReference(TextBlock.ForegroundProperty, "B.Good");
            mark.FontSize = 13;
            return mark;
        }

        private void BuildCompare()
        {
            Compare.Children.Clear();
            Compare.ColumnDefinitions.Clear();
            Compare.RowDefinitions.Clear();
            Compare.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2.6, GridUnitType.Star) });
            for (var i = 0; i < 4; i++) Compare.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            // Le bandeau derrière la colonne recommandée se pose à la fin, quand le nombre de lignes est connu.
            var row = AddRow();
            string[] titles = { "", "Windows seul", "Gratuite", "Pro", "AD Windows Hosting" };
            for (var c = 1; c < titles.Length; c++)
            {
                var title = Label(titles[c], "T.Label");
                title.HorizontalAlignment = HorizontalAlignment.Center;
                title.TextAlignment = TextAlignment.Center;
                title.FontWeight = FontWeights.SemiBold;
                title.Margin = new Thickness(4, 6, 4, 6);
                Place(title, row, c);
            }

            string group = null;
            foreach (var line in Entitlements.Comparison)
            {
                if (line.Group != group)
                {
                    group = line.Group;
                    var head = Label(group.ToUpperInvariant(), "T.Label");
                    head.Margin = new Thickness(0, 10, 0, 4);
                    Place(head, AddRow(), 0);
                }
                row = AddRow();
                var left = new StackPanel { Margin = new Thickness(0, 5, 8, 5) };
                left.Children.Add(Label(line.Title, "T.Body"));
                left.Children.Add(Label(line.Why, "T.Label"));
                Place(left, row, 0);
                Place(Cell(line.Windows), row, 1);
                Place(Cell(line.Free), row, 2);
                Place(Cell(line.Pro), row, 3);
                Place(Cell(line.Ad), row, 4);

                var rule = new Border { BorderThickness = new Thickness(0, 0, 0, 1), IsHitTestVisible = false };
                rule.SetResourceReference(Border.BorderBrushProperty, "B.Stroke");
                Grid.SetRow(rule, row);
                Grid.SetColumnSpan(rule, 5);
                Compare.Children.Add(rule);
            }

            var band = new Border { CornerRadius = new CornerRadius(8), IsHitTestVisible = false };
            band.SetResourceReference(Border.BackgroundProperty, "B.AccentSoft");
            Grid.SetColumn(band, 3); // Pro, l'offre recommandée
            Grid.SetRowSpan(band, Compare.RowDefinitions.Count);
            Panel.SetZIndex(band, -1);
            Compare.Children.Add(band);
        }

        private int AddRow()
        {
            Compare.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            return Compare.RowDefinitions.Count - 1;
        }

        private void Place(UIElement e, int row, int column)
        {
            Grid.SetRow(e, row);
            Grid.SetColumn(e, column);
            Compare.Children.Add(e);
        }

        private static FrameworkElement Cell(string value)
        {
            TextBlock t;
            if (value == Entitlements.Yes) t = Check();
            else
            {
                t = Label(value == Entitlements.No ? "—" : value, value == Entitlements.No ? "T.Sub" : "T.Label");
                t.TextAlignment = TextAlignment.Center;
            }
            t.HorizontalAlignment = HorizontalAlignment.Center;
            t.VerticalAlignment = VerticalAlignment.Center;
            t.Margin = new Thickness(4, 0, 4, 0);
            return t;
        }

        /// <summary>Le compte a déjà Pro : AD ne coûte que la différence (indicatif, le serveur fixe le montant).</summary>
        private static bool Upgrading(PlanOffer offer) => offer.Tier == PlanTier.Ad && LicenseManager.Plan == PlanTier.Pro;

        private Button OfferButton(PlanOffer offer)
        {
            var b = new Button();
            var plan = LicenseManager.Plan;
            if (offer.Tier == PlanTier.Free || offer.Tier <= plan)
            {
                b.Content = offer.Tier == plan ? "Offre actuelle" : "Incluse";
                b.IsEnabled = false;
                b.SetResourceReference(StyleProperty, "Btn");
            }
            else
            {
                // Le montant affiché n'est qu'indicatif : le serveur fixe le prix, différence comprise.
                b.Content = Upgrading(offer) ? "Passer à " + offer.Name + " · " + Entitlements.UpgradePrice : "Acheter " + offer.Name + " · " + offer.Price;
                b.SetResourceReference(StyleProperty, "Btn.Primary");
                b.Click += (s, e) => _ = Buy(offer);
            }
            return b;
        }

        private static TextBlock Label(string text, string style)
        {
            var t = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap };
            t.SetResourceReference(StyleProperty, style);
            return t;
        }

        private async Task Buy(PlanOffer offer)
        {
            if (!LicenseManager.SignedIn)
            {
                Say("Connectez-vous ou créez un compte pour acheter " + offer.Name + ".");
                EmailBox.Focus();
                EmailBox.BringIntoView();
                return;
            }
            await Run(async () =>
            {
                var error = await LicenseManager.Buy(offer.Tier);
                Say(error ?? "Payez une seule fois dans votre navigateur, sans abonnement, puis actualisez la licence.");
            });
        }

        private bool ReadCredentials(out string email, out string password)
        {
            email = EmailBox.Text.Trim();
            password = PasswordInput.Password;
            if (email.Contains("@") && password.Length > 0) return true;
            Say("Saisissez votre adresse e-mail et votre mot de passe.");
            return false;
        }

        private async void OnSignIn(object s, RoutedEventArgs e)
        {
            if (!ReadCredentials(out var email, out var password)) return;
            await Run(async () =>
            {
                var error = await LicenseManager.SignIn(email, password);
                PasswordInput.Clear();
                Say(error);
                await LoadDevices();
            });
        }

        private async void OnSignUp(object s, RoutedEventArgs e)
        {
            if (!ReadCredentials(out var email, out var password)) return;
            await Run(async () =>
            {
                var r = await AccountClient.SignUp(email, password);
                PasswordInput.Clear();
                // Le serveur répond pareil pour une adresse déjà inscrite : la réponse ne révèle pas qui a un compte.
                Say(r.Ok ? "Si cette adresse est nouvelle, un lien de confirmation vient de lui être envoyé." : AccountClient.Explain(r));
            });
        }

        private async void OnRecover(object s, RoutedEventArgs e)
        {
            var email = EmailBox.Text.Trim();
            if (!email.Contains("@")) { Say("Saisissez d'abord votre adresse e-mail."); return; }
            await Run(async () =>
            {
                var r = await AccountClient.Recover(email);
                Say(r.Ok ? "Si un compte existe pour cette adresse, un lien vient de lui être envoyé." : AccountClient.Explain(r));
            });
        }

        private void OnPasswordKey(object s, KeyEventArgs e)
        {
            if (e.Key == Key.Enter) OnSignIn(s, e);
        }

        private async void OnRenew(object s, RoutedEventArgs e)
        {
            await Run(async () =>
            {
                var error = await LicenseManager.Renew();
                Say(error ?? "Licence à jour.");
            });
        }

        private async void OnSignOut(object s, RoutedEventArgs e)
        {
            await Run(async () =>
            {
                await LicenseManager.SignOut();
                Say(null);
            });
        }

        private async Task LoadDevices()
        {
            if (!LicenseManager.SignedIn) return;
            var rows = await LicenseManager.Devices();
            var mine = LicenseManager.ThisDevice;
            DeviceList.Children.Clear();
            foreach (var row in rows)
            {
                var hash = row.S("device_hash");
                var line = new DockPanel { Margin = new Thickness(0, 4, 0, 0) };
                var free = new Button { Content = "Libérer" };
                free.SetResourceReference(StyleProperty, "Btn.Ghost");
                free.Click += (s, e) => _ = Revoke(hash);
                DockPanel.SetDock(free, Dock.Right);
                line.Children.Add(free);
                var name = row.S("label");
                line.Children.Add(Label(hash == mine ? name + " (cet appareil)" : name, "T.Body"));
                DeviceList.Children.Add(line);
            }
        }

        private async Task Revoke(string device)
        {
            await Run(async () =>
            {
                var error = await LicenseManager.RevokeDevice(device);
                Say(error ?? "Place libérée.");
                await LoadDevices();
            });
        }

        private async Task Run(Func<Task> action)
        {
            if (_busy) return;
            _busy = true;
            SignInBtn.IsEnabled = SignUpBtn.IsEnabled = RecoverBtn.IsEnabled = RenewBtn.IsEnabled = SignOutBtn.IsEnabled = false;
            try { await action(); }
            finally
            {
                _busy = false;
                SignInBtn.IsEnabled = SignUpBtn.IsEnabled = RecoverBtn.IsEnabled = RenewBtn.IsEnabled = SignOutBtn.IsEnabled = true;
            }
        }

        private void Say(string text)
        {
            Feedback.Text = text ?? "";
            Feedback.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
        }
    }
}
