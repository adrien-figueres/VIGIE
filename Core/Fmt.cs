using System;
using System.Globalization;

namespace Vigie.Core
{
    public static class Fmt
    {
        private static readonly string[] Units = { "o", "Ko", "Mo", "Go", "To", "Po" };

        public static string Size(double bytes)
        {
            if (bytes <= 0)
            {
                return "0 o";
            }
            var i = 0;
            while (bytes >= 1024 && i < Units.Length - 1)
            {
                bytes /= 1024;
                i++;
            }
            return bytes.ToString(i == 0 ? "0" : bytes < 10 ? "0.00" : bytes < 100 ? "0.0" : "0", CultureInfo.CurrentCulture) + " " + Units[i];
        }

        public static string Rate(double bytesPerSecond) => Size(bytesPerSecond) + "/s";

        public static string Pct(double ratio) => Math.Round(ratio * 100) + " %";

        public static string Span(TimeSpan t)
        {
            if (t.TotalDays >= 1)
            {
                return (int)t.TotalDays + " j " + t.Hours + " h";
            }
            if (t.TotalHours >= 1)
            {
                return (int)t.TotalHours + " h " + t.Minutes + " min";
            }
            return t.Minutes + " min";
        }
    }
}
