using System;
using System.Globalization;
using System.Reflection;

namespace Vigie.Core
{
    /// <summary>Version affichée, au format 0.000.00. Elle vient de Directory.Build.props par l'assembly.</summary>
    public static class VersionVigie
    {
        public static string Texte => Formater(Assembly.GetExecutingAssembly().GetName().Version);

        public static string Formater(Version version)
        {
            return string.Format(CultureInfo.InvariantCulture, "{0}.{1:000}.{2:00}", version.Major, version.Minor, version.Build);
        }
    }
}
