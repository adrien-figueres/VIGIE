using System;
using System.Collections.Generic;
using Vigie.Core;

namespace Vigie.Tests
{
    internal static class TextTests
    {
        public static void VersionIsPaddedWithZeros()
        {
            Check.Equal("0.017.01", VersionVigie.Formater(new Version(0, 17, 1, 0)));
            Check.Equal("9.999.99", VersionVigie.Formater(new Version(9, 999, 99, 0)));
        }

        public static void PowerShellJsonIsAlwaysAList()
        {
            List<Row> single = Json.ToRows("{\"Nom\":\"C\",\"Taille\":12,\"Actif\":true}");
            List<Row> several = Json.ToRows("[{\"Nom\":\"C\"},{\"Nom\":\"D\"}]");

            Check.Equal(1, single.Count);
            Check.Equal("C", single[0].S("Nom"));
            Check.Equal(12.0, single[0].N("Taille"));
            Check.True(single[0].B("Actif"), "booléen lu");
            Check.Equal("", single[0].S("Absent"));
            Check.Equal(2, several.Count);
            Check.Equal(0, Json.ToRows("pas du JSON").Count);
            Check.Equal(0, Json.ToRows(null).Count);
        }
    }
}
