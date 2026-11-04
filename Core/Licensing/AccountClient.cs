using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;

namespace Vigie.Core.Licensing
{
    public sealed class ApiReply
    {
        public int Status;
        public string Body = "";
        public bool Offline => Status == 0;
        public bool Ok => Status >= 200 && Status < 300;
        public Row Row => Json.ToRows(Body).FirstOrDefault();
    }

    /// <summary>Appels au service de compte. Aucune de ces méthodes ne journalise : les corps contiennent des secrets.</summary>
    public static class AccountClient
    {
        private static readonly Lazy<HttpClient> Http = new Lazy<HttpClient>(() =>
        {
            const SecurityProtocolType Tls13 = (SecurityProtocolType)12288;
            try { ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12 | Tls13; }
            catch (NotSupportedException) { ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12; }
            // Pas de redirection : un mot de passe ou un jeton ne doit jamais suivre vers un autre hôte.
            return new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(20) };
        });

        /// <summary>Null tant qu'aucun appel n'a eu lieu : Vigie ne sonde pas le serveur de lui-même.</summary>
        public static bool? Reachable { get; private set; }

        /// <summary>Levé hors du fil UI.</summary>
        public static event Action ReachableChanged;

        private static void Mark(bool? up)
        {
            if (Reachable == up) return;
            Reachable = up;
            ReachableChanged?.Invoke();
        }

        /// <summary>Oublie l'état connu, par exemple après un changement de serveur.</summary>
        public static void Forget() => Mark(null);

        /// <summary>Toute réponse HTTP, même une erreur, prouve que le serveur répond.</summary>
        public static Task Probe() => Send(HttpMethod.Get, "", null);

        public static async Task<ApiReply> Send(HttpMethod method, string path, object body, string bearer = null)
        {
            if (!LicenseConfig.Configured) return new ApiReply();
            try
            {
                using var q = new HttpRequestMessage(method, LicenseConfig.Current.ApiUrl + path);
                if (bearer != null) q.Headers.TryAddWithoutValidation("Authorization", "Bearer " + bearer);
                if (body != null) q.Content = new StringContent(Json.Write(body), Encoding.UTF8, "application/json");
                using var r = await Http.Value.SendAsync(q).ConfigureAwait(false);
                Mark(true);
                return new ApiReply { Status = (int)r.StatusCode, Body = await r.Content.ReadAsStringAsync().ConfigureAwait(false) };
            }
            catch (HttpRequestException) { Mark(false); return new ApiReply(); }
            catch (TaskCanceledException) { Mark(false); return new ApiReply(); }
        }

        public static Task<ApiReply> SignIn(string email, string password) =>
            Send(HttpMethod.Post, "/auth/login", new Dictionary<string, string> { ["email"] = email, ["password"] = password });

        public static Task<ApiReply> Refresh(string refreshToken) =>
            Send(HttpMethod.Post, "/auth/refresh", new Dictionary<string, string> { ["refresh_token"] = refreshToken });

        public static Task<ApiReply> SignUp(string email, string password) =>
            Send(HttpMethod.Post, "/auth/signup", new Dictionary<string, string> { ["email"] = email, ["password"] = password });

        public static Task<ApiReply> Recover(string email) =>
            Send(HttpMethod.Post, "/auth/recover", new Dictionary<string, string> { ["email"] = email });

        public static Task<ApiReply> SignOut(string access) =>
            Send(HttpMethod.Post, "/auth/logout", new Dictionary<string, string>(), access);

        public static Task<ApiReply> Action(string name, object body, string access) =>
            Send(HttpMethod.Post, "/" + name, body, access);

        public static Task<ApiReply> Devices(string access) => Send(HttpMethod.Get, "/devices", null, access);

        public static string Explain(ApiReply r)
        {
            if (!LicenseConfig.Configured) return "Le service de compte n'est pas encore configuré dans cette version.";
            if (r.Offline) return "Serveur injoignable. Vérifiez la connexion Internet.";
            if (r.Status == 429) return "Trop de tentatives. Réessayez dans quelques minutes.";
            var row = r.Row;
            var code = row?.S("error_code");
            if (string.IsNullOrEmpty(code)) code = row?.S("error");
            switch (code)
            {
                case "invalid_credentials":
                case "invalid_grant": return "Adresse ou mot de passe incorrect.";
                case "email_not_confirmed": return "Confirmez d'abord votre adresse avec le lien reçu par e-mail.";
                case "weak_password": return "Mot de passe trop faible : 12 caractères minimum, avec lettres et chiffres.";
                case "validation_failed": return "Adresse e-mail invalide.";
                case "already_owned": return "Ce compte possède déjà cette offre. Cliquez sur « Actualiser la licence ».";
                default: return "Le service a refusé la demande (" + r.Status + ").";
            }
        }
    }
}
