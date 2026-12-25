using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace Vigie.Core
{
    public enum AppClass { Remove, Optional, Keep, Protected }

    public sealed class AppInfo
    {
        public string Pattern, Name, Desc;
        public AppClass Class;
        /// <summary>Pure publicité ou préinstallation : retenue dès le préréglage Sobre.</summary>
        public bool Light;
    }

    /// <summary>Une valeur de registre avec son état « appliqué » et son état d'origine (null : la valeur n'existe pas par défaut).</summary>
    public sealed class RegValue
    {
        public RegistryHive Hive;
        public string Path, Name;
        public RegistryValueKind Kind = RegistryValueKind.DWord;
        public object On, Off;
        /// <summary>Au retour, supprimer cette clé entière au lieu de la valeur.</summary>
        public string DeleteKey;

        public string Label => (Hive == RegistryHive.LocalMachine ? "HKLM\\" : "HKCU\\") + Path + " : " + (Name.Length == 0 ? "(par défaut)" : Name);
    }

    public enum TweakState { Unknown, Default, Partial, Applied }
    public enum TweakRestart { None, Explorer, Reboot }
    public enum TweakImpact { None, Low, Check }

    /// <summary>Ce qui change concrètement, pour un réglage ou un service.</summary>
    public sealed class TweakEffect
    {
        public TweakImpact Impact;
        public string On, Lose;
        /// <summary>Précision sur le redémarrage, quand la règle générale ne suffit pas.</summary>
        public string When;

        public string ImpactLabel => Impact == TweakImpact.None ? "Impact : aucun" : Impact == TweakImpact.Low ? "Impact : faible" : "À vérifier";
    }

    public sealed class Tweak
    {
        public string Id, Title, Desc, Group;
        /// <summary>1 Sobre, 2 Équilibré, 3 Radical, 0 préférence personnelle jamais cochée par un préréglage.</summary>
        public int Level;
        public TweakRestart Restart;
        public RegValue[] Values = new RegValue[0];
        /// <summary>Tâches planifiées (chemin complet) à désactiver.</summary>
        public string[] Tasks = new string[0];
        /// <summary>Commandes complémentaires, après l'écriture registre.</summary>
        public string PsApply, PsRevert;

        public bool Admin => Tasks.Length > 0 || Values.Any(v => v.Hive == RegistryHive.LocalMachine);
        public string Scope => Tasks.Length > 0 ? "Tâches" : Admin ? "HKLM" : "HKCU";

        public TweakEffect Effect => DebloatCatalog.Effects[Id];

        public string Undo => Tasks.Length > 0
            ? "Oui : Annuler réactive les tâches, même une qui aurait été désactivée avant Vigie."
            : "Oui : Annuler remet la valeur d'origine de Windows, pas une éventuelle valeur personnalisée antérieure.";

        public string RestartText => Effect.When
            ?? (Restart == TweakRestart.Reboot ? "Oui : prend effet au prochain redémarrage de Windows."
                : Restart == TweakRestart.Explorer ? "Redémarrer l'Explorateur : Vigie propose le bouton après le changement."
                : Admin ? "Pas en principe : certaines stratégies ne sont relues qu'au redémarrage."
                : "Non : effet immédiat, ou à la prochaine ouverture de l'application concernée.");
    }

    public sealed class SvcInfo
    {
        public string Name, Title, Desc;
        /// <summary>Type de démarrage d'origine, tel que le connaît Set-Service, ou Delayed pour le démarrage différé.</summary>
        public string Origin;
        public int Level;
        public TweakEffect Effect => DebloatCatalog.ServiceEffects[Name];
        public string Undo => Origin == "Disabled"
            ? "Sans objet : ce service est désactivé d'origine."
            : "Oui : Rétablir remet le démarrage « " + OriginLabel + " ». Le service n'est pas relancé par ce bouton.";
        public string RestartText => "Non : le service est arrêté tout de suite. Son retour à l'état normal peut demander un redémarrage.";

        public string OriginLabel => Origin == "Delayed" ? "Automatique (différé)" : Origin == "Automatic" ? "Automatique" : Origin == "Manual" ? "Manuel" : "Désactivé";
    }

    public static class DebloatCatalog
    {
        public const string GroupTelemetry = "Télémétrie", GroupAi = "IA et Copilot", GroupAds = "Publicités et suggestions",
            GroupSearch = "Recherche", GroupTaskbar = "Barre des tâches et menu Démarrer", GroupExplorer = "Explorateur",
            GroupUpdates = "Mises à jour", GroupPerf = "Performances";

        public static readonly string[] Groups = { GroupTelemetry, GroupAi, GroupAds, GroupSearch, GroupTaskbar, GroupExplorer, GroupUpdates, GroupPerf };

        // ===== Liste de protection =====
        // Le suffixe * vaut préfixe. Ces paquets ne sont jamais retirables, quel que soit le préréglage.
        private static readonly string[] Protected =
        {
            "Microsoft.WindowsStore", "Microsoft.StorePurchaseApp", "Microsoft.DesktopAppInstaller", "Microsoft.Winget.Source",
            "Microsoft.VCLibs*", "Microsoft.NET.*", "Microsoft.UI.Xaml*", "Microsoft.WindowsAppRuntime*",
            "MicrosoftCorporationII.WinAppRuntime*", "Microsoft.Services.Store*", "Microsoft.DirectXRuntime", "Microsoft.Advertising.Xaml",
            "Microsoft.SecHealthUI", "Microsoft.Windows.ShellExperienceHost", "Microsoft.Windows.StartMenuExperienceHost",
            "Microsoft.AAD.BrokerPlugin", "Microsoft.AccountsControl", "Microsoft.LockApp", "Microsoft.Win32WebViewHost",
            "windows.immersivecontrolpanel", "MicrosoftWindows.Client.*", "Microsoft.MicrosoftEdge*", "Microsoft.WidgetsPlatformRuntime",
            "Microsoft.LanguageExperiencePack*", "Microsoft.Ink.Handwriting*", "Microsoft.Windows.CloudExperienceHost",
            "Microsoft.Windows.ContentDeliveryManager", "Microsoft.CredDialogHost", "Windows.PrintDialog", "Windows.CBSPreview"
        };

        public static bool IsProtected(string name, bool nonRemovable, bool framework, bool resource, string signature)
        {
            if (nonRemovable || framework || resource)
            {
                return true;
            }
            if (string.Equals(signature, "System", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            return Protected.Any(p => Matches(p, name));
        }

        private static bool Matches(string pattern, string name)
            => pattern.EndsWith("*", StringComparison.Ordinal)
                ? name.StartsWith(pattern.Substring(0, pattern.Length - 1), StringComparison.OrdinalIgnoreCase)
                : string.Equals(pattern, name, StringComparison.OrdinalIgnoreCase);

        public static AppInfo Find(string name)
            => Apps.FirstOrDefault(a => !a.Pattern.EndsWith("*", StringComparison.Ordinal) && string.Equals(a.Pattern, name, StringComparison.OrdinalIgnoreCase))
               ?? Apps.FirstOrDefault(a => a.Pattern.EndsWith("*", StringComparison.Ordinal) && Matches(a.Pattern, name));

        private static AppInfo R(string p, string n, string d, bool light = true) => new AppInfo { Pattern = p, Name = n, Desc = d, Class = AppClass.Remove, Light = light };
        private static AppInfo O(string p, string n, string d) => new AppInfo { Pattern = p, Name = n, Desc = d, Class = AppClass.Optional };
        private static AppInfo K(string p, string n, string d) => new AppInfo { Pattern = p, Name = n, Desc = d, Class = AppClass.Keep };

        public static readonly IReadOnlyList<AppInfo> Apps = new[]
        {
            // Actualités et services Microsoft grand public
            R("Clipchamp.Clipchamp", "Clipchamp", "Montage vidéo en ligne préinstallé, lié à un compte Microsoft."),
            R("Microsoft.BingNews", "Actualités (Bing)", "Fil d'actualités financé par la publicité."),
            R("Microsoft.BingWeather", "Météo (Bing)", "Météo avec encarts publicitaires."),
            R("Microsoft.BingFinance", "Finance (Bing)", "Cours de bourse, application abandonnée par Microsoft."),
            R("Microsoft.BingSports", "Sports (Bing)", "Résultats sportifs, application abandonnée par Microsoft."),
            R("Microsoft.BingTranslator", "Traducteur (Bing)", "Traducteur hors ligne, rarement utilisé."),
            R("Microsoft.BingSearch", "Recherche Bing", "Composant de recherche Bing pour le menu Démarrer et les widgets.", false),
            R("Microsoft.News", "Microsoft News", "Ancienne application d'actualités."),
            R("Microsoft.MicrosoftSolitaireCollection", "Solitaire Collection", "Jeux de cartes avec publicité et abonnement."),
            R("Microsoft.People", "Contacts", "Carnet d'adresses hérité, remplacé par Outlook."),
            R("Microsoft.WindowsMaps", "Cartes", "Cartographie Windows, plus maintenue par Microsoft."),
            R("MSTeams", "Teams (grand public)", "Client Teams personnel, distinct du Teams professionnel géré par l'entreprise.", false),
            R("MicrosoftTeams", "Teams (ancien client)", "Ancien client Teams personnel intégré à Windows 11."),
            R("Microsoft.Copilot", "Copilot", "Application Copilot, simple enveloppe web.", false),
            R("Microsoft.Windows.Ai.Copilot.Provider", "Fournisseur Copilot", "Module reliant Copilot au système.", false),
            R("Microsoft.OutlookForWindows", "Outlook (nouveau)", "Nouveau client de messagerie web, à retirer si Outlook classique ou un autre client est utilisé.", false),
            R("microsoft.windowscommunicationsapps", "Courrier et Calendrier", "Applications remplacées par le nouvel Outlook, retirées du support.", false),
            R("Microsoft.WindowsFeedbackHub", "Hub de commentaires", "Envoi de retours à Microsoft."),
            R("Microsoft.GetHelp", "Obtenir de l'aide", "Assistant d'aide en ligne."),
            R("Microsoft.Getstarted", "Conseils", "Astuces d'accueil et promotion des services Microsoft."),
            R("Microsoft.MicrosoftOfficeHub", "Microsoft 365 (Office)", "Portail et publicité pour l'abonnement Microsoft 365, sans lien avec Office installé."),
            R("Microsoft.Office.OneNote", "OneNote pour Windows 10", "Version UWP abandonnée de OneNote.", false),
            R("Microsoft.Office.Sway", "Sway", "Présentations en ligne."),
            R("Microsoft.MixedReality.Portal", "Portail de réalité mixte", "Inutile sans casque Windows Mixed Reality."),
            R("Microsoft.Microsoft3DViewer", "Visionneuse 3D", "Visionneuse de modèles 3D, abandonnée."),
            R("Microsoft.MSPaint", "Paint 3D", "Éditeur 3D abandonné. Le Paint classique est un autre paquet."),
            R("Microsoft.Print3D", "Print 3D", "Préparation d'impression 3D, abandonnée."),
            R("Microsoft.SkypeApp", "Skype", "Service fermé par Microsoft en 2025."),
            R("Microsoft.Messaging", "Messages", "Application de messagerie abandonnée."),
            R("Microsoft.OneConnect", "Forfaits mobiles", "Achat de forfaits de données, abandonné."),
            R("Microsoft.Wallet", "Portefeuille", "Moyens de paiement Microsoft, abandonné."),
            R("Microsoft.549981C3F5F10", "Cortana", "Assistant retiré du support par Microsoft."),
            R("Microsoft.ZuneVideo", "Films et TV", "Boutique et lecteur vidéo, retiré de la vente."),
            R("Microsoft.Windows.DevHome", "Dev Home", "Tableau de bord développeur, abandonné par Microsoft.", false),
            R("Microsoft.StartExperiencesApp", "Expériences du menu Démarrer", "Suggestions et contenus promus du menu Démarrer.", false),
            // Xbox : retirés en Équilibré. À garder sur un poste de jeu.
            R("Microsoft.XboxApp", "Console Xbox (ancienne)", "Ancienne application compagnon Xbox.", false),
            O("Microsoft.GamingApp", "Xbox", "Application Xbox et Game Pass, à garder pour les jeux du Microsoft Store."),
            R("Microsoft.Xbox.TCUI", "Xbox TCUI", "Interface de profil et d'amis Xbox dans les jeux.", false),
            R("Microsoft.XboxGameOverlay", "Xbox Game Overlay", "Surcouche de jeu Xbox.", false),
            R("Microsoft.XboxGamingOverlay", "Xbox Game Bar", "Barre de jeu Win+G, capture et réglages en jeu.", false),
            R("Microsoft.XboxSpeechToTextOverlay", "Xbox Synthèse vocale", "Transcription vocale des discussions de jeu.", false),
            O("Microsoft.XboxIdentityProvider", "Xbox Identity Provider", "Connexion Xbox Live, indispensable à certains jeux du Store."),
            R("Microsoft.XboxGameCallableUI", "Xbox Game UI", "Fenêtres système Xbox appelées par les jeux.", false),
            // Offres tierces préinstallées
            R("SpotifyAB.SpotifyMusic", "Spotify", "Installé par promotion. À garder si le compte est utilisé."),
            R("Disney.37853FC22B2CE", "Disney+", "Raccourci d'installation promotionnel."),
            R("22364Disney.ESPN*", "ESPN", "Offre promotionnelle."),
            R("BytedancePte.Ltd.TikTok", "TikTok", "Offre promotionnelle."),
            R("king.com.CandyCrushSaga", "Candy Crush Saga", "Jeu promotionnel avec achats intégrés."),
            R("king.com.CandyCrushSodaSaga", "Candy Crush Soda Saga", "Jeu promotionnel avec achats intégrés."),
            R("king.com.CandyCrushFriends", "Candy Crush Friends", "Jeu promotionnel avec achats intégrés."),
            R("king.com.BubbleWitch3Saga", "Bubble Witch 3", "Jeu promotionnel avec achats intégrés."),
            R("king.com.FarmHeroesSaga", "Farm Heroes Saga", "Jeu promotionnel avec achats intégrés."),
            R("Facebook.Facebook", "Facebook", "Offre promotionnelle."),
            R("Facebook.InstagramBeta", "Instagram", "Offre promotionnelle."),
            R("4DF9E0F8.Netflix", "Netflix", "Offre promotionnelle."),
            R("AmazonVideo.PrimeVideo", "Prime Video", "Offre promotionnelle."),
            R("Amazon.com.Amazon", "Amazon", "Raccourci promotionnel."),
            R("5319275A.WhatsAppDesktop", "WhatsApp", "Offre promotionnelle. À garder si elle est utilisée.", false),
            R("7EE7776C.LinkedInforWindows", "LinkedIn", "Offre promotionnelle."),
            R("2414FC7A.Viber", "Viber", "Offre promotionnelle."),
            R("A278AB0D.MarchofEmpires", "March of Empires", "Jeu promotionnel."),
            R("A278AB0D.DisneyMagicKingdoms", "Disney Magic Kingdoms", "Jeu promotionnel."),
            R("A278AB0D.DragonManiaLegends", "Dragon Mania Legends", "Jeu promotionnel."),
            R("A278AB0D.GameloftGames", "Gameloft", "Portail de jeux promotionnels."),
            R("AdobeSystemsIncorporated.AdobePhotoshopExpress", "Photoshop Express", "Offre promotionnelle Adobe."),
            R("Microsoft.MinecraftUWP", "Minecraft", "Version d'essai installée par certains constructeurs.", false),
            R("Microsoft.WindowsPhone", "Windows Phone", "Reliquat des téléphones Windows."),
            // Constructeurs
            R("5A894077.McAfeeSecurity", "McAfee", "Antivirus d'essai du constructeur. Defender suffit et les deux se gênent."),
            R("C27EB4BA.DropboxOEM", "Dropbox (offre OEM)", "Offre promotionnelle du constructeur."),
            R("E046963F.LenovoCompanion", "Lenovo Vantage (compagnon)", "Offre constructeur Lenovo, peu utile hors mises à jour de pilotes.", false),
            R("AD2F1837.HPJumpStarts", "HP JumpStarts", "Accueil promotionnel HP."),
            R("AD2F1837.HPPrivacySettings", "HP Privacy Settings", "Consentements HP."),
            R("AD2F1837.HPSupportAssistant", "HP Support Assistant", "Assistant constructeur HP.", false),
            R("AD2F1837.myHP", "myHP", "Portail constructeur HP.", false),
            R("DellInc.PartnerPromo", "Dell Partner Promo", "Offres partenaires Dell."),
            R("B9ECED6F.ASUSPCAssistant", "MyASUS", "Portail constructeur ASUS.", false),
            R("AcerIncorporated.AcerRegistration", "Acer Registration", "Enregistrement du produit Acer."),
            R("AcerIncorporated.AcerCollectionS", "Acer Collection", "Offres promotionnelles Acer."),
            // Dolby : réglages audio liés au matériel, à l'appréciation de chacun.
            O("DolbyLaboratories.DolbyAccess", "Dolby Access", "Gestion Dolby Atmos. Inutile sans licence ni matériel compatible."),
            O("DolbyLaboratories.DolbyAtmos*", "Dolby Atmos", "Pilote logiciel Dolby. À garder si le matériel en dépend."),
            O("9426MICRO-STARINTERNATION.MSICenter", "MSI Center", "Portail constructeur MSI, gère aussi les profils du matériel."),
            O("Microsoft.Todos", "Microsoft To Do", "Listes de tâches liées au compte Microsoft."),
            O("Microsoft.PowerAutomateDesktop", "Power Automate", "Automatisation de tâches, utile aux administrateurs."),
            O("Microsoft.MicrosoftStickyNotes", "Pense-bêtes", "Notes synchronisées."),
            O("Microsoft.YourPhone", "Mobile connecté", "Liaison avec un téléphone Android ou iPhone."),
            O("MicrosoftWindows.CrossDevice", "Appareils connectés", "Partage entre appareils, utilisé par Mobile connecté."),
            O("Microsoft.ZuneMusic", "Lecteur multimédia", "Lecteur par défaut de Windows 11."),
            O("Microsoft.WindowsAlarms", "Horloge", "Minuteurs, alarmes et sessions de concentration."),
            O("Microsoft.WindowsSoundRecorder", "Enregistreur vocal", "Enregistrement audio simple."),
            O("Microsoft.WindowsCamera", "Caméra", "Application de webcam."),
                        O("Microsoft.Whiteboard", "Whiteboard", "Tableau blanc collaboratif."),
            O("Microsoft.RemoteDesktop", "Bureau à distance (Store)", "Client RDP du Store, distinct de mstsc."),
            O("MicrosoftCorporationII.QuickAssist", "Assistance rapide", "Prise en main à distance, attention aux arnaques au support."),
            O("MicrosoftCorporationII.MicrosoftFamily", "Family Safety", "Contrôle parental lié au compte Microsoft."),
            O("Microsoft.Windows.NarratorQuickStart", "Démarrage rapide du Narrateur", "Tutoriel du Narrateur."),
            O("Microsoft.MicrosoftJournal", "Journal", "Prise de notes au stylet."),
            // Utiles ou liés au matériel
            K("Microsoft.WindowsCalculator", "Calculatrice", "Calculatrice Windows. Reste un choix : se réinstalle depuis le Store."),
            K("Microsoft.Windows.Photos", "Photos", "Visionneuse d'images par défaut."),
            K("Microsoft.Paint", "Paint", "Éditeur d'images de Windows."),
            K("Microsoft.ScreenSketch", "Outil Capture", "Captures d'écran, touche Win+Maj+S."),
            K("Microsoft.WindowsNotepad", "Bloc-notes", "Éditeur de texte."),
            K("Microsoft.WindowsTerminal", "Terminal", "Terminal par défaut de Windows 11."),
            K("Microsoft.GamingServices", "Services de jeu", "Requis par les jeux du Microsoft Store et le Game Pass."),
            K("Microsoft.HEVCVideoExtension", "Extension HEVC", "Décodage vidéo H.265."),
            K("Microsoft.HEIFImageExtension", "Extension HEIF", "Lecture des photos HEIC."),
            K("Microsoft.WebMediaExtensions", "Extensions multimédias web", "Formats web pour Edge et Photos."),
            K("Microsoft.WebpImageExtension", "Extension WebP", "Lecture des images WebP."),
            K("Microsoft.VP9VideoExtensions", "Extension VP9", "Décodage vidéo VP9."),
            K("Microsoft.AV1VideoExtension", "Extension AV1", "Décodage vidéo AV1."),
            K("Microsoft.AVCEncoderVideoExtension", "Extension AVC", "Encodage vidéo H.264."),
            K("Microsoft.MPEG2VideoExtension", "Extension MPEG-2", "Décodage vidéo MPEG-2."),
            K("Microsoft.RawImageExtension", "Extension RAW", "Lecture des photos RAW."),
            K("Microsoft.ApplicationCompatibilityEnhancements", "Compatibilité des applications", "Correctifs de compatibilité fournis par Microsoft."),
            K("MicrosoftCorporationII.WindowsSubsystemForLinux", "Sous-système Linux", "WSL. Le retirer supprime l'accès aux distributions installées."),
            K("RealtekSemiconductorCorp.RealtekAudioControl", "Realtek Audio Console", "Réglages du pilote audio."),
            K("AppUp.IntelGraphicsExperience", "Intel Graphics Command Center", "Réglages du pilote graphique Intel."),
            K("AppUp.IntelArcSoftware", "Intel Arc", "Réglages du pilote graphique Intel Arc."),
            K("AdvancedMicroDevicesInc-2.AMDRadeonSoftware", "AMD Software", "Réglages du pilote graphique AMD."),
            K("AdvancedMicroDevicesInc-RSXCM", "AMD Software", "Réglages du pilote graphique AMD."),
            K("NVIDIACorp.NVIDIAControlPanel", "Panneau NVIDIA", "Réglages du pilote graphique NVIDIA."),
            K("AD2F1837.HPPrinterControl", "HP Smart", "Gestion des imprimantes HP."),
            K("DellInc.DellSupportAssistforPCs", "Dell SupportAssist", "Pilotes et diagnostics Dell."),
            K("E0469640.LenovoUtility", "Lenovo Utility", "Pilotes et fonctions matérielles Lenovo."),
        };

        // ===== Registre =====
        private const string
            Adv = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced",
            Cdm = @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager",
            Search = @"Software\Microsoft\Windows\CurrentVersion\Search",
            SearchSet = @"Software\Microsoft\Windows\CurrentVersion\SearchSettings",
            DataColl = @"SOFTWARE\Policies\Microsoft\Windows\DataCollection",
            WinAi = @"SOFTWARE\Policies\Microsoft\Windows\WindowsAI",
            Edge = @"SOFTWARE\Policies\Microsoft\Edge",
            WinSearch = @"SOFTWARE\Policies\Microsoft\Windows\Windows Search",
            WinSystem = @"SOFTWARE\Policies\Microsoft\Windows\System",
            Cloud = @"SOFTWARE\Policies\Microsoft\Windows\CloudContent",
            Input = @"Software\Microsoft\InputPersonalization",
            OfficeCommon = @"Software\Policies\Microsoft\office\16.0\common",
            ClassicMenu = @"Software\Classes\CLSID\{86ca1aa0-34aa-4e8b-a509-50c905bae2a2}";

        private static RegValue U(string path, string name, int on, int? off) => new RegValue { Hive = RegistryHive.CurrentUser, Path = path, Name = name, On = on, Off = off };
        private static RegValue M(string path, string name, int on, int? off) => new RegValue { Hive = RegistryHive.LocalMachine, Path = path, Name = name, On = on, Off = off };

        private static Tweak T(string id, string group, int level, string title, string desc, params RegValue[] values)
            => new Tweak { Id = id, Group = group, Level = level, Title = title, Desc = desc, Values = values };

        private static Tweak Ex(Tweak t)
        {
            t.Restart = TweakRestart.Explorer;
            return t;
        }
        private static Tweak Boot(Tweak t)
        {
            t.Restart = TweakRestart.Reboot;
            return t;
        }

        private static Tweak Tasks(string id, int level, string title, string desc, params string[] tasks)
            => new Tweak { Id = id, Group = GroupTelemetry, Level = level, Title = title, Desc = desc, Tasks = tasks };

        public static readonly IReadOnlyList<Tweak> Tweaks = new[]
        {
            // Télémétrie
            Boot(T("telemetry-level", GroupTelemetry, 1, "Réduire la télémétrie au minimum", "Stratégie AllowTelemetry à 0. Pro et Famille restent au niveau Requis, seuls Enterprise et Education coupent tout.",
                M(DataColl, "AllowTelemetry", 0, null))),
            new Tweak { Id = "svc-diagtrack", Group = GroupTelemetry, Level = 2, Restart = TweakRestart.Reboot,
                Title = "Désactiver le service DiagTrack", Desc = "Expériences des utilisateurs connectés et télémétrie : c'est lui qui envoie les données.",
                Values = new[] { M(@"SYSTEM\CurrentControlSet\Services\DiagTrack", "Start", 4, 2) },
                PsApply = "Stop-Service -Name DiagTrack -Force -ErrorAction SilentlyContinue" },
            Boot(T("svc-dmwappush", GroupTelemetry, 2, "Désactiver dmwappushservice", "Routage des messages WAP push, utilisé par la télémétrie. Inutile hors gestion MDM du poste.",
                M(@"SYSTEM\CurrentControlSet\Services\dmwappushservice", "Start", 4, 3))),
            T("tailored", GroupTelemetry, 1, "Couper les expériences personnalisées", "Microsoft n'exploite plus les données de diagnostic pour personnaliser conseils et offres.",
                U(@"Software\Microsoft\Windows\CurrentVersion\Privacy", "TailoredExperiencesWithDiagnosticDataEnabled", 0, 1)),
            T("feedback-prompts", GroupTelemetry, 1, "Ne plus demander de commentaires", "Windows ne sollicite plus d'avis par notification.",
                U(@"Software\Microsoft\Siuf\Rules", "NumberOfSIUFInPeriod", 0, null)),
            T("activity-history", GroupTelemetry, 1, "Désactiver l'historique d'activité", "Stratégies EnableActivityFeed, PublishUserActivities et UploadUserActivities.",
                M(WinSystem, "EnableActivityFeed", 0, null), M(WinSystem, "PublishUserActivities", 0, null), M(WinSystem, "UploadUserActivities", 0, null)),
            T("input-personal", GroupTelemetry, 2, "Couper l'apprentissage de la saisie", "Windows cesse de collecter frappes, encre et contacts pour personnaliser la saisie.",
                U(Input, "RestrictImplicitInkCollection", 1, 0), U(Input, "RestrictImplicitTextCollection", 1, 0), U(Input + @"\TrainedDataStore", "HarvestContacts", 0, 1)),
            T("office-telemetry", GroupTelemetry, 2, "Couper les diagnostics d'Office", "Stratégie SendTelemetry à 3 : Office n'envoie aucune donnée de diagnostic. Office 2016 et ultérieur.",
                U(OfficeCommon + @"\clienttelemetry", "SendTelemetry", 3, null)),
            T("office-ceip", GroupTelemetry, 2, "Couper l'agent de télémétrie d'Office", "Programme d'amélioration (qmenable) et journalisation de l'agent Office (OSM).",
                U(OfficeCommon, "qmenable", 0, null), U(@"Software\Policies\Microsoft\office\16.0\osm", "EnableLogging", 0, null), U(@"Software\Policies\Microsoft\office\16.0\osm", "EnableUpload", 0, null)),
            T("appcompat", GroupTelemetry, 3, "Couper l'inventaire de compatibilité", "Stratégies Inventory Collector et télémétrie applicative. L'Assistant Compatibilité reste actif.",
                M(@"SOFTWARE\Policies\Microsoft\Windows\AppCompat", "DisableInventory", 1, null), M(@"SOFTWARE\Policies\Microsoft\Windows\AppCompat", "AITEnable", 0, null)),
            T("handwriting", GroupTelemetry, 3, "Ne pas partager l'écriture manuscrite", "Bloque l'envoi d'échantillons de reconnaissance d'écriture.",
                M(@"SOFTWARE\Policies\Microsoft\Windows\TabletPC", "PreventHandwritingDataSharing", 1, null), M(@"SOFTWARE\Policies\Microsoft\Windows\HandwritingErrorReports", "PreventHandwritingErrorReports", 1, null)),
            T("cross-clipboard", GroupTelemetry, 3, "Pas de presse-papiers entre appareils", "Le presse-papiers n'est plus synchronisé via le compte Microsoft. L'historique local Win+V reste disponible.",
                M(WinSystem, "AllowCrossDeviceClipboard", 0, null)),
            Tasks("tasks-ceip", 2, "Tâches du programme d'amélioration", "Désactive Consolidator et UsbCeip (Customer Experience Improvement Program).",
                @"\Microsoft\Windows\Customer Experience Improvement Program\Consolidator",
                @"\Microsoft\Windows\Customer Experience Improvement Program\UsbCeip"),
            Tasks("tasks-appexp", 2, "Tâches Application Experience", "Désactive Compatibility Appraiser, ProgramDataUpdater et MareBackup, qui collectent l'inventaire du poste.",
                @"\Microsoft\Windows\Application Experience\Microsoft Compatibility Appraiser",
                @"\Microsoft\Windows\Application Experience\Microsoft Compatibility Appraiser Exp",
                @"\Microsoft\Windows\Application Experience\ProgramDataUpdater",
                @"\Microsoft\Windows\Application Experience\MareBackup"),
            Tasks("tasks-diskdiag", 3, "Tâche de collecte DiskDiagnostic", "Désactive le collecteur de données de diagnostic disque. Le Resolver n'est pas touché.",
                @"\Microsoft\Windows\DiskDiagnostic\Microsoft-Windows-DiskDiagnosticDataCollector"),

            // IA et Copilot
            T("recall", GroupAi, 1, "Désactiver Recall", "Stratégie DisableAIDataAnalysis : aucun instantané de l'écran n'est enregistré.",
                M(WinAi, "DisableAIDataAnalysis", 1, null)),
            T("click-to-do", GroupAi, 2, "Désactiver Click to Do", "Stratégie DisableClickToDo : l'analyse IA de l'écran à la demande disparaît.",
                M(WinAi, "DisableClickToDo", 1, null)),
            Ex(T("copilot-user", GroupAi, 1, "Désactiver Copilot pour ce compte", "Stratégie TurnOffWindowsCopilot côté utilisateur. Sans effet sur l'application Copilot du Store, à retirer dans Applications.",
                U(@"Software\Policies\Microsoft\Windows\WindowsCopilot", "TurnOffWindowsCopilot", 1, null))),
            Ex(T("copilot-machine", GroupAi, 2, "Désactiver Copilot pour tout le poste", "Même stratégie, appliquée à tous les comptes.",
                M(@"SOFTWARE\Policies\Microsoft\Windows\WindowsCopilot", "TurnOffWindowsCopilot", 1, null))),
            Ex(T("copilot-button", GroupAi, 1, "Masquer le bouton Copilot", "Retire le bouton de la barre des tâches.",
                U(Adv, "ShowCopilotButton", 0, null))),
            T("edge-sidebar", GroupAi, 2, "Masquer la barre latérale d'Edge", "Stratégie HubsSidebarEnabled : retire Copilot et la barre latérale. Edge affichera « géré par votre organisation ».",
                M(Edge, "HubsSidebarEnabled", 0, null)),
            T("paint-ai", GroupAi, 3, "Couper l'IA dans Paint", "Stratégies Image Creator, Cocreator et remplissage génératif.",
                M(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Paint", "DisableImageCreator", 1, null),
                M(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Paint", "DisableCocreator", 1, null),
                M(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Paint", "DisableGenerativeFill", 1, null)),
            T("notepad-ai", GroupAi, 3, "Couper l'IA dans le Bloc-notes", "Stratégie DisableAIFeatures du Bloc-notes.",
                M(@"SOFTWARE\Policies\WindowsNotepad", "DisableAIFeatures", 1, null)),

            // Publicités et suggestions
            T("ad-id", GroupAds, 1, "Désactiver l'ID publicitaire", "Les applications ne peuvent plus suivre ce compte d'une appli à l'autre pour la publicité.",
                U(@"Software\Microsoft\Windows\CurrentVersion\AdvertisingInfo", "Enabled", 0, 1)),
            T("silent-apps", GroupAds, 1, "Bloquer l'installation silencieuse d'applis", "SilentInstalledAppsEnabled et applis préinstallées : Windows n'ajoute plus d'offres toutes seules.",
                U(Cdm, "SilentInstalledAppsEnabled", 0, 1), U(Cdm, "OemPreInstalledAppsEnabled", 0, 1), U(Cdm, "PreInstalledAppsEnabled", 0, 1), U(Cdm, "PreInstalledAppsEverEnabled", 0, 1)),
            T("start-suggestions", GroupAds, 1, "Suggestions du menu Démarrer", "SystemPaneSuggestionsEnabled et SubscribedContent-338388 : plus de suggestions d'applis.",
                U(Cdm, "SystemPaneSuggestionsEnabled", 0, 1), U(Cdm, "SubscribedContent-338388Enabled", 0, 1)),
            T("settings-suggestions", GroupAds, 1, "Suggestions dans Paramètres", "SubscribedContent-338393, 353694 et 353696 : contenus suggérés dans l'application Paramètres.",
                U(Cdm, "SubscribedContent-338393Enabled", 0, 1), U(Cdm, "SubscribedContent-353694Enabled", 0, 1), U(Cdm, "SubscribedContent-353696Enabled", 0, 1)),
            T("welcome-experience", GroupAds, 1, "Écran d'accueil après mise à jour", "SubscribedContent-310093 : Windows ne présente plus ses nouveautés après une mise à jour.",
                U(Cdm, "SubscribedContent-310093Enabled", 0, 1)),
            T("tips-notifications", GroupAds, 1, "Notifications de conseils", "SubscribedContent-338389 et SoftLandingEnabled : plus de conseils ni d'astuces par notification.",
                U(Cdm, "SubscribedContent-338389Enabled", 0, 1), U(Cdm, "SoftLandingEnabled", 0, 1)),
            T("lockscreen-tips", GroupAds, 2, "Anecdotes de l'écran de verrouillage", "RotatingLockScreenOverlayEnabled et SubscribedContent-338387 : retire texte et publicité sur l'écran de verrouillage.",
                U(Cdm, "RotatingLockScreenOverlayEnabled", 0, 1), U(Cdm, "SubscribedContent-338387Enabled", 0, 1)),
            T("consumer-features", GroupAds, 1, "Contenus consommateur", "Stratégie DisableWindowsConsumerFeatures. Respectée surtout par Enterprise et Education.",
                M(Cloud, "DisableWindowsConsumerFeatures", 1, null)),
            T("third-party-suggest", GroupAds, 1, "Suggestions de tiers", "Stratégie DisableThirdPartySuggestions : pas de contenu de tiers dans Windows Spotlight.",
                U(@"Software\Policies\Microsoft\Windows\CloudContent", "DisableThirdPartySuggestions", 1, null)),
            T("scoobe", GroupAds, 1, "« Terminer la configuration de votre appareil »", "ScoobeSystemSettingEnabled : plus d'écran proposant les services Microsoft après une mise à jour.",
                U(@"Software\Microsoft\Windows\CurrentVersion\UserProfileEngagement", "ScoobeSystemSettingEnabled", 0, null)),
            Ex(T("start-iris", GroupAds, 1, "Recommandations du menu Démarrer", "Start_IrisRecommendations : plus de conseils ni d'applis promues dans la section Recommandé.",
                U(Adv, "Start_IrisRecommendations", 0, 1))),
            Ex(T("explorer-sync-ads", GroupAds, 1, "Publicités dans l'Explorateur", "ShowSyncProviderNotifications : plus de bandeaux OneDrive ou Microsoft 365.",
                U(Adv, "ShowSyncProviderNotifications", 0, 1))),
            Ex(T("widgets", GroupAds, 2, "Désactiver les Widgets", "Stratégie AllowNewsAndInterests : le tableau et son fil d'actualités disparaissent.",
                M(@"SOFTWARE\Policies\Microsoft\Dsh", "AllowNewsAndInterests", 0, null))),
            T("edge-recos", GroupAds, 2, "Recommandations d'Edge", "Stratégie ShowRecommendationsEnabled : plus de suggestions de Microsoft dans Edge.",
                M(Edge, "ShowRecommendationsEnabled", 0, null)),

            // Recherche
            Ex(T("bing-search", GroupSearch, 1, "Pas de Bing dans le menu Démarrer", "BingSearchEnabled : la recherche ne renvoie plus de résultats web.",
                U(Search, "BingSearchEnabled", 0, null))),
            Ex(T("search-suggestions", GroupSearch, 1, "Pas de suggestions dans la recherche", "Stratégie DisableSearchBoxSuggestions : plus de suggestions web dans la zone de recherche.",
                U(@"Software\Policies\Microsoft\Windows\Explorer", "DisableSearchBoxSuggestions", 1, null))),
            T("search-highlights", GroupSearch, 2, "Masquer les points forts de recherche", "IsDynamicSearchBoxEnabled : plus d'illustrations ni de contenus du jour dans la recherche.",
                U(SearchSet, "IsDynamicSearchBoxEnabled", 0, 1)),
            T("cortana", GroupSearch, 2, "Désactiver Cortana", "Stratégie AllowCortana. Sans objet sur les versions où Cortana a disparu.",
                M(WinSearch, "AllowCortana", 0, null)),
            T("web-search", GroupSearch, 2, "Interdire la recherche web", "Stratégies DisableWebSearch et ConnectedSearchUseWeb, pour tout le poste.",
                M(WinSearch, "DisableWebSearch", 1, null), M(WinSearch, "ConnectedSearchUseWeb", 0, null)),
            T("cloud-search", GroupSearch, 3, "Interdire la recherche dans le cloud", "Stratégie AllowCloudSearch : la recherche ignore OneDrive et les comptes en ligne.",
                M(WinSearch, "AllowCloudSearch", 0, null)),
            T("search-history", GroupSearch, 3, "Pas d'historique de recherche", "IsDeviceSearchHistoryEnabled : les recherches ne sont plus mémorisées sur l'appareil.",
                U(SearchSet, "IsDeviceSearchHistoryEnabled", 0, 1)),

            // Barre des tâches et menu Démarrer
            Ex(T("taskbar-left", GroupTaskbar, 0, "Aligner la barre des tâches à gauche", "TaskbarAl à 0 : menu Démarrer et icônes reviennent à gauche.",
                U(Adv, "TaskbarAl", 0, null))),
            Ex(T("task-view", GroupTaskbar, 3, "Masquer le bouton Vue des tâches", "ShowTaskViewButton. Win+Tab reste disponible.",
                U(Adv, "ShowTaskViewButton", 0, null))),
            Ex(T("taskbar-search", GroupTaskbar, 0, "Masquer la recherche de la barre", "SearchboxTaskbarMode à 0. La recherche reste accessible par la touche Windows.",
                U(Search, "SearchboxTaskbarMode", 0, null))),
            Ex(T("start-recent", GroupTaskbar, 3, "Pas de fichiers récents dans Démarrer", "Start_TrackDocs : la liste des fichiers récents disparaît du menu Démarrer et de l'Explorateur.",
                U(Adv, "Start_TrackDocs", 0, null))),
            Ex(T("start-most-used", GroupTaskbar, 0, "Pas de suivi des applis les plus utilisées", "Start_TrackProgs : Windows ne classe plus les applications lancées.",
                U(Adv, "Start_TrackProgs", 0, null))),
            Ex(T("end-task", GroupTaskbar, 0, "Ajouter « Fin de tâche » à la barre", "Clic droit sur une application de la barre des tâches pour la terminer.",
                U(Adv + @"\TaskbarDeveloperSettings", "TaskbarEndTask", 1, null))),
            Ex(T("clock-seconds", GroupTaskbar, 0, "Afficher les secondes", "ShowSecondsInSystemClock, sur l'horloge de la barre des tâches.",
                U(Adv, "ShowSecondsInSystemClock", 1, null))),

            // Explorateur
            Ex(new Tweak { Id = "classic-menu", Group = GroupExplorer, Level = 2, Title = "Menu contextuel classique", Desc = "Clé {86ca1aa0-34aa-4e8b-a509-50c905bae2a2} : retrouve le menu complet de Windows 10.",
                Values = new[] { new RegValue { Hive = RegistryHive.CurrentUser, Path = ClassicMenu + @"\InprocServer32", Name = "", Kind = RegistryValueKind.String, On = "", DeleteKey = ClassicMenu } } }),
            Ex(T("show-extensions", GroupExplorer, 1, "Afficher les extensions de fichiers", "HideFileExt à 0 : une vraie mesure de sécurité, facture.pdf.exe devient visible.",
                U(Adv, "HideFileExt", 0, 1))),
            Ex(T("show-hidden", GroupExplorer, 2, "Afficher les fichiers cachés", "Hidden à 1. Les fichiers protégés du système restent masqués.",
                U(Adv, "Hidden", 1, 2))),
            Ex(T("open-this-pc", GroupExplorer, 0, "Ouvrir l'Explorateur sur Ce PC", "LaunchTo à 1, au lieu de l'Accueil.",
                U(Adv, "LaunchTo", 1, null))),
            Ex(T("no-quick-recent", GroupExplorer, 3, "Pas d'éléments récents dans l'Accueil", "ShowRecent et ShowFrequent : l'Explorateur n'affiche plus fichiers récents et dossiers fréquents.",
                U(@"Software\Microsoft\Windows\CurrentVersion\Explorer", "ShowRecent", 0, 1), U(@"Software\Microsoft\Windows\CurrentVersion\Explorer", "ShowFrequent", 0, 1))),
            Ex(T("compact-mode", GroupExplorer, 0, "Mode compact", "UseCompactMode : réduit l'espacement entre les fichiers.",
                U(Adv, "UseCompactMode", 1, null))),

            // Mises à jour : seul le partage P2P est concerné, Windows Update reste intact.
            T("do-p2p", GroupUpdates, 2, "Couper le partage P2P des mises à jour", "DODownloadMode à 0 : Windows télécharge en HTTP seulement, sans échange avec d'autres PC. Les mises à jour restent actives.",
                M(@"SOFTWARE\Policies\Microsoft\Windows\DeliveryOptimization", "DODownloadMode", 0, null)),

            // Performances
            Boot(T("fast-boot", GroupPerf, 3, "Désactiver le Démarrage rapide", "HiberbootEnabled à 0 : un arrêt redevient un arrêt complet, ce qui évite bien des pannes étranges et les soucis de double démarrage.",
                M(@"SYSTEM\CurrentControlSet\Control\Session Manager\Power", "HiberbootEnabled", 0, 1))),
            T("gamedvr-user", GroupPerf, 2, "Désactiver Game DVR", "GameDVR_Enabled et AppCaptureEnabled : plus de capture en arrière-plan pendant les jeux.",
                U(@"System\GameConfigStore", "GameDVR_Enabled", 0, 1), U(@"Software\Microsoft\Windows\CurrentVersion\GameDVR", "AppCaptureEnabled", 0, null)),
            T("gamedvr-policy", GroupPerf, 3, "Interdire Game DVR sur le poste", "Stratégie AllowGameDVR, pour tous les comptes.",
                M(@"SOFTWARE\Policies\Microsoft\Windows\GameDVR", "AllowGameDVR", 0, null)),
            T("edge-background", GroupPerf, 2, "Edge : pas d'activité en arrière-plan", "Stratégie BackgroundModeEnabled : Edge se ferme vraiment avec sa dernière fenêtre.",
                M(Edge, "BackgroundModeEnabled", 0, null)),
            T("edge-startup-boost", GroupPerf, 2, "Edge : pas de boost de démarrage", "Stratégie StartupBoostEnabled : Edge ne se précharge plus à l'ouverture de session.",
                M(Edge, "StartupBoostEnabled", 0, null)),
            T("bg-apps", GroupPerf, 3, "Bloquer les applis du Store en arrière-plan", "Stratégie LetAppsRunInBackground à 2. Certaines notifications d'applications s'arrêtent.",
                M(@"SOFTWARE\Policies\Microsoft\Windows\AppPrivacy", "LetAppsRunInBackground", 2, null)),
            T("startup-delay", GroupPerf, 3, "Supprimer le délai au démarrage", "StartupDelayInMSec à 0 : les applis au démarrage se lancent sans attendre.",
                U(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Serialize", "StartupDelayInMSec", 0, null)),
            T("transparency", GroupPerf, 0, "Désactiver la transparence", "EnableTransparency à 0, pour les petites configurations.",
                U(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "EnableTransparency", 0, 1)),
        };

        public static readonly IReadOnlyList<SvcInfo> Services = new[]
        {
            S("Fax", "Télécopie", "Envoi et réception de fax. Présent seulement si la fonctionnalité est installée.", "Manual", 1),
            S("RetailDemo", "Mode démonstration", "Mode vitrine des PC en magasin.", "Manual", 1),
            S("RemoteRegistry", "Registre à distance", "Accès au registre par le réseau. Désactivé d'origine, il le reste ainsi sauf besoin d'un outil d'administration.", "Disabled", 1),
            S("MapsBroker", "Gestionnaire de cartes", "Téléchargement des cartes hors ligne.", "Delayed", 1),
            S("WMPNetworkSvc", "Partage Windows Media Player", "Partage de bibliothèque multimédia sur le réseau.", "Manual", 1),
            S("XblAuthManager", "Xbox Live : authentification", "À garder pour jouer aux jeux du Microsoft Store.", "Manual", 2),
            S("XblGameSave", "Xbox Live : sauvegardes", "Synchronise les sauvegardes des jeux Xbox.", "Manual", 2),
            S("XboxNetApiSvc", "Xbox Live : réseau", "Connexion au réseau Xbox Live.", "Manual", 2),
            S("XboxGipSvc", "Accessoires Xbox", "Gère les manettes et accessoires Xbox.", "Manual", 2),
            S("lfsvc", "Géolocalisation", "Position de l'appareil pour Windows et les applis. Le fuseau horaire automatique en dépend.", "Manual", 2),
            S("wisvc", "Programme Windows Insider", "Indispensable aux postes Insider, inutile ailleurs. Jamais coché par un préréglage.", "Manual", 99),
            S("PhoneSvc", "Service téléphonique", "État de téléphonie pour les applis d'appel.", "Manual", 3),
            S("icssvc", "Point d'accès sans fil mobile", "Partage de connexion par Wi-Fi.", "Manual", 3),
            S("SEMgrSvc", "Paiements et NFC", "Paiements et éléments sécurisés NFC.", "Manual", 2),
            S("wcncsvc", "Windows Connect Now", "Configuration Wi-Fi par WPS.", "Manual", 3),
            S("AJRouter", "Routeur AllJoyn", "Protocole d'objets connectés abandonné.", "Manual", 1),
            S("WpcMonSvc", "Contrôle parental", "Applique Family Safety. À garder sur un poste familial.", "Manual", 3),
            S("TrkWks", "Suivi de liens distribués", "Maintient les raccourcis vers des fichiers déplacés sur des volumes NTFS.", "Automatic", 3),
        };

        private static SvcInfo S(string n, string t, string d, string o, int l) => new SvcInfo { Name = n, Title = t, Desc = d, Origin = o, Level = l };

        // ===== Effets concrets =====
        // Tenus à part du catalogue pour que chaque ligne reste lisible. Le banc vérifie qu'aucune entrée ne manque.

        private static TweakEffect E(TweakImpact impact, string on, string lose, string when = null)
            => new TweakEffect { Impact = impact, On = on, Lose = lose, When = when };

        private const TweakImpact Nil = TweakImpact.None, Low = TweakImpact.Low, Chk = TweakImpact.Check;

        private const string WhenEdge = "Non : relancer Edge suffit.", WhenOffice = "Non : relancer les applications Office.";

        public static readonly IReadOnlyDictionary<string, TweakEffect> Effects = new Dictionary<string, TweakEffect>
        {
            // Télémétrie
            ["telemetry-level"] = E(Chk, "Windows se limite aux données de diagnostic requises. Enterprise et Education n'envoient plus rien.",
                "Les diagnostics facultatifs. Windows Insider les exige : sur un poste Insider, les nouvelles builds peuvent ne plus être proposées."),
            ["svc-diagtrack"] = E(Chk, "Le service est arrêté tout de suite et ne redémarre plus : plus d'envoi de télémétrie.",
                "L'afficheur de données de diagnostic reste vide et les programmes Insider peuvent se bloquer. Effet sur les offres de mise à niveau de Windows : incertain."),
            ["svc-dmwappush"] = E(Chk, "Le service de routage des messages push ne démarre plus.",
                "À éviter sur un poste géré par Intune ou un MDM : leur synchronisation peut en dépendre. Sans effet connu sur un poste isolé."),
            ["tailored"] = E(Nil, "Les conseils et offres de Windows ne s'appuient plus sur vos données de diagnostic.",
                "Rien de fonctionnel : les conseils deviennent génériques."),
            ["feedback-prompts"] = E(Nil, "Windows ne vous demande plus votre avis par notification.",
                "Rien : le Hub de commentaires reste utilisable à la main."),
            ["activity-history"] = E(Low, "Les activités ne sont plus enregistrées sur le poste ni envoyées au compte Microsoft.",
                "La reprise d'une activité sur un autre appareil. L'historique déjà présent n'est pas forcément effacé."),
            ["input-personal"] = E(Low, "Windows n'apprend plus de vos frappes, de votre écriture ni de vos contacts.",
                "Suggestions de frappe et reconnaissance d'écriture moins adaptées à vos mots. Effet sur la dictée vocale : non vérifié."),
            ["office-telemetry"] = E(Nil, "Office 2016 et ultérieur n'envoie plus de données de diagnostic. Sans objet si Office est absent.",
                "Aucune fonction d'Office. Le support Microsoft dispose de moins d'éléments en cas d'incident.", WhenOffice),
            ["office-ceip"] = E(Nil, "Le programme d'amélioration et l'agent de télémétrie d'Office ne collectent plus rien.",
                "Aucune fonction d'Office. Un tableau de bord de télémétrie d'entreprise ne verra plus ce poste.", WhenOffice),
            ["appcompat"] = E(Low, "L'inventaire des applications et la télémétrie de compatibilité s'arrêtent.",
                "Les contrôles de compatibilité avant une mise à niveau peuvent être moins renseignés. Ampleur réelle incertaine."),
            ["handwriting"] = E(Nil, "Aucun échantillon d'écriture manuscrite n'est envoyé à Microsoft.",
                "Rien de fonctionnel : la reconnaissance locale de l'écriture continue."),
            ["cross-clipboard"] = E(Low, "Le presse-papiers n'est plus synchronisé entre vos appareils.",
                "Copier sur un PC et coller sur un autre. L'historique local Win+V reste disponible."),
            ["tasks-ceip"] = E(Nil, "Consolidator et UsbCeip ne se lancent plus.",
                "Rien de fonctionnel : ces tâches ne servent qu'à la collecte pour Microsoft.", "Non : effet dès le prochain déclenchement prévu."),
            ["tasks-appexp"] = E(Chk, "L'évaluation de compatibilité et l'envoi de l'inventaire ne se lancent plus.",
                "Windows Update peut moins bien évaluer une mise à niveau majeure. Aucun blocage certain, mais l'incidence n'est pas garantie.", "Non : effet dès le prochain déclenchement prévu."),
            ["tasks-diskdiag"] = E(Low, "La collecte de données de diagnostic disque ne se lance plus.",
                "Rien pour la lecture SMART, qui reste disponible. Effet sur les alertes de panne disque de Windows : incertain.", "Non : effet dès le prochain déclenchement prévu."),

            // IA et Copilot
            ["recall"] = E(Low, "Recall n'enregistre plus d'instantanés de l'écran. Sans objet hors PC Copilot+.",
                "La recherche dans l'historique visuel. Sort des instantanés déjà pris : à vérifier sur le poste."),
            ["click-to-do"] = E(Low, "Click to Do disparaît. Sans objet hors PC Copilot+.",
                "Les actions IA à la demande sur le contenu de l'écran : résumé, retouche d'image, copie de texte."),
            ["copilot-user"] = E(Low, "Copilot intégré est désactivé pour ce compte.",
                "L'accès à Copilot depuis Windows. Sur les versions récentes, l'application du Store peut rester utilisable."),
            ["copilot-machine"] = E(Low, "Copilot intégré est désactivé pour tous les comptes du poste.",
                "L'accès à Copilot depuis Windows pour tous. Même réserve pour l'application du Store."),
            ["copilot-button"] = E(Nil, "Le bouton disparaît de la barre des tâches.",
                "Le raccourci seulement : Copilot n'est pas désactivé."),
            ["edge-sidebar"] = E(Low, "La barre latérale d'Edge et son bouton Copilot disparaissent.",
                "Les outils de la barre latérale. Edge affiche « géré par votre organisation ».", WhenEdge),
            ["paint-ai"] = E(Low, "Image Creator, Cocreator et le remplissage génératif sont retirés de Paint.",
                "Ces trois fonctions seulement. Le reste de Paint, y compris sur les anciennes versions, ne change pas.", "Non : relancer Paint suffit."),
            ["notepad-ai"] = E(Low, "Les fonctions IA du Bloc-notes, comme la réécriture, disparaissent.",
                "Ces fonctions seulement. L'édition de texte ne change pas.", "Non : relancer le Bloc-notes suffit."),

            // Publicités et suggestions
            ["ad-id"] = E(Nil, "Les applications ne reçoivent plus d'identifiant publicitaire pour ce compte.",
                "Rien de fonctionnel. La publicité reste, mais elle est moins ciblée."),
            ["silent-apps"] = E(Nil, "Windows n'installe plus d'applications promues de lui-même.",
                "Rien. Les applications déjà installées restent là : retirez-les dans Applications."),
            ["start-suggestions"] = E(Nil, "Le menu Démarrer ne propose plus d'applications à installer.",
                "Rien : ce sont des emplacements promotionnels."),
            ["settings-suggestions"] = E(Nil, "L'application Paramètres n'affiche plus de contenus suggérés.",
                "Rien : les réglages eux-mêmes restent en place."),
            ["welcome-experience"] = E(Nil, "Plus de page de présentation après une mise à jour.",
                "L'annonce des nouveautés de Windows."),
            ["tips-notifications"] = E(Nil, "Plus de conseils ni d'astuces par notification.",
                "Les astuces seulement : les notifications des applications ne changent pas."),
            ["lockscreen-tips"] = E(Low, "Les anecdotes et promotions de l'écran de verrouillage disparaissent.",
                "Les textes d'information. Selon les versions, Windows à la une peut changer de comportement : à vérifier."),
            ["consumer-features"] = E(Nil, "Windows n'ajoute plus de contenus grand public. Peut être ignoré sur Pro et Famille.",
                "Rien de fonctionnel."),
            ["third-party-suggest"] = E(Nil, "Windows à la une ne montre plus de suggestions de tiers.",
                "Rien : les images de Windows à la une restent."),
            ["scoobe"] = E(Nil, "Plus d'écran vous invitant à terminer la configuration après une mise à jour.",
                "Le rappel de ces services Microsoft. Ils restent activables dans Paramètres."),
            ["start-iris"] = E(Nil, "La section Recommandé ne montre plus de conseils ni d'applications promues.",
                "Rien : vos fichiers récents dépendent d'un autre réglage."),
            ["explorer-sync-ads"] = E(Nil, "Plus de bandeaux OneDrive ou Microsoft 365 dans l'Explorateur.",
                "Rien : OneDrive fonctionne de la même façon."),
            ["widgets"] = E(Low, "Le tableau des Widgets et son fil d'actualités disparaissent.",
                "Tous les widgets, y compris la météo de la barre des tâches. Peut toucher les widgets d'applications tierces."),
            ["edge-recos"] = E(Nil, "Edge ne pousse plus de recommandations de Microsoft.",
                "Rien de fonctionnel. Edge affiche « géré par votre organisation ».", WhenEdge),

            // Recherche
            ["bing-search"] = E(Low, "La recherche du menu Démarrer reste locale pour ce compte.",
                "Résultats web et réponses Bing depuis Démarrer. Selon les versions, la valeur peut être ignorée."),
            ["search-suggestions"] = E(Low, "Plus de suggestions web dans la zone de recherche.",
                "Aussi les recherches récentes proposées dans la zone de recherche de l'Explorateur."),
            ["search-highlights"] = E(Nil, "La recherche n'affiche plus d'illustrations ni de contenus du jour.",
                "L'habillage seulement : la recherche ne perd aucun résultat."),
            ["cortana"] = E(Nil, "Cortana est interdite. Sans objet là où elle a disparu.",
                "Rien sur Windows 11 à jour : Microsoft a retiré Cortana."),
            ["web-search"] = E(Low, "La recherche de Windows reste locale pour tous les comptes.",
                "Résultats web dans Démarrer, pour tous les comptes."),
            ["cloud-search"] = E(Low, "La recherche ignore les contenus en ligne.",
                "Résultats issus d'OneDrive, de SharePoint et d'Outlook dans la recherche Windows."),
            ["search-history"] = E(Low, "Vos recherches ne sont plus retenues sur cet appareil.",
                "La liste des recherches récentes."),

            // Barre des tâches et menu Démarrer
            ["taskbar-left"] = E(Nil, "Le bouton Démarrer et les icônes reviennent à gauche.",
                "Rien : simple préférence d'affichage."),
            ["task-view"] = E(Nil, "Le bouton Vue des tâches disparaît.",
                "Le bouton seulement : Win+Tab et les bureaux virtuels restent."),
            ["taskbar-search"] = E(Nil, "La zone de recherche disparaît de la barre.",
                "Le raccourci seulement : la touche Windows ouvre toujours la recherche."),
            ["start-recent"] = E(Low, "Fichiers récents masqués dans Démarrer et dans l'Explorateur.",
                "Aussi les éléments récents des listes de raccourcis de la barre des tâches."),
            ["start-most-used"] = E(Nil, "Windows ne classe plus les applications lancées.",
                "La liste « Les plus utilisées » du menu Démarrer."),
            ["end-task"] = E(Low, "Le clic droit sur une appli de la barre propose « Fin de tâche ».",
                "Rien, mais ce bouton ferme de force : tout travail non enregistré dans l'application est perdu."),
            ["clock-seconds"] = E(Low, "L'horloge de la barre affiche les secondes.",
                "Un peu d'autonomie : Microsoft prévient d'une consommation légèrement supérieure."),

            // Explorateur
            ["classic-menu"] = E(Low, "Le clic droit affiche directement le menu complet, pour ce compte.",
                "Le menu compact de Windows 11. Une mise à jour de Windows pourrait changer ce comportement : non garanti."),
            ["show-extensions"] = E(Nil, "Les noms de fichiers montrent leur extension.",
                "Rien. Un renommage peut toutefois modifier l'extension : Windows prévient avant."),
            ["show-hidden"] = E(Low, "Fichiers et dossiers cachés deviennent visibles, comme AppData.",
                "Rien, mais ils peuvent être déplacés ou supprimés par erreur."),
            ["open-this-pc"] = E(Nil, "L'Explorateur s'ouvre sur Ce PC.",
                "Rien : l'Accueil reste accessible dans le volet."),
            ["no-quick-recent"] = E(Low, "L'Accueil n'affiche plus les fichiers récents ni les dossiers fréquents.",
                "Ces raccourcis. Les dossiers épinglés restent."),
            ["compact-mode"] = E(Nil, "Les lignes de l'Explorateur sont plus serrées.",
                "Rien : moins confortable sur un écran tactile."),

            // Mises à jour
            ["do-p2p"] = E(Low, "Windows télécharge seulement depuis Microsoft, sans échange avec d'autres PC.",
                "Le partage entre PC du réseau local : un parc consommera plus de bande passante internet. Les mises à jour continuent."),

            // Performances
            ["fast-boot"] = E(Low, "Un arrêt ferme vraiment tout et un démarrage repart de zéro.",
                "Quelques secondes de plus au démarrage après un arrêt.", "Non : effet dès le prochain arrêt."),
            ["gamedvr-user"] = E(Low, "La capture en arrière-plan des jeux s'arrête pour ce compte.",
                "L'enregistrement rétroactif de la Game Bar. Bénéfice en jeu variable selon le matériel."),
            ["gamedvr-policy"] = E(Low, "La capture de jeu est interdite pour tous les comptes.",
                "L'enregistrement de jeu de la Game Bar pour tout le poste."),
            ["edge-background"] = E(Low, "Edge se ferme vraiment avec sa dernière fenêtre.",
                "Les extensions et notifications d'Edge quand il est fermé.", WhenEdge),
            ["edge-startup-boost"] = E(Nil, "Edge ne se précharge plus à l'ouverture de session.",
                "Edge met un peu plus de temps à s'ouvrir la première fois.", "Non : effet à la prochaine ouverture de session."),
            ["bg-apps"] = E(Chk, "Les applications du Store ne tournent plus en arrière-plan.",
                "Notifications et synchronisation de ces applications peuvent s'arrêter. Tester celles qui comptent, comme Mobile connecté ou Courrier."),
            ["startup-delay"] = E(Low, "Les applications de démarrage se lancent sans délai à l'ouverture de session.",
                "Une session parfois plus lente à se stabiliser sur un disque lent. Valeur non documentée par Microsoft.", "Non : effet à la prochaine ouverture de session."),
            ["transparency"] = E(Nil, "Barre des tâches et fenêtres deviennent opaques.",
                "L'effet visuel seulement."),
        };

        public static readonly IReadOnlyDictionary<string, TweakEffect> ServiceEffects = new Dictionary<string, TweakEffect>
        {
            ["Fax"] = E(Nil, "La télécopie ne démarre plus.", "L'envoi et la réception de fax depuis Windows."),
            ["RetailDemo"] = E(Nil, "Le mode vitrine ne peut plus démarrer.", "Rien sur un poste de travail."),
            ["RemoteRegistry"] = E(Low, "Personne ne peut lire le registre de ce poste par le réseau.", "Les outils d'inventaire ou d'administration à distance qui en dépendent."),
            ["MapsBroker"] = E(Nil, "Plus de téléchargement ni de mise à jour des cartes hors ligne.", "Les cartes hors ligne. Inutile sans l'application Cartes."),
            ["WMPNetworkSvc"] = E(Nil, "La bibliothèque de Windows Media Player n'est plus partagée.", "La diffusion de cette bibliothèque vers d'autres appareils."),
            ["XblAuthManager"] = E(Chk, "La connexion à Xbox Live ne démarre plus.", "La connexion dans les jeux du Store et du Game Pass : certains refusent alors de se lancer."),
            ["XblGameSave"] = E(Chk, "Les sauvegardes Xbox ne se synchronisent plus.", "Les sauvegardes dans le cloud de ces jeux : risque de progression non retrouvée sur un autre PC."),
            ["XboxNetApiSvc"] = E(Chk, "Le réseau Xbox Live ne démarre plus.", "Le multijoueur en ligne de ces jeux, et certaines connexions entre joueurs."),
            ["XboxGipSvc"] = E(Chk, "La gestion des accessoires Xbox ne démarre plus.", "Mises à jour et réglages des manettes. Le fonctionnement de base d'une manette n'est pas garanti : à tester."),
            ["lfsvc"] = E(Low, "Windows et les applications ne peuvent plus obtenir votre position.", "Fuseau horaire automatique, Localiser mon appareil, météo locale."),
            ["wisvc"] = E(Chk, "Le programme Windows Insider ne fonctionne plus sur ce poste.", "Les builds Insider ne sont plus proposées : ne pas désactiver sur un poste Insider."),
            ["PhoneSvc"] = E(Chk, "L'état de téléphonie n'est plus géré.", "Peut gêner les appels passés depuis Windows : Mobile connecté, logiciels de téléphonie. Ampleur non vérifiée."),
            ["icssvc"] = E(Low, "Le point d'accès mobile ne peut plus démarrer.", "Le partage de la connexion par Wi-Fi depuis ce PC."),
            ["SEMgrSvc"] = E(Low, "Les paiements et éléments sécurisés NFC ne sont plus gérés.", "Les paiements NFC. Rien sur un PC sans puce NFC."),
            ["wcncsvc"] = E(Low, "La configuration Wi-Fi par WPS ne démarre plus.", "Le partage de réglages avec un routeur ou une imprimante par WPS."),
            ["AJRouter"] = E(Nil, "Le routeur AllJoyn ne démarre plus.", "Rien de connu : ce protocole est abandonné."),
            ["WpcMonSvc"] = E(Chk, "Le contrôle parental n'est plus surveillé sur ce poste.", "Les limites Family Safety ne s'appliquent plus : à garder sur un compte enfant."),
            ["TrkWks"] = E(Low, "Windows ne suit plus les fichiers déplacés.", "Les raccourcis peuvent se casser quand leur cible change de volume ou de machine."),
        };

        /// <summary>Apostrophes doublées : la valeur est prête pour une chaîne PowerShell entre apostrophes.</summary>
        public static string PsQuote(string s) => "'" + (s ?? "").Replace("'", "''") + "'";

        /// <summary>Script de retrait, avec contrôles : aucun nom n'est interpolé sans liste blanche ni guillemets.</summary>
        public static string BuildRemoveScript(IEnumerable<string> fullNames, IEnumerable<string> provisionedNames)
        {
            var sb = new StringBuilder("$fail=0\n");
            var full = fullNames.Where(IsPackageToken).Select(PsQuote).ToArray();
            sb.Append("foreach($p in @(" + string.Join(",", full) + ")){ try { Remove-AppxPackage -Package $p -ErrorAction Stop; \"Retiré : $p\" } catch { $fail++; \"Échec : $p : $($_.Exception.Message)\" } }\n");
            var prov = provisionedNames.Where(IsPackageToken).Select(PsQuote).ToArray();
            if (prov.Length > 0)
            {
                sb.Append("$prov=@(Get-AppxProvisionedPackage -Online)\n");
                sb.Append("foreach($n in @(" + string.Join(",", prov) + ")){ foreach($q in @($prov | Where-Object { $_.DisplayName -eq $n })){ try { Remove-AppxProvisionedPackage -Online -PackageName $q.PackageName -ErrorAction Stop | Out-Null; \"Provisionnement retiré : $n\" } catch { $fail++; \"Échec du provisionnement : $n : $($_.Exception.Message)\" } } }\n");
            }
            sb.Append("if($fail){ exit 1 }");
            return sb.ToString();
        }

        // Noms de paquets Windows : pas de séparateur de chemin ni de méta-caractère possible.
        public static bool IsPackageToken(string s)
            => !string.IsNullOrEmpty(s) && s.Length < 260 && s.All(c => char.IsLetterOrDigit(c) || c == '.' || c == '_' || c == '-' || c == '~');
    }

    /// <summary>Lecture et écriture des réglages, toujours en vue 64 bits.</summary>
    public static class TweakEngine
    {
        private static RegistryKey Base(RegistryHive h) => RegistryKey.OpenBaseKey(h, RegistryView.Registry64);

        public static object Read(RegValue v)
        {
            try
            {
                using var b = Base(v.Hive);
                using var k = b.OpenSubKey(v.Path);
                return k?.GetValue(v.Name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            }
            catch
            {
                return null;
            }
        }

        private static bool IsOn(RegValue v)
        {
            var cur = Read(v);
            if (cur == null)
            {
                return false;
            }
            if (v.Kind == RegistryValueKind.String)
            {
                return string.Equals(cur.ToString(), v.On?.ToString(), StringComparison.Ordinal);
            }
            return cur is int i && v.On is int on && i == on;
        }

        public static TweakState Detect(Tweak t, IDictionary<string, string> taskStates)
        {
            if (t.Tasks.Length > 0)
            {
                var known = t.Tasks.Where(taskStates.ContainsKey).ToList();
                if (known.Count == 0)
                {
                    return TweakState.Unknown;
                }
                var off = known.Count(x => taskStates[x] == "Disabled");
                return off == known.Count ? TweakState.Applied : off > 0 ? TweakState.Partial : TweakState.Default;
            }
            var hits = t.Values.Count(IsOn);
            return hits == t.Values.Length ? TweakState.Applied : hits > 0 ? TweakState.Partial : TweakState.Default;
        }

        /// <summary>Applique ou rétablit un réglage et le trace. Renvoie false en cas d'échec, partiel compris.</summary>
        public static async Task<bool> Set(Tweak t, bool apply)
        {
            var log = new StringBuilder();
            var ok = true;
            await Task.Run(() =>
            {
                foreach (var v in t.Values)
                {
                    var before = Read(v);
                    try
                    {
                        using var b = Base(v.Hive);
                        if (apply)
                        {
                            using var k = b.CreateSubKey(v.Path, true);
                            k.SetValue(v.Name, v.On, v.Kind);
                        }
                        else if (v.DeleteKey != null)
                        {
                            b.DeleteSubKeyTree(v.DeleteKey, false);
                        }
                        else if (v.Off != null)
                        {
                            using var k = b.CreateSubKey(v.Path, true);
                            k.SetValue(v.Name, v.Off, v.Kind);
                        }
                        else
                        {
                            using var k = b.OpenSubKey(v.Path, true);
                            k?.DeleteValue(v.Name, false);
                        }
                        log.AppendLine(v.Label + " : " + (before ?? "absente") + " → " + (apply ? v.On : v.Off ?? "absente"));
                    }
                    catch (Exception ex)
                    {
                        ok = false;
                        log.AppendLine(v.Label + " : échec, " + ex.Message);
                    }
                }
            }).ConfigureAwait(true);

            var script = TaskScript(t, apply) ?? (apply ? t.PsApply : t.PsRevert);
            if (script != null)
            {
                var r = await Sh.Ps(script).ConfigureAwait(true);
                log.Append(r.Out).Append(r.Err);
                if (!r.Ok)
                {
                    ok = false;
                }
            }

            Journal.Note((apply ? "Réglage appliqué : " : "Réglage rétabli : ") + t.Title, log.ToString().TrimEnd(),
                ok ? JournalLevel.Success : JournalLevel.Error);
            return ok;
        }

        private static string TaskScript(Tweak t, bool apply)
        {
            if (t.Tasks.Length == 0)
            {
                return null;
            }
            var verb = apply ? "Disable-ScheduledTask" : "Enable-ScheduledTask";
            var list = string.Join(",", t.Tasks.Select(DebloatCatalog.PsQuote));
            return "$fail=0;foreach($t in @(" + list + ")){ $i=$t.LastIndexOf('\\'); $x=Get-ScheduledTask -TaskPath $t.Substring(0,$i+1) -TaskName $t.Substring($i+1) -ErrorAction SilentlyContinue;" +
                   "if($x){ try { $x | " + verb + " -ErrorAction Stop | Out-Null; \"$t : $($x.TaskName) traité\" } catch { $fail++; \"$t : échec, $($_.Exception.Message)\" } } else { \"$t : absente\" } };if($fail){ exit 1 }";
        }

        /// <summary>État de toutes les tâches du catalogue, par chemin complet. Vide si le module est indisponible.</summary>
        public static async Task<Dictionary<string, string>> ReadTasks()
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var all = DebloatCatalog.Tweaks.SelectMany(t => t.Tasks).ToList();
            var folders = all.Select(t => t.Substring(0, t.LastIndexOf('\\') + 1)).Distinct().Select(DebloatCatalog.PsQuote);
            var rows = await Sh.PsRows("foreach($p in @(" + string.Join(",", folders) + ")){ Get-ScheduledTask -TaskPath $p -ErrorAction SilentlyContinue | Select-Object TaskPath,TaskName,@{n='S';e={\"$($_.State)\"}} }").ConfigureAwait(false);
            foreach (var r in rows)
            {
                map[r.S("TaskPath") + r.S("TaskName")] = r.S("S");
            }
            return map;
        }
    }

    /// <summary>Le jeton de Vigie et le compte de la session Windows peuvent différer après une élévation avec un autre compte.</summary>
    public static class SessionInfo
    {
        private const int WTSUserName = 5;

        [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool WTSQuerySessionInformationW(IntPtr server, int session, int infoClass, out IntPtr buffer, out int bytes);

        [DllImport("wtsapi32.dll")]
        private static extern void WTSFreeMemory(IntPtr p);

        public static string InteractiveUser()
        {
            try
            {
                if (!WTSQuerySessionInformationW(IntPtr.Zero, -1, WTSUserName, out var p, out _))
                {
                    return null;
                }
                try
                {
                    return Marshal.PtrToStringUni(p);
                }
                finally
                {
                    WTSFreeMemory(p);
                }
            }
            catch
            {
                return null;
            }
        }

        public static bool OtherAccount(out string sessionUser)
        {
            sessionUser = InteractiveUser();
            return !string.IsNullOrEmpty(sessionUser) && !string.Equals(sessionUser, Environment.UserName, StringComparison.OrdinalIgnoreCase);
        }
    }
}
