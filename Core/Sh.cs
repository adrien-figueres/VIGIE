using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace Vigie.Core
{
    public sealed class ShResult
    {
        public int Code;
        public string Out = "";
        public string Err = "";
        public bool Canceled;
        public bool Ok => Code == 0 && !Canceled;
    }

    /// <summary>Exécution de processus externes : cmd, PowerShell, ou binaire direct, avec sortie en flux.</summary>
    public static class Sh
    {
        private static readonly Encoding Oem = GetOem();

        private static Encoding GetOem()
        {
            try
            {
                return Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.OEMCodePage);
            }
            catch
            {
                return Encoding.UTF8;
            }
        }

        public static string System32(string file) => Path.Combine(Environment.SystemDirectory, file);

        public static string Explorer => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");

        /// <summary>
        /// Chemin absolu d'un outil Windows désigné par son seul nom. Ni CreateProcess ni ShellExecute ne doivent
        /// le chercher : ils commenceraient à côté de Vigie. Une URI ou un chemin passe tel quel.
        /// </summary>
        public static string Locate(string tool)
        {
            if (tool.IndexOfAny(new[] { ':', '\\', '/' }) >= 0)
            {
                return tool;
            }
            var dirs = new[]
            {
                Environment.SystemDirectory,
                Path.GetDirectoryName(Explorer),
                System32(@"WindowsPowerShell\v1.0"),
                // Alias des applications du Store, comme l'Assistance rapide.
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Microsoft\WindowsApps")
            };
            return dirs.Select(d => Path.Combine(d, tool)).FirstOrDefault(File.Exists) ?? System32(tool);
        }

        public static Task<ShResult> Run(string file, string args, Action<string> onLine = null,
            CancellationToken ct = default, Encoding encoding = null)
        {
            return Task.Run(() =>
            {
                var result = new ShResult();
                var psi = new ProcessStartInfo(file, args)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    // cmd cherche d'abord les commandes dans le dossier courant, qui est souvent celui de Vigie.
                    WorkingDirectory = Environment.SystemDirectory,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = encoding ?? Oem,
                    StandardErrorEncoding = encoding ?? Oem
                };

                var so = new StringBuilder();
                var se = new StringBuilder();
                try
                {
                    using var p = new Process { StartInfo = psi };
                    p.OutputDataReceived += (s, e) =>
                    {
                        if (e.Data == null)
                        {
                            return;
                        }
                        lock (so)
                        {
                            so.AppendLine(e.Data);
                        }
                        onLine?.Invoke(e.Data);
                    };
                    p.ErrorDataReceived += (s, e) =>
                    {
                        if (e.Data == null)
                        {
                            return;
                        }
                        lock (se)
                        {
                            se.AppendLine(e.Data);
                        }
                        onLine?.Invoke(e.Data);
                    };
                    p.Start();
                    p.BeginOutputReadLine();
                    p.BeginErrorReadLine();

                    using (ct.Register(() => KillTree(p)))
                    {
                        p.WaitForExit();
                    }

                    result.Canceled = ct.IsCancellationRequested;
                    result.Code = p.ExitCode;
                }
                catch (Exception ex)
                {
                    result.Code = -1;
                    se.AppendLine(ex.Message);
                    onLine?.Invoke(ex.Message);
                }

                result.Out = so.ToString();
                result.Err = se.ToString();
                return result;
            });
        }

        public static Task<ShResult> Cmd(string line, Action<string> onLine = null, CancellationToken ct = default)
            => Run(System32("cmd.exe"), "/d /s /c \"" + line + "\"", onLine, ct);

        /// <summary>Exécute un script PowerShell 5.1 (présent sur tous les Windows ciblés).</summary>
        public static Task<ShResult> Ps(string script, Action<string> onLine = null, CancellationToken ct = default)
        {
            var full = "$ProgressPreference='SilentlyContinue';[Console]::OutputEncoding=[Text.Encoding]::UTF8;" + script;
            var b64 = Convert.ToBase64String(Encoding.Unicode.GetBytes(full));
            return Run(System32(@"WindowsPowerShell\v1.0\powershell.exe"), "-NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand " + b64,
                onLine, ct, new UTF8Encoding(false));
        }

        /// <summary>
        /// Exécute un script dont la sortie est sérialisée en JSON. Résultat toujours normalisé en liste de lignes,
        /// même si PowerShell renvoie un objet seul. Liste vide en cas d'échec.
        /// </summary>
        public static async Task<List<Row>> PsRows(string script, int depth = 3, CancellationToken ct = default)
        {
            var r = await Ps("@(" + script + ") | ConvertTo-Json -Compress -Depth " + depth, null, ct).ConfigureAwait(false);
            return Json.ToRows(r.Out);
        }

        private static void KillTree(Process p)
        {
            try
            {
                using var k = Process.Start(new ProcessStartInfo(System32("taskkill.exe"), "/T /F /PID " + p.Id)
                {
                    CreateNoWindow = true,
                    UseShellExecute = false
                });
                k?.WaitForExit(3000);
            }
            catch { }
        }
    }

    /// <summary>Ligne de résultat JSON avec accès tolérant aux champs absents.</summary>
    public sealed class Row
    {
        private readonly Dictionary<string, object> _d;
        public Row(Dictionary<string, object> d) { _d = d; }

        public object this[string k] => _d.TryGetValue(k, out var v) ? v : null;
        public string S(string k) => this[k]?.ToString() ?? "";
        public bool B(string k) => this[k] is bool b ? b : string.Equals(S(k), "true", StringComparison.OrdinalIgnoreCase);
        public double N(string k) => double.TryParse(S(k), NumberStyles.Any, CultureInfo.CurrentCulture, out var d) ? d
            : double.TryParse(S(k), NumberStyles.Any, CultureInfo.InvariantCulture, out d) ? d : 0;
        public long L(string k) => (long)N(k);

        public IEnumerable<Row> Rows(string k)
        {
            if (this[k] is Dictionary<string, object> one)
            {
                return new[] { new Row(one) };
            }
            if (this[k] is IEnumerable e && !(this[k] is string))
            {
                return e.OfType<Dictionary<string, object>>().Select(x => new Row(x));
            }
            return Enumerable.Empty<Row>();
        }
    }

    public static class Json
    {
        private static JavaScriptSerializer New() => new JavaScriptSerializer { MaxJsonLength = int.MaxValue, RecursionLimit = 64 };

        public static string Write(object o) => New().Serialize(o);
        public static T Read<T>(string json) => New().Deserialize<T>(json);

        public static List<Row> ToRows(string json)
        {
            var rows = new List<Row>();
            if (string.IsNullOrWhiteSpace(json))
            {
                return rows;
            }
            try
            {
                var o = New().DeserializeObject(json.Trim());
                if (o is Dictionary<string, object> d)
                {
                    rows.Add(new Row(d));
                }
                else if (o is IEnumerable e)
                {
                    rows.AddRange(e.OfType<Dictionary<string, object>>().Select(x => new Row(x)));
                }
            }
            catch { }
            return rows;
        }

        public static string[] Strings(object o)
        {
            if (o is string s)
            {
                return new[] { s };
            }
            if (o is IEnumerable e)
            {
                return e.Cast<object>().Where(x => x != null).Select(x => x.ToString()).ToArray();
            }
            return new string[0];
        }
    }
}
