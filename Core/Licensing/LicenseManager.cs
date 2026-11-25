using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

namespace Vigie.Core.Licensing
{
    /// <summary>
    /// État du compte et de la licence. Sans session, Vigie ne contacte aucun serveur : l'offre Gratuite reste
    /// utilisable hors ligne. Avec session, le jeton signé couvre 7 jours et se renouvelle tant que le réseau répond.
    /// </summary>
    public static class LicenseManager
    {
        private static readonly TimeSpan RenewEvery = TimeSpan.FromHours(12);
        // Au-delà, l'horloge a été reculée : sans ce contrôle, cela prolongerait un jeton périmé.
        private static readonly TimeSpan ClockRollback = TimeSpan.FromDays(1);

        private static readonly SemaphoreSlim Lock = new SemaphoreSlim(1, 1);
        private static StoredSession _session = new StoredSession();
        private static LicenseToken _token;
        private static string _access;
        private static DateTime _accessUntil, _lastRenew;
        private static DispatcherTimer _timer;
#if DEBUG
        // Le développement et le banc d'essai voient tout. Ce code n'existe pas dans une version Release.
        private static PlanTier _forced = PlanTier.Ad;
#endif

        public static event Action Changed;

        public static PlanTier Plan
        {
            get
            {
#if DEBUG
                return _forced;
#else
                // L'offre se lit dans sa copie masquée, jamais dans le jeton lui-même : voir Seal et Integrity.
                return Integrity.Clean ? Seal.Plan : PlanTier.Free;
#endif
            }
        }

        public static bool SignedIn => !string.IsNullOrEmpty(_session.RefreshToken);
        public static string Email => _session.Email;
        public static DateTime? ExpiresUtc => License?.ExpiresUtc;

        private static LicenseToken License
        {
            get => _token;
            set { _token = value; Seal.Set(value); }
        }

        /// <summary>L'appareil n'a pas obtenu de place : le compte a atteint sa limite.</summary>
        public static bool DeviceLimit { get; private set; }

        /// <summary>À appeler avant ThemeManager.Apply : le thème autorisé dépend de l'offre.</summary>
        public static void LoadCached(string[] args)
        {
#if DEBUG
            var forced = args.FirstOrDefault(a => a.StartsWith("--plan=", StringComparison.OrdinalIgnoreCase))?.Substring(7).ToLowerInvariant();
            if (forced == "free") _forced = PlanTier.Free;
            else if (forced == "pro") _forced = PlanTier.Pro;
#endif
            LicenseConfig.RestoreChoice();
            Restore();
        }

        /// <summary>Version de test seulement : passe sur un autre serveur, avec la session gardée pour lui.</summary>
        public static async Task UseServer(LicenseServer server)
        {
            await Lock.WaitAsync().ConfigureAwait(false);
            try
            {
                LicenseConfig.Choose(server);
                Restore();
            }
            finally { Lock.Release(); }
            Raise();
            await Renew().ConfigureAwait(false);
        }

        private static void Restore()
        {
            _session = new StoredSession();
            License = null;
            _access = null;
            _accessUntil = _lastRenew = default;
            DeviceLimit = false;

            // Sous le verrou : une autre instance peut être en train de remplacer le fichier, et le réécrire ici avec un
            // jeton de renouvellement dépassé ferait fermer la session au prochain renouvellement.
            using (LicenseStore.Acquire())
            {
                var stored = LicenseStore.Load();
                if (stored == null) return;
                _session = stored;

                var now = DateTime.UtcNow;
                TakeAccess(stored, now);
                if (!RolledBack(stored.LastSeenTicks, now)) License = Check(stored.License, now);
                stored.LastSeenTicks = Math.Max(stored.LastSeenTicks, now.Ticks);
                LicenseStore.Save(stored);
            }
        }

        private static bool AccessValid => _access != null && DateTime.UtcNow < _accessUntil;

