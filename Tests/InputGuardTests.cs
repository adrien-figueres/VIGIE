using System;
using System.IO;
using Vigie.Core;
using Vigie.Core.Ad;
using Vigie.Core.Connect;
using Vigie.Core.Sched;
using Vigie.Core.Virt;

namespace Vigie.Tests
{
    /// <summary>Contrôles placés avant un script, une suppression, un téléchargement ou un filtre LDAP.</summary>
    internal static class InputGuardTests
    {
        public static void CleaningRefusesDangerousRoots()
        {
            string windowsFolder = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            string profileFolder = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string[] refusedRoots = { null, "", @"\\serveur\partage", @"\\?\C:\Temp", "C:", "C:dossier", @"C:\", @"C:\Temp\*", windowsFolder, profileFolder, Path.Combine(windowsFolder, @"Temp\..") };

            foreach (string root in refusedRoots)
            {
                Check.False(IsSafeRoot(root), "racine acceptée : " + root);
            }
        }

        public static void RemoteNameNeverLeavesTheFolder()
        {
            string[] hostileNames = { @"..\..\Démarrage\x.bat", "../../x", "..", ".", "", "a:b", "NUL", "nul.txt", "x\u0001y", "fin. " };

            foreach (string remoteName in hostileNames)
            {
                string localName = RemoteNames.LocalName(remoteName);
                string fullPath = Path.GetFullPath(Path.Combine(@"C:\cible", localName));

                Check.Equal(@"C:\cible", Path.GetDirectoryName(fullPath));
                Check.Equal(-1, localName.IndexOfAny(Path.GetInvalidFileNameChars()));
            }
        }

        public static void DownloadStaysOnAllowedHosts()
        {
            string[] allowedHosts = { "releases.ubuntu.com", ".debian.org" };

            Check.True(IsoFetcher.IsAllowed(new Uri("https://releases.ubuntu.com/a.iso"), allowedHosts), "hôte exact");
            Check.True(IsoFetcher.IsAllowed(new Uri("https://cdimage.debian.org/a.iso"), allowedHosts), "sous-domaine");
            Check.False(IsoFetcher.IsAllowed(new Uri("http://releases.ubuntu.com/a.iso"), allowedHosts), "http");
            Check.False(IsoFetcher.IsAllowed(new Uri("https://releases.ubuntu.com:8443/a.iso"), allowedHosts), "port");
            Check.False(IsoFetcher.IsAllowed(new Uri("https://releases.ubuntu.com@pirate.example/a.iso"), allowedHosts), "identifiants");
            Check.False(IsoFetcher.IsAllowed(new Uri("https://pirate-debian.org/a.iso"), allowedHosts), "suffixe trompeur");
        }

        public static void PackageNamesCannotBecomeOptionsOrCommands()
        {
            Check.True(PkgScripts.IsValidName("libstdc++6"), "nom courant");
            Check.False(PkgScripts.IsValidName("--force"), "option");
            Check.False(PkgScripts.IsValidName("vim; reboot"), "commande");
            Check.False(PkgScripts.IsValidName("vim\nreboot"), "saut de ligne");
            Check.False(PkgScripts.IsValidName("vim\n"), "saut de ligne final");
            Check.False(PkgScripts.IsValidName("$(reboot)"), "substitution");
        }

        public static void LdapFilterIsEscaped()
        {
            string escaped = AdNames.Filter("*)(objectClass=*");

            Check.Equal(-1, escaped.IndexOfAny(new[] { '*', '(', ')' }));
        }

        public static void DnsNameCannotCarryArguments()
        {
            Check.True(AdNames.IsDnsName("pc-01.exemple.local"), "nom courant");
            Check.False(AdNames.IsDnsName("pc-01 /admin"), "argument");
            Check.False(AdNames.IsDnsName("pc-01\n"), "saut de ligne final");
            Check.False(AdNames.IsDnsName(null), "absent");
        }

        public static void QuotedPathKeepsItsClosingQuote()
        {
            Check.Equal("\"C:\\Données\"", SchedText.Quote(@"C:\Données"));
            Check.Equal("\"D:\\\\\"", SchedText.Quote(@"D:\"));
        }

        public static void FirewallFieldsRefuseInvalidValues()
        {
            Check.True(FwPlan.CheckPorts("80,443") == null, "ports valides");
            Check.True(FwPlan.CheckPorts("99999") != null, "port hors bornes");
            Check.True(FwPlan.CheckPorts("80'; Stop-Service x") != null, "injection par les ports");
            Check.True(FwPlan.CheckAddresses("192.168.1.0/24") == null, "plage valide");
            Check.True(FwPlan.CheckAddresses("192.168.1.0/99") != null, "masque invalide");
        }

        public static void NetworkRangesAreParsedStrictly()
        {
            Check.True(IsRange("10.80.1.0/24"), "plage valide");
            Check.False(IsRange("10.80.1.0/33"), "masque invalide");
            Check.False(IsRange("10.80.1.0/24; reboot"), "commande");
        }

        private static bool IsSafeRoot(string root)
        {
            string reason;

            return CleanEngine.IsSafeRoot(root, out reason);
        }

        private static bool IsRange(string text)
        {
            Cidr range;

            return Cidr.TryParse(text, out range);
        }
    }
}
