namespace Vigie.Core.Licensing
{
    /// <summary>
    /// Valeurs publiques du service de compte, voir docs\MISE-EN-SERVICE-COMPTES.md.
    /// La clé publique ne protège rien par elle-même : elle peut figurer dans l'exécutable.
    /// La clé privée de signature ne doit jamais y entrer.
    /// </summary>
    public static class LicenseConfig
    {
        /// <summary>Par exemple https://raxolyth.com/api/vigie/v1, sans barre finale.</summary>
        public const string ApiUrl = "";

        /// <summary>Base64 de X puis Y (P-256). Sans clé, aucun jeton n'est accepté : Vigie reste en Gratuite.</summary>
        public const string PublicKey = "";

        public static bool Configured => ApiUrl.Length > 0 && PublicKey.Length > 0;
    }
}