        private static void TakeAccess(StoredSession s, DateTime now)
        {
            if (string.IsNullOrEmpty(s.AccessToken) || s.AccessUntilTicks <= now.Ticks) return;
            _access = s.AccessToken;
            _accessUntil = new DateTime(s.AccessUntilTicks, DateTimeKind.Utc);
        }

        /// <summary>
        /// Reprend ce qu'une autre instance de Vigie a écrit depuis notre lecture : ses jetons, ou toute sa session si elle
        /// s'est connectée à un autre compte. À appeler sous LicenseStore.Acquire, juste après LicenseStore.Load.
        /// </summary>
        private static void Adopt(StoredSession disk)
        {
            if (disk == null || string.IsNullOrEmpty(disk.RefreshToken) || disk.RefreshToken == _session.RefreshToken) return;
            var now = DateTime.UtcNow;
            if (!string.IsNullOrEmpty(_session.UserId) && !string.IsNullOrEmpty(disk.UserId) && disk.UserId != _session.UserId)
            {
                disk.LastSeenTicks = Math.Max(disk.LastSeenTicks, _session.LastSeenTicks);
                _session = disk;
                _access = null;
                _accessUntil = default;
                TakeAccess(disk, now);
                License = RolledBack(disk.LastSeenTicks, now) ? null : Check(disk.License, now);
                Raise();
                return;
            }
            _session.RefreshToken = disk.RefreshToken;
            _session.UserId = disk.UserId ?? _session.UserId;
            _session.Email = disk.Email ?? _session.Email;
            _session.AccessToken = disk.AccessToken;
            _session.AccessUntilTicks = disk.AccessUntilTicks;
            TakeAccess(disk, now);
        }

        /// <summary>À appeler sur le fil UI une fois la fenêtre ouverte.</summary>
        public static void Start()
        {
            TakeHandoff();
            _timer = new DispatcherTimer { Interval = TimeSpan.FromHours(1) };
            _timer.Tick += (s, e) =>
            {
                Recheck();
                if (DateTime.UtcNow - _lastRenew >= RenewEvery) _ = Renew();
                else Raise();   // le jeton a pu expirer depuis le dernier passage
            };
            _timer.Start();
            _ = Renew();
        }

        private static bool RolledBack(long lastSeenTicks, DateTime now) =>
            now + ClockRollback < new DateTime(Math.Max(lastSeenTicks, LicenseStore.LoadSeen()), DateTimeKind.Utc);

        /// <summary>
        /// Refait la vérification complète depuis le jeton signé gardé en session : signature, compte, appareil, dates et horloge.
        /// Appelé à chaque fonction réservée et toutes les heures, pour qu'un état retouché en mémoire ne tienne pas.
        /// </summary>
        internal static void Recheck()
        {
            if (!Lock.Wait(0)) return;   // un renouvellement est en cours : il fera le même travail
            bool lost;
            try
            {
                var now = DateTime.UtcNow;
                var token = _session.License;
                var verified = string.IsNullOrEmpty(token) || RolledBack(_session.LastSeenTicks, now) ? null : Check(token, now);
                lost = verified == null && _token != null;
                License = verified;
            }
            finally { Lock.Release(); }
            if (lost) Raise();
        }

        private static LicenseToken Check(string token, DateTime now)
        {
            var device = DeviceIdentity.For(_session.UserId);
            return device == null ? null : LicenseToken.Verify(token, LicenseConfig.Current.PublicKey, _session.UserId, device, now);
        }

        /// <summary>Renvoie un message d'erreur, ou null si tout va bien.</summary>
        public static async Task<string> SignIn(string email, string password)
        {
            await Lock.WaitAsync().ConfigureAwait(false);
            try
            {
                var r = await AccountClient.SignIn(email, password).ConfigureAwait(false);
                if (!r.Ok) return AccountClient.Explain(r);
                Accept(r);
                // Une connexion neuve remplace ce qu'il y a sur disque, sans rien en reprendre.
                using (await Task.Run(LicenseStore.Acquire).ConfigureAwait(false)) Save();
                return await Issue().ConfigureAwait(false);
            }
            finally { Lock.Release(); }
        }

