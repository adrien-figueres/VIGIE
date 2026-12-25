using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using Microsoft.Win32;
using Vigie.Core;

namespace Vigie.Views.Pages
{
    /// <summary>
    /// Page du pare-feu. Après chaque changement, l'affichage revient de Windows et non du geste :
    /// un interrupteur qui reste en place prouve que le réglage a été pris.
    /// </summary>
    public partial class FirewallPage : UserControl, IPage
    {
        private const int MaxNamesShown = 8;

        private FwState _state = new FwState();
        private List<FwRule> _rules = new List<FwRule>();
        private ICollectionView _view;
        private List<FwLogLine> _log = new List<FwLogLine>();
        private ICollectionView _logView;
        private FwRule _cur;
        private bool _isNew, _busy, _opened, _logRead, _ipsecRead, _rulesRead;

        public FirewallPage()
        {
            InitializeComponent();
            AdminBanner.Visibility = Elevation.IsAdmin ? Visibility.Collapsed : Visibility.Visible;
        }

        public void OnEnter()
        {
            if (_opened)
            {
                return;
            }
            var sub = Environment.GetCommandLineArgs().FirstOrDefault(a => a.StartsWith("--tab=", StringComparison.Ordinal))?.Substring(6);
            if (sub == "rules")
            {
                Inner.SelectedItem = RulesTab;
            }
            else if (sub == "log")
            {
                Inner.SelectedItem = LogTab;
            }
            else if (sub == "ipsec")
            {
                Inner.SelectedItem = IpsecTab;
            }
            _opened = true;
            _ = Reload();
        }

        public void OnLeave() { }

        private void OnInnerTab(object s, SelectionChangedEventArgs e)
        {
            if (!ReferenceEquals(e.OriginalSource, Inner) || !_opened)
            {
                return;
            }
            if (Inner.SelectedItem == LogTab && !_logRead)
            {
                _ = ReadLog();
            }
            if (Inner.SelectedItem == IpsecTab && !_ipsecRead)
            {
                _ = ReadIpsec();
            }
        }

        private void OnReload(object s, RoutedEventArgs e) => _ = Reload();

        private async Task Reload()
        {
            if (_busy)
            {
                return;
            }
            _busy = true;
            Status.Text = "Lecture du pare-feu…";
            try
            {
                var keep = _cur?.Id;
                var state = Firewall.ReadState();
                var rules = Firewall.ReadRules();
                await Task.WhenAll(state, rules);
                _state = state.Result;
                _rules = rules.Result;
                _rulesRead = true;
                ShowState();
                ShowRules(keep);
                if (Inner.SelectedItem == LogTab)
                {
                    await ReadLog();
                }
                if (Inner.SelectedItem == IpsecTab)
                {
                    await ReadIpsec();
                }
            }
            catch (Exception ex)
            {
                Status.Text = "Pare-feu illisible : " + ex.Message;
            }
            finally
            {
                _busy = false;
            }
        }

        private void ShowState()
        {
            var st = _state;
            ExportBtn.IsEnabled = ImportBtn.IsEnabled = ResetBtn.IsEnabled = st.Available;
            if (!st.Available)
            {
                Status.Text = "Pare-feu indisponible";
                StatusNote.Text = "Windows ne rend pas l'état du pare-feu. Le service BFE ou les cmdlets réseau sont peut-être absents.";
                return;
            }

            var on = st.Profiles.Count(p => p.Enabled);
            var used = st.Profiles.Where(p => p.InUse).Select(p => p.Label).ToList();
            Status.Text = (on == st.Profiles.Count ? "Pare-feu actif sur les " + on + " profils" : on + " profil(s) actif(s) sur " + st.Profiles.Count) +
                (used.Count > 0 ? ", en service : " + string.Join(", ", used) : "");
            var hidden = _rules.Count(r => !r.Known);
            StatusNote.Text = _rules.Count + " règles" + (hidden > 0 ? ", dont " + hidden + " sans détail hors élévation" : "") + ".";

            var notes = new List<string>();
            if (!st.ServiceRunning)
            {
                notes.Add("Le service du pare-feu Windows est arrêté : aucune règle ne s'applique.");
            }
            if (st.OtherProducts.Count > 0)
            {
                notes.Add("Autre pare-feu déclaré à Windows : " + string.Join(", ", st.OtherProducts) + ". Il peut avoir pris la main, et ce qui est réglé ici rester sans effet.");
            }
            if (st.Profiles.Any(p => p.Toggles.Any(t => t.Locked)))
            {
                notes.Add("Une stratégie de groupe impose certains réglages : ils sont grisés, car les changer ici n'aurait aucun effet.");
            }
            if (st.Profiles.Any(p => !p.LocalRules))
            {
                notes.Add("Une stratégie de groupe ignore les règles locales : celles créées ici sont enregistrées, mais ne s'appliquent pas.");
            }
            Notice.Text = string.Join("\n", notes);
            NoticeBanner.Visibility = notes.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

            ProfileCards.ItemsSource = st.Profiles;
            NetworkRows.ItemsSource = st.Networks;
            NoNetwork.Visibility = st.Networks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

            var first = st.Profiles[0];
            LogBlocked.IsChecked = first.LogBlocked;
            LogAllowed.IsChecked = first.LogAllowed;
            LogSize.Text = first.LogSize.ToString(CultureInfo.InvariantCulture);
            LogPath.Text = first.LogFile;
            LogPath.ToolTip = first.LogFile;
        }

