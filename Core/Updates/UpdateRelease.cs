using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Vigie.Core.Updates
{
    /// <summary>Une version publiée sur GitHub : son numéro, l'adresse de Vigie.exe et son empreinte SHA-256.</summary>
    public sealed class UpdateRelease
    {
        public const string Repository = "adrien-figueres/VIGIE";
        private const string AssetName = "Vigie.exe";
        private const long MaximumBytes = 200L * 1024 * 1024;

        // Même format que build.ps1 : v0.000.00, zéros compris.
        private static readonly Regex TagFormat = new Regex(@"^v([0-9])\.([0-9]{3})\.([0-9]{2})\z", RegexOptions.CultureInvariant);
        private static readonly Regex DigestFormat = new Regex(@"^sha256:([0-9a-fA-F]{64})\z", RegexOptions.CultureInvariant);

        public Version Version { get; private set; }
        public string DownloadUrl { get; private set; }
        public string Sha256 { get; private set; }
        public long Size { get; private set; }

        public string DisplayVersion => VersionVigie.Formater(Version);

        /// <summary>Lit une étiquette comme v1.001.02 ; null si elle ne suit pas exactement ce format.</summary>
        public static Version ParseTag(string tag)
        {
            Match match = TagFormat.Match(tag ?? "");

            if (!match.Success)
            {
                return null;
            }
            return new Version(ReadNumber(match.Groups[1]), ReadNumber(match.Groups[2]), ReadNumber(match.Groups[3]));
        }

        /// <summary>L'assembly porte quatre nombres (1.1.2.0), l'étiquette trois : le quatrième ne compte pas.</summary>
        public static bool IsNewer(Version candidate, Version current)
        {
            Version comparableCandidate = new Version(candidate.Major, candidate.Minor, candidate.Build);
            Version comparableCurrent = new Version(current.Major, current.Minor, current.Build);

            return comparableCandidate > comparableCurrent;
        }

        /// <summary>Lit la réponse de GitHub. Lève UpdateException si la release est incomplète ou inattendue.</summary>
        public static UpdateRelease Parse(string json)
        {
            List<Row> rows = Json.ToRows(json);
            Version version;

            if (rows.Count != 1)
            {
                throw new UpdateException("Réponse de GitHub illisible.");
            }
            version = ParseTag(rows[0].S("tag_name"));
            if (version == null)
            {
                throw new UpdateException("La dernière release n'a pas un numéro de version au format v0.000.00.");
            }
            foreach (Row asset in rows[0].Rows("assets"))
            {
                if (string.Equals(asset.S("name"), AssetName, StringComparison.Ordinal))
                {
                    return FromAsset(version, asset);
                }
            }
            throw new UpdateException("La release " + VersionVigie.Formater(version) + " ne contient pas " + AssetName + ".");
        }

        private static UpdateRelease FromAsset(Version version, Row asset)
        {
            string expectedUrl = "https://github.com/" + Repository + "/releases/download/v" + VersionVigie.Formater(version) + "/" + AssetName;
            Match digest = DigestFormat.Match(asset.S("digest"));
            long size = asset.L("size");

            if (!digest.Success)
            {
                throw new UpdateException("La release ne donne pas l'empreinte SHA-256 de " + AssetName + ".");
            }
            if (size <= 0 || size > MaximumBytes)
            {
                throw new UpdateException("La taille annoncée de " + AssetName + " est inattendue.");
            }
            if (!string.Equals(asset.S("browser_download_url"), expectedUrl, StringComparison.OrdinalIgnoreCase))
            {
                throw new UpdateException("L'adresse de téléchargement annoncée est inattendue.");
            }
            return new UpdateRelease
            {
                Version = version,
                DownloadUrl = expectedUrl,
                Sha256 = digest.Groups[1].Value.ToLowerInvariant(),
                Size = size
            };
        }

        private static int ReadNumber(Group group)
        {
            return int.Parse(group.Value, NumberStyles.None, CultureInfo.InvariantCulture);
        }
    }
}
