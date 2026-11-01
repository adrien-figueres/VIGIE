using System;
using System.IO;
using System.Linq;

namespace Vigie.Core.Licensing
{
    public sealed class LicenseServer
    {
        public readonly string Id, Name, ApiUrl, PublicKey;

        public LicenseServer(string id, string name, string apiUrl, string publicKey)
        {
            Id = id;
            Name = name;
            ApiUrl = apiUrl;
            PublicKey = publicKey;
        }

        public string Host => Uri.TryCreate(ApiUrl, UriKind.Absolute, out var u) ? u.Authority : "";
    }

    /// <summary>
    /// Valeurs publiques du service de compte, voir docs\MISE-EN-SERVICE-COMPTES.md.
    /// La clé publique ne protège rien par elle-même : elle peut figurer dans l'exécutable.
    /// La clé privée de signature ne doit jamais y entrer.
    /// </summary>
    public static class LicenseConfig
    {
        /// <summary>Sans barre finale.</summary>
        public const string ApiUrl = "https://raxolyth.com/api/vigie/v1";

        /// <summary>Base64 de X puis Y (P-256). Sans clé, aucun jeton n'est accepté : Vigie reste en Gratuite.</summary>
        public const string PublicKey = "6kAdb9deBdIA4fmzv1IufXZgReKdnJFZEb7Th724E4WfF0Zlpw7cJ2hS30XEbwl2aCJVa0NrJIoDWWidkaWy3w==";

        // publish.ps1 -Public retire le serveur Local : la clé de dev signerait sinon des licences
        // valables chez les clients.
        public static readonly LicenseServer[] Servers =
        {
            new LicenseServer("", "Production", ApiUrl, PublicKey),
#if VIGIE_TEST
            new LicenseServer("local", "Local", "http://localhost:8082/api/vigie/v1", "5xV0TH8adwjUO0+n1Tb5q9GuzfsRGZm4hbNE0zxZWj3wMh9E+o8alpfzveGOHbTb9sIUZZ3YnrIIxOB0l5NDaA=="),
#endif
        };

        public static LicenseServer Current { get; private set; } = Servers[0];
        public static bool Switchable => Servers.Length > 1;
        public static bool Configured => Current.ApiUrl.Length > 0 && Current.PublicKey.Length > 0;

        private static string ChoiceFile => Path.Combine(Settings.DataDir, "serveur-test.txt");

        public static void RestoreChoice()
        {
            if (!Switchable || Settings.Current.Ghost) return;
            try
            {
                if (!File.Exists(ChoiceFile)) return;
                var id = File.ReadAllText(ChoiceFile).Trim();
                Current = Servers.FirstOrDefault(s => s.Id == id) ?? Current;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        public static void Choose(LicenseServer server)
        {
            Current = server;
            if (!Settings.Writable) return;
            try
            {
                Directory.CreateDirectory(Settings.DataDir);
                File.WriteAllText(ChoiceFile, server.Id);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