        // ---------- Changements ----------

        private static string RemoteWarning() =>
            NetTools.IsRemoteSession() ? "\n\nATTENTION : vous êtes en session à distance, une erreur peut vous couper de cette machine." : "";

        /// <summary>À poser en tête de tout gestionnaire qui modifie le pare-feu.</summary>
        private async Task<bool> Allowed()
        {
            if (Elevation.IsAdmin)
            {
                return true;
            }
            if (await Dlg.Confirm("Droits administrateur requis", "Modifier le pare-feu demande l'élévation. Relancer Vigie en administrateur ?", "Relancer", Risk.Caution))
            {
                Elevate();
            }
            return false;
        }

        private static void Elevate()
        {
            if (!Elevation.Relaunch(Nav.CurrentId))
            {
                Toast.Show("Élévation refusée.", ToastKind.Warn);
            }
        }

        /// <summary>Applique un script, le trace, puis relit tout. Sortie du script en retour, null en cas d'échec.</summary>
        private async Task<string> Apply(string title, string before, string script)
        {
            if (_busy)
            {
                Toast.Show("Lecture en cours, réessayez dans un instant.", ToastKind.Warn);
                return null;
            }
            _busy = true;
            ShResult r;
            try
            {
                r = await Sh.Ps(script);
            }
            finally
            {
                _busy = false;
            }
            return await Done(title, before + "\n\n" + script, r);
        }

        private async Task<string> Done(string title, string detail, ShResult r)
        {
            var error = (r.Err.Trim().Length > 0 ? r.Err : r.Out).Trim();
            Journal.Note(title, detail + (r.Ok ? "" : "\n\n" + error), r.Ok ? JournalLevel.Success : JournalLevel.Error);
            if (r.Ok)
            {
                Toast.Show(title, ToastKind.Success);
            }
            else
            {
                Toast.Show("Échec : " + error, ToastKind.Error);
            }
            await Reload();
            return r.Ok ? r.Out.Trim() : null;
        }

        private void OnElevate(object s, RoutedEventArgs e) => Elevate();

