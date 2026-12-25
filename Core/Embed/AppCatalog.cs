using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Vigie.Core.Embed
{
    /// <summary>Application lançable : un raccourci du menu Démarrer, ou un exécutable choisi à la main.</summary>
    public sealed class AppEntry
    {
        public string Name { get; set; }
        public string Path { get; set; }
        public string Args { get; set; }
        public string WorkDir { get; set; }
        /// <summary>Raccourci d'origine : relancé tel quel quand Vigie est élevé, pour que l'application ne le soit pas.</summary>
        public string Lnk { get; set; }

        [ScriptIgnore] public ImageSource Icon { get; set; }
        [ScriptIgnore] public string Key => (Path ?? "").ToLowerInvariant() + "|" + (Args ?? "");
    }

    /// <summary>
    /// Applications installées, lues dans les raccourcis du menu Démarrer (communs et de l'utilisateur), et épinglées gardées
    /// dans Vigie.data\applis.json. Les applications du Store ne sont pas listées : leur fenêtre appartient à un hôte de Windows
    /// qui refuse d'être incrusté.
    /// </summary>
    public static class AppCatalog
    {
        private static string PinFile => System.IO.Path.Combine(Settings.DataDir, "applis.json");
        private static readonly string[] Noise = { "uninstall", "désinstall", "desinstall", "unins000", "readme", "lisez", "license", "licence", "release notes", "help", "aide" };

        public static Task<List<AppEntry>> Scan() => Task.Run(() =>
        {
            var self = Assembly.GetEntryAssembly().Location;
            var roots = new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu),
                Environment.GetFolderPath(Environment.SpecialFolder.StartMenu)
            };
            var found = new Dictionary<string, AppEntry>();
            var shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
            try
            {
                foreach (var root in roots.Where(Directory.Exists))
                {
                    foreach (var lnk in SafeFiles(root, "*.lnk"))
                    {
                        var name = System.IO.Path.GetFileNameWithoutExtension(lnk);
                        if (Noise.Any(n => name.IndexOf(n, StringComparison.OrdinalIgnoreCase) >= 0))
                        {
                            continue;
                        }
                        var e = Resolve(shell, lnk, name);
                        if (e == null || string.Equals(e.Path, self, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }
                        if (System.IO.Path.GetFileName(e.Path).StartsWith("unins", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }
                        if (!found.ContainsKey(e.Key))
                        {
                            found[e.Key] = e;
                        }
                    }
                }
            }
            finally
            {
                Marshal.FinalReleaseComObject(shell);
            }
            var list = found.Values.OrderBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
            foreach (var e in list)
            {
                e.Icon = IconOf(e.Path);
            }
            return list;
        });

        private static IEnumerable<string> SafeFiles(string root, string pattern)
        {
            var stack = new Stack<string>();
            stack.Push(root);
            while (stack.Count > 0)
            {
                var dir = stack.Pop();
                string[] files = null, subs = null;
                try
                {
                    files = Directory.GetFiles(dir, pattern);
                    subs = Directory.GetDirectories(dir);
                }
                catch { }
                if (files != null)
                {
                    foreach (var f in files)
                    {
                        yield return f;
                    }
                }
                if (subs != null)
                {
                    foreach (var s in subs)
                    {
                        stack.Push(s);
                    }
                }
            }
        }

        private static AppEntry Resolve(object shell, string lnk, string name)
        {
            try
            {
                var sc = shell.GetType().InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { lnk });
                try
                {
                    string Prop(string p) => sc.GetType().InvokeMember(p, BindingFlags.GetProperty, null, sc, null) as string;
                    var target = Prop("TargetPath");
                    if (string.IsNullOrEmpty(target) || !target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(target))
                    {
                        return null;
                    }
                    return new AppEntry { Name = name, Path = target, Args = Prop("Arguments") ?? "", WorkDir = Prop("WorkingDirectory"), Lnk = lnk };
                }
                finally
                {
                    Marshal.FinalReleaseComObject(sc);
                }
            }
            catch
            {
                return null;
            }
        }

        /// <summary>Icône de l'exécutable, gelée pour passer d'un fil à l'autre ; null si Windows n'en donne pas.</summary>
        public static ImageSource IconOf(string path)
        {
            try
            {
                using (var ico = System.Drawing.Icon.ExtractAssociatedIcon(path))
                {
                    if (ico == null)
                    {
                        return null;
                    }
                    var src = Imaging.CreateBitmapSourceFromHIcon(ico.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                    src.Freeze();
                    return src;
                }
            }
            catch
            {
                return null;
            }
        }

        /// <summary>Entrée pour un exécutable choisi à la main.</summary>
        public static AppEntry FromExe(string path) => new AppEntry
        {
            Name = FileVersionInfo.GetVersionInfo(path).FileDescription is string d && d.Trim().Length > 0 ? d.Trim() : System.IO.Path.GetFileNameWithoutExtension(path),
            Path = path,
            Args = "",
            WorkDir = System.IO.Path.GetDirectoryName(path),
            Icon = IconOf(path)
        };

        // ---------- Épinglées ----------

        public static List<AppEntry> LoadPinned()
        {
            try
            {
                if (!File.Exists(PinFile))
                {
                    return new List<AppEntry>();
                }
                var list = Json.Read<List<AppEntry>>(File.ReadAllText(PinFile)) ?? new List<AppEntry>();
                // Un fichier retouché ne doit jamais faire lancer autre chose qu'un exécutable présent.
                list = list.Where(e => e != null && !string.IsNullOrEmpty(e.Path) && e.Path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(e.Path)).ToList();
                foreach (var e in list)
                {
                    if (e.Lnk != null && (!e.Lnk.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) || !File.Exists(e.Lnk)))
                    {
                        e.Lnk = null;
                    }
                    e.Icon = IconOf(e.Path);
                }
                return list;
            }
            catch
            {
                return new List<AppEntry>();
            }
        }

        public static void SavePinned(IEnumerable<AppEntry> pinned)
        {
            if (!Settings.Writable)
            {
                return; // mode Fantôme ou emplacement en lecture seule : tout reste en mémoire
            }
            try
            {
                Directory.CreateDirectory(Settings.DataDir);
                File.WriteAllText(PinFile, Json.Write(pinned.Select(e => new AppEntry { Name = e.Name, Path = e.Path, Args = e.Args, WorkDir = e.WorkDir, Lnk = e.Lnk }).ToList()));
            }
            catch (Exception ex)
            {
                Journal.Note("Applications épinglées non enregistrées", ex.Message, JournalLevel.Warning);
            }
        }
    }
}
