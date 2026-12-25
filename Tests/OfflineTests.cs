using System;
using System.IO;
using System.Reflection;
using System.Resources;
using Vigie.Core;

namespace Vigie.Tests
{
    /// <summary>Vigie fonctionne hors ligne : ses logos sont embarqués dans l'exécutable.</summary>
    internal static class OfflineTests
    {
        public static void EveryLogoIsEmbedded()
        {
            Assembly vigieAssembly = typeof(Settings).Assembly;

            using (Stream resourceStream = vigieAssembly.GetManifestResourceStream("Vigie.g.resources"))
            using (ResourceSet resources = new ResourceSet(resourceStream))
            {
                foreach (string logoFile in Vigie.Visual.Logo.FileNames)
                {
                    Check.True(resources.GetObject("assets/logos/" + logoFile + ".png") != null, "logo " + logoFile + " embarqué");
                }
            }
        }
    }
}