        public static async Task<string> Renew()
        {
            if (!SignedIn) return null;
            await Lock.WaitAsync().ConfigureAwait(false);
            try
            {
                var failure = await EnsureAccess().ConfigureAwait(false);
                return failure ?? await Issue().ConfigureAwait(false);
            }
            finally { Lock.Release(); }
        }

        // Hors ligne, on garde le jeton : c'est tout l'intérêt de ses 7 jours.
        // Le serveur fait tourner le jeton de renouvellement à chaque usage et ferme la session si l'ancien revient : tout le
        // renouvellement se fait donc sous le verrou commun, après avoir repris ce qu'une autre instance a déjà obtenu.
        private static async Task<string> EnsureAccess()
        {
            if (!SignedIn) return "Connectez-vous d'abord.";
            if (AccessValid) return null;
            using (await Task.Run(LicenseStore.Acquire).ConfigureAwait(false))
            {
                Adopt(LicenseStore.Load());
                if (!SignedIn) return "Connectez-vous d'abord.";
                if (AccessValid) return null;
                var r = await AccountClient.Refresh(_session.RefreshToken).ConfigureAwait(false);
                if (r.Ok && !string.IsNullOrEmpty(r.Row?.S("refresh_token"))) { Accept(r); Save(); return null; }
                // Seul un refus explicite du jeton ferme la session. Un 403 de pare-feu (Cloudflare), un 400 ou un 5xx
                // ne disent rien du jeton : on le garde et on réessaiera.
                if (r.Status == 401) { Forget(); return "Session expirée ou fermée : reconnectez-vous."; }
                return r.Ok ? "Réponse inattendue du service de compte." : AccountClient.Explain(r);
            }
        }

        private static void Accept(ApiReply r)
        {
            var row = r.Row;
            var user = row.Rows("user").FirstOrDefault();
            _access = row.S("access_token");
            _accessUntil = DateTime.UtcNow.AddSeconds(Math.Max(0, row.L("expires_in") - 60));
            _session.RefreshToken = row.S("refresh_token");
            _session.AccessToken = _access;
            _session.AccessUntilTicks = _accessUntil.Ticks;
            _session.UserId = user?.S("id") ?? _session.UserId;
            _session.Email = user?.S("email") ?? _session.Email;
        }

        private static async Task<string> Issue()
        {
            var device = DeviceIdentity.For(_session.UserId);
            if (device == null) return "Windows ne fournit pas d'identifiant pour cette machine.";

            var r = await AccountClient.Action("license", new Dictionary<string, string>
            {
                ["action"] = "issue", ["device"] = device, ["label"] = Environment.MachineName
            }, _access).ConfigureAwait(false);

            if (r.Offline) return AccountClient.Explain(r);
            _lastRenew = DateTime.UtcNow;
            DeviceLimit = r.Status == 409;
            if (DeviceLimit || r.Ok && string.IsNullOrEmpty(r.Row?.S("token")))
            {
                SetLicense(null, null);
                return DeviceLimit ? "Limite d'appareils atteinte : libérez une place dans la liste." : null;
            }
            if (!r.Ok) return AccountClient.Explain(r);

            var token = r.Row.S("token");
            var license = LicenseToken.Verify(token, LicenseConfig.Current.PublicKey, _session.UserId, device, DateTime.UtcNow);
            if (license == null) return "Licence reçue invalide. Vérifiez l'heure de ce poste.";
            SetLicense(license, token);
            return null;
        }

        private static void SetLicense(LicenseToken license, string token)
        {
            License = license;
            _session.License = token;
            Store();
            Raise();
        }

        /// <summary>Écrit la session en gardant les jetons qu'une autre instance aurait obtenus entre-temps.</summary>
        private static void Store()
        {
            using (LicenseStore.Acquire())
            {
                Adopt(LicenseStore.Load());
                Save();
            }
        }

