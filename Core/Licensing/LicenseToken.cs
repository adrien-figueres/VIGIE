using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Vigie.Core.Licensing
{
    /// <summary>Jeton signé par le serveur (ES256). Vigie détient la clé publique : il vérifie, il ne peut pas fabriquer.</summary>
    internal sealed class LicenseToken
    {
        // Tolérance d'horloge : un poste dépanné a souvent une heure approximative.
        private static readonly TimeSpan Skew = TimeSpan.FromDays(1);
        // Le serveur émet pour 7 jours : un jeton plus long ne vient pas de lui, même bien signé.
        private static readonly TimeSpan MaxLifetime = TimeSpan.FromDays(8);

        public string UserId { get; private set; }
        public string Device { get; private set; }
        public PlanTier Plan { get; private set; }
        public DateTime IssuedUtc { get; private set; }
        public DateTime ExpiresUtc { get; private set; }

        /// <summary>Null si le jeton est faux, périmé, ou émis pour un autre compte ou un autre appareil.</summary>
        public static LicenseToken Verify(string token, string publicKey, string userId, string device, DateTime nowUtc)
        {
            try
            {
                var parts = (token ?? "").Split('.');
                if (parts.Length != 3 || string.IsNullOrEmpty(publicKey)) return null;

                // L'algorithme est imposé ici : celui qu'annonce le jeton n'est qu'une donnée de plus à contrôler.
                var header = Json.Read<Dictionary<string, object>>(Encoding.UTF8.GetString(FromBase64Url(parts[0])));
                if (!(header.TryGetValue("alg", out var alg) && "ES256".Equals(alg))) return null;

                var signature = FromBase64Url(parts[2]);
                if (signature.Length != 64) return null;
                var key = Convert.FromBase64String(publicKey);
                if (key.Length != 64) return null;
                using (var ec = ECDsa.Create(new ECParameters
                {
                    Curve = ECCurve.NamedCurves.nistP256,
                    Q = new ECPoint { X = key.Take(32).ToArray(), Y = key.Skip(32).ToArray() }
                }))
                {
                    var signed = Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]);
                    if (!ec.VerifyData(signed, signature, HashAlgorithmName.SHA256)) return null;
                }

                var c = Json.Read<Dictionary<string, object>>(Encoding.UTF8.GetString(FromBase64Url(parts[1])));
                var result = new LicenseToken
                {
                    UserId = c["sub"] as string,
                    Device = c["dev"] as string,
                    IssuedUtc = FromUnix(c["iat"]),
                    ExpiresUtc = FromUnix(c["exp"])
                };
                // Liste fermée : l'ancienne offre Premium, ou toute valeur inconnue, fait refuser le jeton.
                if ("pro".Equals(c["plan"])) result.Plan = PlanTier.Pro;
                else if ("ad".Equals(c["plan"])) result.Plan = PlanTier.Ad;
                else return null;

                if (!"vigie".Equals(c["iss"])) return null;
                if (result.UserId != userId || result.Device != device) return null;
                if (nowUtc >= result.ExpiresUtc || result.IssuedUtc > nowUtc + Skew) return null;
                if (result.ExpiresUtc - result.IssuedUtc > MaxLifetime) return null;
                return result;
            }
            // Tout jeton illisible vaut un jeton refusé : l'application retombe simplement en Gratuite.
            catch (Exception ex) when (ex is FormatException || ex is ArgumentException || ex is InvalidOperationException
                || ex is KeyNotFoundException || ex is InvalidCastException || ex is OverflowException || ex is CryptographicException)
            {
                return null;
            }
        }

        private static DateTime FromUnix(object seconds) => new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(Convert.ToInt64(seconds));

        private static byte[] FromBase64Url(string s)
        {
            s = s.Replace('-', '+').Replace('_', '/');
            return Convert.FromBase64String(s.PadRight(s.Length + (4 - s.Length % 4) % 4, '='));
        }
    }
}
