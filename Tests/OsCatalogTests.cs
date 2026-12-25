using System;
using System.Linq;
using Vigie.Core.Virt;

namespace Vigie.Tests
{
    /// <summary>Systèmes Windows proposés à la création d'une VM.</summary>
    internal static class OsCatalogTests
    {
        public static void WindowsTenAndElevenAreOffered()
        {
            string[] expectedIdentifiers = { "windows", "windows10" };

            foreach (string identifier in expectedIdentifiers)
            {
                OsEntry system = OsCatalog.All.Single(entry => entry.Id == identifier);
                Uri downloadPage = new Uri(system.DownloadPage);

                Check.True(system.LocalIso, "ISO fourni : " + identifier);
                Check.Equal(VmBoot.Windows, system.Boot);
                Check.Equal("windows", system.Family);
                Check.Equal("https", downloadPage.Scheme);
                Check.Equal("www.microsoft.com", downloadPage.Host);
            }
        }

        public static void SystemIdentifiersAreUnique()
        {
            int distinctCount = OsCatalog.All.Select(entry => entry.Id).Distinct().Count();

            Check.Equal(OsCatalog.All.Count, distinctCount);
        }
    }
}