        /// <summary>Écriture brute : sous LicenseStore.Acquire seulement.</summary>
        private static void Save()
        {
            _session.LastSeenTicks = Math.Max(_session.LastSeenTicks, DateTime.UtcNow.Ticks);
            LicenseStore.Save(_session);
        }

        private static void Forget()
        {
            _session = new StoredSession();
            License = null;
            _access = null;
            _accessUntil = default;
            DeviceLimit = false;
            LicenseStore.Clear();
            Raise();
        }

        /// <summary>Libère la place de cet appareil, puis oublie la session même hors ligne.</summary>
        public static async Task SignOut()
        {
            await Lock.WaitAsync().ConfigureAwait(false);
            try
            {
                var device = SignedIn ? DeviceIdentity.For(_session.UserId) : null;
                if (await EnsureAccess().ConfigureAwait(false) == null)
                {
                    if (device != null) await Post("license", "revoke", "device", device).ConfigureAwait(false);
                    await AccountClient.SignOut(_access).ConfigureAwait(false);
                }
                Forget();
            }
            finally { Lock.Release(); }
        }

        public static async Task<List<Row>> Devices()
        {
            await Lock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (await EnsureAccess().ConfigureAwait(false) != null) return new List<Row>();
                var r = await AccountClient.Devices(_access).ConfigureAwait(false);
                return r.Ok ? Json.ToRows(r.Body) : new List<Row>();
            }
            finally { Lock.Release(); }
        }

        public static string ThisDevice => SignedIn ? DeviceIdentity.For(_session.UserId) : null;

        public static async Task<string> RevokeDevice(string device)
        {
            await Lock.WaitAsync().ConfigureAwait(false);
            try
            {
                var failure = await EnsureAccess().ConfigureAwait(false);
                if (failure != null) return failure;
                var r = await Post("license", "revoke", "device", device).ConfigureAwait(false);
                return r.Ok ? null : AccountClient.Explain(r);
            }
            finally { Lock.Release(); }
        }

        /// <summary>
        /// Achat d'une offre payée une fois. Le paiement se fait dans le navigateur : Vigie ne voit jamais les données bancaires ni le montant.
        /// Vigie n'envoie que l'offre souhaitée ; le serveur choisit le produit (un détenteur de Pro ne paie que la différence).
        /// </summary>
        public static async Task<string> Buy(PlanTier offer)
        {
            if (offer != PlanTier.Pro && offer != PlanTier.Ad) return "Offre inconnue.";
            await Lock.WaitAsync().ConfigureAwait(false);
            try
            {
                var failure = await EnsureAccess().ConfigureAwait(false);
                if (failure != null) return failure;
                var r = await Post("billing", "buy", "offer", offer == PlanTier.Ad ? "ad" : "pro").ConfigureAwait(false);
                if (!r.Ok) return AccountClient.Explain(r);
                var url = r.Row?.S("url");
                if (!IsPaypal(url)) return "Adresse de paiement inattendue : ouverture refusée.";
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
                return null;
            }
            finally { Lock.Release(); }
        }

        // ---------- Transmission du compte à une VM ----------

        /// <summary>Déposé par l'hôte à côté de l'exe copié dans une VM, lu puis effacé au premier lancement.</summary>
        public const string HandoffName = "compte-transmis.json";
        private static readonly System.Text.RegularExpressions.Regex TokenRx = new System.Text.RegularExpressions.Regex(@"^[0-9a-f]{64}\z");