        private void OnConsole(object s, RoutedEventArgs e)
        {
            try
            {
                Process.Start(new ProcessStartInfo(Sh.System32("mmc.exe"), "\"" + Sh.System32("wf.msc") + "\"") { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                Toast.Show("Console indisponible : " + ex.Message, ToastKind.Warn);
            }
        }

        // ---------- Profils et réseaux ----------

        private async void OnToggle(object s, RoutedEventArgs e)
        {
            var box = (CheckBox)s;
            var t = (FwToggle)box.DataContext;
            var on = box.IsChecked == true;
            var title = "Pare-feu, profil " + t.Profile.Label + " : " + t.Label + (on ? " activé" : " désactivé");

            var done = false;
            if (await Allowed())
            {
                var danger = t.Def.Danger(on);
                var inUse = t.Profile.InUse ? "\n\nCe profil est celui du réseau en service." : "";
                if (danger == null || await Dlg.Confirm(title, danger + inUse + RemoteWarning(), "Appliquer", Risk.Danger))
                {
                    await Apply(title, "État avant : " + (t.On ? "activé" : "désactivé"), FwPlan.SetToggle(t.Profile.Name, t.Def, on));
                    done = true;
                }
            }
            // Refus ou abandon : l'interrupteur reprend l'état réel.
            if (!done)
            {
                box.IsChecked = t.On;
            }
        }

        private async void OnExcluded(object s, RoutedEventArgs e)
        {
            var p = (FwProfile)((Button)s).DataContext;
            if (!await Allowed())
            {
                return;
            }
            var names = string.Join(", ", _state.Adapters);
            var text = await Dlg.Prompt("Cartes exclues, profil " + p.Label,
                "Cartes séparées par des virgules, vide pour aucune. Une carte exclue n'est plus filtrée du tout.\nDisponibles : " + names, string.Join(", ", p.Excluded));
            if (text == null)
            {
                return;
            }

            var wanted = text.Split(',').Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
            var unknown = wanted.Where(w => !_state.Adapters.Contains(w, StringComparer.OrdinalIgnoreCase)).ToList();
            if (unknown.Count > 0)
            {
                Toast.Show("Carte inconnue : " + unknown[0], ToastKind.Error);
                return;
            }
            if (wanted.Count > 0 && !await Dlg.Confirm("Exclure du pare-feu", string.Join(", ", wanted) + " ne sera plus filtré sur le profil " + p.Label + "." + RemoteWarning(), "Exclure", Risk.Danger))
            {
                return;
            }

            await Apply("Pare-feu, profil " + p.Label + " : cartes exclues modifiées", "État avant : " + p.ExcludedText, FwPlan.SetExcluded(p.Name, wanted));
        }

        private async void OnCategory(object s, RoutedEventArgs e)
        {
            var box = (CheckBox)s;
            var n = (FwNetwork)box.DataContext;
            var wanted = box.IsChecked == true;
            var done = false;
            if (await Allowed())
            {
                var note = wanted ? "Les règles du profil Privé, plus ouvertes, s'appliqueront à ce réseau." : "Les règles du profil Public, plus fermées, s'appliqueront à ce réseau : partage et découverte peuvent cesser.";
                if (await Dlg.Confirm("Réseau « " + n.Name + " » en " + (wanted ? "privé" : "public"), note + RemoteWarning(), "Appliquer", Risk.Caution))
                {
                    await Apply("Réseau « " + n.Name + " » passé en " + (wanted ? "privé" : "public"), "État avant : " + n.Category, FwPlan.SetCategory(n.Index, wanted));
                    done = true;
                }
            }
            if (!done)
            {
                box.IsChecked = n.Private;
            }
        }

        // ---------- Règles : liste ----------

        private void ShowRules(string keepId)
        {
            var groups = new[] { "Groupe" }.Concat(_rules.Select(r => r.Group).Where(g => g.Length > 0).Distinct().OrderBy(g => g, StringComparer.CurrentCultureIgnoreCase)).ToList();
            var group = FGroup.SelectedItem as string;
            FGroup.ItemsSource = groups;
            FGroup.SelectedItem = groups.Contains(group) ? group : groups[0];

            _view = CollectionViewSource.GetDefaultView(_rules);
            _view.Filter = Match;
            RuleGrid.ItemsSource = _view;
            UpdateCount();

            if (_isNew)
            {
                return;
            }
            RuleGrid.SelectedItem = keepId == null ? null : _rules.FirstOrDefault(r => r.Id == keepId);
            if (RuleGrid.SelectedItem == null)
            {
                ShowRule(null);
            }
        }

        private bool Match(object o)
        {
            var r = (FwRule)o;
            if (FDir.SelectedIndex == 1 && !r.Inbound || FDir.SelectedIndex == 2 && r.Inbound)
            {
                return false;
            }
            if (FAction.SelectedIndex == 1 && r.Blocks || FAction.SelectedIndex == 2 && !r.Blocks)
            {
                return false;
            }
            if (FState.SelectedIndex == 1 && !r.Enabled || FState.SelectedIndex == 2 && r.Enabled)
            {
                return false;
            }
            if (FOrigin.SelectedIndex == 1 && !(r.Local && r.Group.Length == 0))
            {
                return false;
            }
            if (FOrigin.SelectedIndex == 2 && !(r.Local && r.Group.Length > 0))
            {
                return false;
            }
            if (FOrigin.SelectedIndex == 3 && r.Local)
            {
                return false;
            }
            if (FGroup.SelectedIndex > 0 && r.Group != FGroup.SelectedItem as string)
            {
                return false;
            }
            var q = Search.Text.Trim().ToLowerInvariant();
            return q.Length == 0 || r.Haystack.Contains(q);
        }

        private void OnFilter(object s, RoutedEventArgs e)
        {
            if (_view == null)
            {
                return;
            }
            _view.Refresh();
            UpdateCount();
        }

        private void UpdateCount()
        {
            var shown = _view?.Cast<object>().Count() ?? 0;
            RuleCount.Text = shown + " sur " + _rules.Count + " règles. Ctrl+clic pour en sélectionner plusieurs.";
            RulesEmpty.Text = !_rulesRead ? "Lecture des règles…" : _rules.Count == 0 ? "Windows n'a rendu aucune règle." : "Aucune règle ne correspond à ces filtres.";
            RulesEmpty.Visibility = shown == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private List<FwRule> Selected() => RuleGrid.SelectedItems.OfType<FwRule>().ToList();

        private void OnRuleSelected(object s, SelectionChangedEventArgs e)
        {
            var sel = Selected();
            var editable = sel.Where(r => r.Local).ToList();
            EnableBtn.IsEnabled = editable.Any(r => !r.Enabled);
            DisableBtn.IsEnabled = editable.Any(r => r.Enabled);
            DeleteBtn.IsEnabled = editable.Count > 0;
            // Le lien à une application du Store ne se recrée pas : sa copie vaudrait pour tous les programmes.
            CopyBtn.IsEnabled = sel.Count == 1 && sel[0].Known && !sel[0].StoreApp;
            if (sel.Count == 0)
            {
                return;
            }
            _isNew = false;
            ShowRule(sel.Count == 1 ? sel[0] : null, sel.Count);
        }

        private async void OnEnableRules(object s, RoutedEventArgs e) => await SwitchRules(true);
        private async void OnDisableRules(object s, RoutedEventArgs e) => await SwitchRules(false);

        private async Task SwitchRules(bool on)
        {
            if (!await Allowed())
            {
                return;
            }
            var list = Selected().Where(r => r.Local && r.Enabled != on).ToList();
            if (list.Count == 0)
            {
                return;
            }
            if (!on && !await Dlg.Confirm("Désactiver " + Plural(list.Count), Names(list) + "\n\nCe qu'elles autorisent ou bloquent cessera de s'appliquer." + RemoteWarning(), "Désactiver", Risk.Caution))
            {
                return;
            }
            await Apply(Plural(list.Count) + (on ? " activée(s)" : " désactivée(s)"), string.Join("\n", list.Select(r => r.Summary)), FwPlan.Switch(list.Select(r => r.Id), on));
        }

        private async void OnDeleteRules(object s, RoutedEventArgs e)
        {
            if (!await Allowed())
            {
                return;
            }
            var list = Selected().Where(r => r.Local).ToList();
            if (list.Count == 0)
            {
                return;
            }
            var builtin = list.Any(r => r.Group.Length > 0) ? "\n\nCertaines viennent de Windows ou d'une application : désactiver suffit le plus souvent, et seule une réinitialisation les rétablit." : "";
            if (!await Dlg.Confirm("Supprimer " + Plural(list.Count), Names(list) + builtin + RemoteWarning(), "Supprimer", Risk.Danger))
            {
                return;
            }
            await Apply(Plural(list.Count) + " supprimée(s)", string.Join("\n", list.Select(r => r.Summary)), FwPlan.Delete(list.Select(r => r.Id)));
        }

        private static string Plural(int n) => n + (n > 1 ? " règles" : " règle");

        private static string Names(IEnumerable<FwRule> rules)
        {
            var list = rules.Select(r => r.Title).ToList();
            return string.Join("\n", list.Take(MaxNamesShown)) + (list.Count > MaxNamesShown ? "\net " + (list.Count - MaxNamesShown) + " autres" : "");
        }

        // ---------- Règles : formulaire ----------

        private void OnNewRule(object s, RoutedEventArgs e) => StartDraft(FwPlan.Preset("custom"), "Partez d'un modèle, ou remplissez directement.");

        private void OnPreset(object s, RoutedEventArgs e) => StartDraft(FwPlan.Preset((string)((Button)s).Tag), "Partez d'un modèle, ou remplissez directement.");

        private void OnCopyRule(object s, RoutedEventArgs e)
        {
            var c = Selected().FirstOrDefault()?.Clone();
            if (c == null)
            {
                return;
            }
            c.Id = "";
            c.Source = "Local";
            c.Group = "";
            c.Name += " (copie)";
            StartDraft(c, "Copie créée à l'enregistrement. Son groupe et ses restrictions par utilisateur ou par machine ne sont pas repris : vérifiez qu'elle reste assez ciblée.");
        }

        private void StartDraft(FwRule d, string note)
        {
            _isNew = true;
            RuleGrid.SelectedItem = null;
            Inner.SelectedItem = RulesTab;
            FormTitle.Text = "Nouvelle règle";
            FormNote.Text = note;
            Presets.Visibility = Visibility.Visible;
            Form.Visibility = FormBar.Visibility = Visibility.Visible;
            Form.IsEnabled = true;
            SaveBtn.Content = "Créer la règle";
            _cur = d;
            Fill(d);
        }

        private void ShowRule(FwRule r, int count = 0)
        {
            _cur = r;
            Presets.Visibility = Visibility.Collapsed;
            SaveBtn.Content = "Enregistrer";
            if (r == null)
            {
                FormTitle.Text = count > 1 ? count + " règles sélectionnées" : "Sélectionnez une règle";
                FormNote.Text = count > 1 ? "Activer, désactiver et supprimer s'appliquent à toute la sélection." : "Le détail d'une règle s'affiche ici et s'y modifie.";
                Form.Visibility = FormBar.Visibility = Visibility.Collapsed;
                return;
            }

            FormTitle.Text = r.Title;
            var editable = r.Local && r.Known && Elevation.IsAdmin;
            FormNote.Text = string.Join(" ", new[]
            {
                r.OriginText + (r.Group.Length > 0 ? ", groupe " + r.Group : "") + ".",
                r.Local ? null : "Cette règle ne se modifie pas d'ici" + (r.SourceName.Length > 0 && r.SourceName != "ActiveStore" ? " : elle vient de " + r.SourceName + "." : "."),
                r.Known ? null : "Windows n'en donne pas le détail sans élévation.",
                r.Local && r.Known && !Elevation.IsAdmin ? "Consultation seulement, sans droits administrateur." : null
            }.Where(x => x != null));
            Form.Visibility = Visibility.Visible;
            FormBar.Visibility = editable ? Visibility.Visible : Visibility.Collapsed;
            Form.IsEnabled = editable;
            Fill(r);
        }

        private static void Pick(ComboBox box, string tag)
        {
            foreach (ComboBoxItem i in box.Items)
            {
                if ((string)i.Tag == tag)
                {
                    box.SelectedItem = i;
                    return;
                }
            }
            // Valeur que le formulaire ne propose pas : elle reste visible, et n'est réécrite que si l'utilisateur en change.
            var extra = new ComboBoxItem { Content = tag, Tag = tag };
            box.Items.Add(extra);
            box.SelectedItem = extra;
        }

        private static string SelectedTag(ComboBox box) => (box.SelectedItem as ComboBoxItem)?.Tag as string ?? "";

        private void Fill(FwRule r)
        {
            FName.Text = r.Name;
            FDesc.Text = r.Description;
            FEnabled.IsChecked = r.Enabled;
            Pick(FDirBox, r.Inbound ? "In" : "Out");
            Pick(FActionBox, r.Action);
            var profiles = FwPlan.Profiles(r.Profiles);
            FDomain.IsChecked = profiles == "Any" || profiles.Contains("Domain");
            FPrivate.IsChecked = profiles == "Any" || profiles.Contains("Private");
            FPublic.IsChecked = profiles == "Any" || profiles.Contains("Public");

            var named = r.Protocol == "Any" || FwPlan.HasPorts(r.Protocol) || FwPlan.IsIcmp(r.Protocol);
            Pick(FProto, named ? r.Protocol : "Num");
            FProtoNum.Text = named ? "" : r.Protocol;
            FLocalPort.Text = r.LocalPort;
            FRemotePort.Text = r.RemotePort;
            FIcmp.Text = r.Icmp;
            FLocalAddr.Text = r.LocalAddress;
            FRemoteAddr.Text = r.RemoteAddress;
            FProgram.Text = r.Program;
            FPackage.Text = "Limitée à une application du Store, même si le programme indique Any.";
            FPackage.Visibility = r.StoreApp ? Visibility.Visible : Visibility.Collapsed;
            FService.Text = r.Service;
            Pick(FIface, r.InterfaceType);
            Pick(FEdge, r.Edge);
            Pick(FSecure, SecureTag(r));
            ShowFields();
        }

        private void OnFormChoice(object s, SelectionChangedEventArgs e) => ShowFields();

        private void ShowFields()
        {
            if (Form == null)
            {
                return;
            }
            var p = SelectedTag(FProto);
            FProtoNum.Visibility = p == "Num" ? Visibility.Visible : Visibility.Collapsed;
            PortFields.Visibility = FwPlan.HasPorts(p) ? Visibility.Visible : Visibility.Collapsed;
            IcmpFields.Visibility = FwPlan.IsIcmp(p) ? Visibility.Visible : Visibility.Collapsed;
            EdgeFields.Visibility = SelectedTag(FDirBox) == "In" ? Visibility.Visible : Visibility.Collapsed;
        }

        private FwRule ReadForm()
        {
            var d = _cur.Clone();
            d.Name = FName.Text.Trim();
            d.Description = FDesc.Text.Trim();
            d.Enabled = FEnabled.IsChecked == true;
            d.Inbound = SelectedTag(FDirBox) == "In";
            d.Action = SelectedTag(FActionBox);
            d.Profiles = FwPlan.Profiles(string.Join(",", new[] { FDomain.IsChecked == true ? "Domain" : null, FPrivate.IsChecked == true ? "Private" : null, FPublic.IsChecked == true ? "Public" : null }.Where(x => x != null)));
            if (FDomain.IsChecked != true && FPrivate.IsChecked != true && FPublic.IsChecked != true)
            {
                d.Profiles = "";
            }
            d.Protocol = FwPlan.Protocol(SelectedTag(FProto) == "Num" ? FProtoNum.Text : SelectedTag(FProto));
            d.LocalPort = FwPlan.List(FLocalPort.Text);
            d.RemotePort = FwPlan.List(FRemotePort.Text);
            d.Icmp = FwPlan.List(FIcmp.Text);
            d.LocalAddress = FwPlan.List(FLocalAddr.Text);
            d.RemoteAddress = FwPlan.List(FRemoteAddr.Text);
            d.Program = FProgram.Text.Trim().Length > 0 ? FProgram.Text.Trim() : "Any";
            d.Service = FService.Text.Trim().Length > 0 ? FService.Text.Trim() : "Any";
            d.InterfaceType = SelectedTag(FIface);
            d.Edge = SelectedTag(FEdge);
            var secure = SelectedTag(FSecure);
            if (secure != SecureTag(_cur))
            {
                d.Auth = secure == "None" ? "NotRequired" : "Required";
                d.Encrypt = secure == "Crypt" ? "Required" : "NotRequired";
            }
            return d;
        }

        private static string SecureTag(FwRule r) => r.Encrypt != "NotRequired" ? "Crypt" : r.Auth != "NotRequired" ? "Auth" : "None";

        private void OnBrowseProgram(object s, RoutedEventArgs e)
        {
            var dlg = new OpenFileDialog { Filter = "Programmes (*.exe)|*.exe|Tous les fichiers (*.*)|*.*", Title = "Choisir un programme" };
            if (dlg.ShowDialog() == true)
            {
                FProgram.Text = dlg.FileName;
            }
        }

        private void OnCancelRule(object s, RoutedEventArgs e)
        {
            var again = Selected().FirstOrDefault();
            _isNew = false;
            ShowRule(again, Selected().Count);
        }

        private async void OnSaveRule(object s, RoutedEventArgs e)
        {
            if (_cur == null || !await Allowed())
            {
                return;
            }
            var d = ReadForm();
            var before = _isNew ? null : _cur;
            var error = FwPlan.Check(d, before);
            if (error != null)
            {
                Toast.Show(error, ToastKind.Error);
                return;
            }

            var script = _isNew ? FwPlan.Create(d) : FwPlan.Update(_cur, d);
            if (script == null)
            {
                Toast.Show("Rien n'a changé.", ToastKind.Info);
                return;
            }

            var alert = FwPlan.Alert(d, NetTools.IsRemoteSession());
            if (alert != null && !await Dlg.Confirm(_isNew ? "Créer cette règle" : "Modifier cette règle", alert + RemoteWarning(), _isNew ? "Créer" : "Enregistrer", Risk.Danger))
            {
                return;
            }

            var title = _isNew ? "Règle créée : " + d.Name : "Règle modifiée : " + d.Name;
            var output = await Apply(title, _isNew ? d.Summary : "État avant :\n" + _cur.Summary, script);
            if (output == null)
            {
                return;
            }

            var id = _isNew ? output.Split('\n').LastOrDefault()?.Trim() : _cur.Id;
            _isNew = false;
            var saved = _rules.FirstOrDefault(r => r.Id == id);
            if (saved == null)
            {
                ShowRule(null);
                return;
            }
            ClearFilters(saved);
            RuleGrid.SelectedItem = saved;
            RuleGrid.ScrollIntoView(saved);
        }

        // La règle qu'on vient d'écrire doit se voir, même si elle sort des filtres posés.
        private void ClearFilters(FwRule r)
        {
            if (_view.Cast<object>().Contains(r))
            {
                return;
            }
            Search.Text = "";
            FDir.SelectedIndex = FAction.SelectedIndex = FState.SelectedIndex = FOrigin.SelectedIndex = FGroup.SelectedIndex = 0;
        }

        // ---------- Journal ----------

        private async Task ReadLog()
        {
            _logRead = true;
            LogEmpty.Text = "Lecture du journal…";
            LogEmpty.Visibility = Visibility.Visible;
            var file = _state.Profiles.FirstOrDefault()?.LogFile;
            if (string.IsNullOrEmpty(file))
            {
                LogEmpty.Text = "Chemin du journal inconnu.";
                return;
            }

            var read = await Firewall.ReadLog(file);
            _log = read.Lines;
            _logView = CollectionViewSource.GetDefaultView(_log);
            _logView.Filter = LogMatch;
            LogGrid.ItemsSource = _logView;
            ShowLogState(read.Problem);
        }

        private bool LogMatch(object o)
        {
            var l = (FwLogLine)o;
            if (LogDrops.IsChecked == true && !l.Dropped)
            {
                return false;
            }
            var q = LogSearch.Text.Trim().ToLowerInvariant();
            return q.Length == 0 || l.Haystack.Contains(q);
        }

        private void OnLogFilter(object s, RoutedEventArgs e)
        {
            if (_logView == null)
            {
                return;
            }
            _logView.Refresh();
            ShowLogState(null);
        }

        private void ShowLogState(string problem)
        {
            var shown = _logView?.Cast<object>().Count() ?? 0;
            LogCount.Text = shown + " sur " + _log.Count + " événements récents";
            LogEmpty.Text = problem ?? (_log.Count == 0 ? "Journal vide. Windows n'écrit que si la consignation est activée." : "Aucun événement ne correspond.");
            LogEmpty.Visibility = shown == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void OnLogReload(object s, RoutedEventArgs e) => _ = ReadLog();

        private void OnLogSelected(object s, SelectionChangedEventArgs e) => FromLogBtn.IsEnabled = LogGrid.SelectedItem is FwLogLine;

        private void OnFromLog(object s, RoutedEventArgs e)
        {
            if (LogGrid.SelectedItem is FwLogLine l)
            {
                StartDraft(FwPlan.FromLog(l), "Brouillon tiré du journal : vérifiez-le, rien n'est appliqué avant Créer la règle.");
            }
        }

        private async void OnLogging(object s, RoutedEventArgs e)
        {
            if (!await Allowed())
            {
                return;
            }
            if (!int.TryParse(LogSize.Text.Trim(), out var size) || size < 1 || size > 32767)
            {
                Toast.Show("Taille entre 1 et 32767 Ko.", ToastKind.Error);
                return;
            }
            var first = _state.Profiles.FirstOrDefault();
            await Apply("Consignation du pare-feu modifiée",
                first == null ? "" : "État avant : blocages " + first.LogBlocked + ", autorisations " + first.LogAllowed + ", " + first.LogSize + " Ko",
                FwPlan.SetLogging(LogBlocked.IsChecked == true, LogAllowed.IsChecked == true, size));
        }

        // ---------- IPsec ----------

        private async Task ReadIpsec()
        {
            _ipsecRead = true;
            var rows = await Firewall.ReadIpsec();
            IpsecGrid.ItemsSource = rows;
            IpsecEmpty.Text = "Aucune règle de sécurité de connexion.";
            IpsecEmpty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private List<FwIpsecRule> IpsecSelected() => IpsecGrid.SelectedItems.OfType<FwIpsecRule>().Where(r => r.Local).ToList();

        private void OnIpsecSelected(object s, SelectionChangedEventArgs e)
        {
            var sel = IpsecSelected();
            IpsecOn.IsEnabled = sel.Any(r => !r.Enabled);
            IpsecOff.IsEnabled = sel.Any(r => r.Enabled);
            IpsecDel.IsEnabled = sel.Count > 0;
        }

        private async void OnIpsecEnable(object s, RoutedEventArgs e) => await SwitchIpsec(true);
        private async void OnIpsecDisable(object s, RoutedEventArgs e) => await SwitchIpsec(false);

        private async Task SwitchIpsec(bool on)
        {
            if (!await Allowed())
            {
                return;
            }
            var list = IpsecSelected().Where(r => r.Enabled != on).ToList();
            if (list.Count == 0)
            {
                return;
            }
            if (!await Dlg.Confirm((on ? "Activer " : "Désactiver ") + Plural(list.Count) + " IPsec", string.Join("\n", list.Select(r => r.Name).Take(MaxNamesShown)) + "\n\nLes connexions entre machines qui en dépendent peuvent s'interrompre." + RemoteWarning(), "Appliquer", Risk.Caution))
            {
                return;
            }
            await Apply("IPsec : " + Plural(list.Count) + (on ? " activée(s)" : " désactivée(s)"), string.Join("\n", list.Select(r => r.Name)), FwPlan.SwitchIpsec(list.Select(r => r.Id), on));
        }

        private async void OnIpsecDelete(object s, RoutedEventArgs e)
        {
            if (!await Allowed())
            {
                return;
            }
            var list = IpsecSelected();
            if (list.Count == 0)
            {
                return;
            }
            if (!await Dlg.Confirm("Supprimer " + Plural(list.Count) + " IPsec", string.Join("\n", list.Select(r => r.Name).Take(MaxNamesShown)) + RemoteWarning(), "Supprimer", Risk.Danger))
            {
                return;
            }
            await Apply("IPsec : " + Plural(list.Count) + " supprimée(s)", string.Join("\n", list.Select(r => r.Name + ", " + r.Mode + ", " + r.InSecurity + " / " + r.OutSecurity)), FwPlan.DeleteIpsec(list.Select(r => r.Id)));
        }

        // ---------- Sauvegarde ----------

        private static string AskSavePath(string title, string name)
        {
            var dlg = new SaveFileDialog { Title = title, Filter = "Pare-feu Windows (*.wfw)|*.wfw", DefaultExt = "wfw", FileName = name + DateTime.Now.ToString("-yyyyMMdd-HHmm") + ".wfw" };
            return dlg.ShowDialog() == true ? dlg.FileName : null;
        }

        /// <summary>netsh refuse d'écraser : la boîte de dialogue a déjà fait confirmer le remplacement.</summary>
        private static async Task<bool> Backup(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch (Exception ex)
            {
                Toast.Show("Fichier non remplaçable : " + ex.Message, ToastKind.Error);
                return false;
            }
            var r = await Firewall.Export(path);
            Journal.Note("Pare-feu sauvegardé", path + (r.Ok ? "" : "\n\n" + (r.Err + r.Out).Trim()), r.Ok ? JournalLevel.Success : JournalLevel.Error);
            if (!r.Ok)
            {
                Toast.Show("Sauvegarde impossible, rien n'a été modifié.", ToastKind.Error);
            }
            return r.Ok;
        }

        private async void OnExport(object s, RoutedEventArgs e)
        {
            if (!Elevation.IsAdmin)
            {
                Toast.Show("netsh n'exporte la configuration qu'en administrateur.", ToastKind.Warn);
                return;
            }
            var path = AskSavePath("Sauvegarder le pare-feu", "pare-feu");
            if (path != null && await Backup(path))
            {
                Toast.Show("Pare-feu sauvegardé.", ToastKind.Success);
            }
        }

        private async void OnImport(object s, RoutedEventArgs e)
        {
            if (!await Allowed())
            {
                return;
            }
            var open = new OpenFileDialog { Title = "Restaurer le pare-feu", Filter = "Pare-feu Windows (*.wfw)|*.wfw" };
            if (open.ShowDialog() != true)
            {
                return;
            }
            if (!await Dlg.Confirm("Restaurer le pare-feu", "Toute la configuration actuelle, règles comprises, sera remplacée par celle de :\n" + open.FileName +
                "\n\nN'utilisez qu'un fichier de confiance : il peut ouvrir ce poste. Choisissez ensuite où garder l'état actuel." + RemoteWarning(), "Continuer", Risk.Danger))
            {
                return;
            }

            var keep = AskSavePath("Garder l'état actuel avant de restaurer", "pare-feu-avant-restauration");
            if (keep == null || !await Backup(keep))
            {
                return;
            }
            await Done("Pare-feu restauré", open.FileName + "\nÉtat précédent : " + keep, await Firewall.Import(open.FileName));
        }

        private async void OnReset(object s, RoutedEventArgs e)
        {
            if (!await Allowed())
            {
                return;
            }
            if (!await Dlg.Confirm("Réinitialiser le pare-feu", "Les réglages d'origine de Windows reviennent, et toutes les règles ajoutées disparaissent, celles de vos applications comprises : elles vous redemanderont l'accès.\n\nChoisissez ensuite où garder l'état actuel." + RemoteWarning(), "Continuer", Risk.Danger))
            {
                return;
            }

            var keep = AskSavePath("Garder l'état actuel avant de réinitialiser", "pare-feu-avant-reinitialisation");
            if (keep == null || !await Backup(keep))
            {
                return;
            }
            await Done("Pare-feu réinitialisé", "État précédent : " + keep, await Firewall.Reset());
        }
    }
}
