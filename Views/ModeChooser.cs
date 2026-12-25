using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Vigie.Core;
using Vigie.Core.Ad;
using Vigie.Views.Pages;

namespace Vigie.Views
{
    /// <summary>
    /// Choix du mode, posé par-dessus la fenêtre : au premier lancement, puis à chaque clic sur le bouton de mode.
    /// Au premier lancement, il n'y a pas d'annulation possible : un mode doit être choisi.
    /// </summary>
    internal sealed class ModeChooser : Grid
    {
        private readonly Action<AppMode> _picked;

        public ModeChooser(bool firstRun, Action<AppMode> picked)
        {
            _picked = picked;
            SetResourceReference(BackgroundProperty, "B.Overlay");
            if (!firstRun)
            {
                MouseDown += (s, e) =>
                {
                    if (e.Source == this)
                    {
                        Close();
                    }
                };
            }

            var body = new StackPanel();
            body.Children.Add(PanelKit.Head(firstRun ? "Comment allez-vous utiliser Vigie ?" : "Changer de mode"));
            body.Children.Add(PanelKit.Note("Le choix est gardé dans les réglages et se change à tout moment avec le bouton de mode, en haut à gauche. "
                + "Les deux modes partagent le même Vigie et les mêmes réglages."));

            var cards = new System.Windows.Controls.Primitives.UniformGrid { Columns = 2 };
            cards.Children.Add(Card(AppMode.Poste, "", "Poste de travail",
                "Santé, diagnostic, nettoyage, disques, virtualisation, réseau et sécurité de cette machine."));
            cards.Children.Add(Card(AppMode.Domaine, "", "Serveur Active Directory",
                "Un Vigie dédié au domaine : contrôleurs, comptes, groupes, UO, stratégies de groupe et scripts déployés sur les postes. "
                + "Les modules utiles au serveur (réseau, système, pare-feu, sécurité, journaux) restent à portée."));
            body.Children.Add(cards);

            if (!firstRun)
            {
                body.Children.Add(new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Children = { PanelKit.Knob("Fermer", (s, e) => Close(), "Btn", 14) }
                });
            }

            var frame = new Border { Width = 640, VerticalAlignment = VerticalAlignment.Center, Padding = new Thickness(22), Child = body };
            frame.SetResourceReference(StyleProperty, "Glass");
            frame.SetResourceReference(Border.BackgroundProperty, "B.Bg");
            Children.Add(frame);

            Focusable = true;
            Loaded += (s, e) => Focus();
            if (!firstRun)
            {
                KeyDown += (s, e) =>
                {
                    if (e.Key == Key.Escape)
                    {
                        Close();
                    }
                };
            }
        }

        private Button Card(AppMode mode, string glyph, string title, string text)
        {
            // Le mode AD n'a de sens que sur un poste du domaine, ouvert avec un compte du domaine qui a les droits d'administrateur.
            var blocked = mode == AppMode.Domaine ? AdCompat.Why : null;
            var current = Nav.ModeChosen && Nav.Mode == mode;
            var content = new StackPanel { Margin = new Thickness(4), VerticalAlignment = VerticalAlignment.Top };
            var icon = new TextBlock { Text = glyph, FontSize = 26, Margin = new Thickness(0, 0, 0, 8) };
            icon.SetResourceReference(StyleProperty, "T.Icon");
            icon.SetResourceReference(TextBlock.ForegroundProperty, "B.Accent");
            content.Children.Add(icon);
            content.Children.Add(PanelKit.Head(title));
            content.Children.Add(PanelKit.Note(text, "T.Body", 6));
            if (blocked != null)
            {
                content.Children.Add(PanelKit.Note(AdCompat.Label + " : " + blocked, "T.Label", 10));
            }
            else if (current)
            {
                content.Children.Add(PanelKit.Note("Mode actuel", "T.Label", 10));
            }

            var b = new Button
            {
                Content = content,
                Padding = new Thickness(14),
                Margin = new Thickness(mode == AppMode.Poste ? 0 : 6, 14, mode == AppMode.Poste ? 6 : 0, 0),
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Top
            };
            b.SetResourceReference(StyleProperty, current ? "Btn.Primary" : "Btn");
            if (blocked != null && !current)
            {
                b.IsEnabled = false;
                b.ToolTip = AdCompat.Label + " : " + blocked;
                ToolTipService.SetShowOnDisabled(b, true);
            }
            b.Click += (s, e) =>
            {
                Close();
                _picked(mode);
            };
            return b;
        }

        private void Close() => (Parent as Panel)?.Children.Remove(this);
    }
}