        /// <summary>
        /// Contenu du fichier qui ouvre ce compte dans une VM. Le serveur crée pour cela une session neuve, valable 24 heures tant
        /// qu'elle n'a pas servi : la session de ce poste n'est jamais copiée, car un jeton de renouvellement rejoué ferme la session.
        /// La VM devient un appareil du compte et occupe une place. Null avec un message si le service refuse.
        /// </summary>
        public static async Task<(string Content, string Error)> Handoff()
        {
            if (!SignedIn) return (null, "Connectez-vous d'abord.");
            await Lock.WaitAsync().ConfigureAwait(false);
            try
            {
                var failure = await EnsureAccess().ConfigureAwait(false);
                if (failure != null) return (null, failure);
                var r = await AccountClient.Action("auth/handoff", new Dictionary<string, string>(), _access).ConfigureAwait(false);
                if (!r.Ok) return (null, r.Status == 404 ? "Le service de compte ne sait pas encore transmettre une session : il doit être mis à jour." : AccountClient.Explain(r));
                var token = r.Row?.S("refresh_token");
                if (token == null || !TokenRx.IsMatch(token)) return (null, "Réponse inattendue du service de compte.");
                return (Json.Write(new Dictionary<string, object>
                {
                    ["v"] = 1, ["server"] = LicenseConfig.Current.Id, ["email"] = _session.Email ?? "", ["refresh_token"] = token
                }), null);
            }
            finally { Lock.Release(); }
        }

        /// <summary>
        /// Premier lancement dans une VM préparée par l'hôte : la session transmise devient celle de ce poste, puis Renew l'échange
        /// contre une session propre et demande la licence de cet appareil. Le fichier est effacé avant tout appel réseau.
        /// Ignoré si une session existe déjà : on ne remplace jamais le compte choisi sur ce poste.
        /// </summary>
        private static void TakeHandoff()
        {
            if (Settings.Current.Ghost) return;
            var file = System.IO.Path.Combine(Settings.DataDir, HandoffName);
            string text;
            try
            {
                if (!System.IO.File.Exists(file) || new System.IO.FileInfo(file).Length > 4096) return;
                text = System.IO.File.ReadAllText(file);
            }
            catch (Exception ex) when (ex is System.IO.IOException || ex is UnauthorizedAccessException) { return; }
            // Effacé même s'il ne sert pas : un jeton déjà échangé ne doit pas traîner. Un dossier en lecture seule pour ce compte
            // le laisse en place : rejoué plus tard, il ne ferait que fermer une session déjà orpheline.
            try { System.IO.File.Delete(file); }
            catch (Exception ex) when (ex is System.IO.IOException || ex is UnauthorizedAccessException) { }
            if (SignedIn) return;

            Dictionary<string, object> d;
            try { d = Json.Read<Dictionary<string, object>>(text); }
            catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException) { return; }
            if (d == null || !(d.TryGetValue("refresh_token", out var t) && t is string token && TokenRx.IsMatch(token))) return;
            var serverId = d.TryGetValue("server", out var sv) ? sv as string ?? "" : "";
            var server = LicenseConfig.Servers.FirstOrDefault(s => s.Id == serverId);
            if (server == null) return;   // jeton d'un serveur de test reçu par une version publique : sans valeur ici
            if (server != LicenseConfig.Current) { LicenseConfig.Choose(server); Restore(); if (SignedIn) return; }

            // L'adresse ne sert qu'à l'affichage jusqu'à la première réponse du serveur, qui la remplace.
            _session = new StoredSession { RefreshToken = token, Email = d.TryGetValue("email", out var e) ? e as string : null };
            Store();
            Journal.Note("Compte transmis par l'hôte", "Session reçue pour " + (_session.Email ?? "un compte") + ", échangée au premier contact avec le serveur.", JournalLevel.Info);
        }

        public static bool IsPaypal(string url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme != Uri.UriSchemeHttps) return false;
            return u.Host.Equals("www.paypal.com", StringComparison.OrdinalIgnoreCase)
                || u.Host.Equals("www.sandbox.paypal.com", StringComparison.OrdinalIgnoreCase);
        }

        private static Task<ApiReply> Post(string resource, string action, string key, string value)
        {
            var body = new Dictionary<string, string> { ["action"] = action };
            if (key != null) body[key] = value;
            return AccountClient.Action(resource, body, _access);
        }

        private static void Raise()
        {
            var d = Application.Current?.Dispatcher;
            if (d == null) Changed?.Invoke();
            else d.BeginInvoke(new Action(() => Changed?.Invoke()));
        }
    }
}
