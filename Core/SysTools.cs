using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Xml.Linq;
using Microsoft.Win32;
using Vigie.Visual;

namespace Vigie.Core
{
    // ---------- Modèles ----------

    public sealed class ProcRow : INotifyPropertyChanged
    {
        private double _cpu;
        private long _mem;
        private string _user = "", _path = "", _company = "", _signature = "";

        public int Pid { get; set; }
        public int Parent { get; set; }
        public int Session { get; set; }
        public long Created { get; set; }
        public string Name { get; set; }
        public long LastTicks;

        public double Cpu
        {
            get => _cpu;
            set
            {
                if (Math.Abs(_cpu - value) < .0005)
                {
                    return;
                }
                _cpu = value;
                Raise(nameof(Cpu));
                Raise(nameof(CpuText));
                Raise(nameof(CpuLevel));
                Raise(nameof(Tone));
            }
        }
        public long Memory
        {
            get => _mem;
            set
            {
                if (_mem == value)
                {
                    return;
                }
                _mem = value;
                Raise(nameof(Memory));
                Raise(nameof(MemoryText));
                Raise(nameof(MemLevel));
                Raise(nameof(Tone));
            }
        }
        public string User
        {
            get => _user;
            set
            {
                if (_user == value)
                {
                    return;
                }
                _user = value;
                Raise(nameof(User));
            }
        }
        public string Path
        {
            get => _path;
            set
            {
                if (_path == value)
                {
                    return;
                }
                _path = value;
                Raise(nameof(Path));
                Raise(nameof(CompanyText));
                Raise(nameof(Tone));
            }
        }
        public string Company
        {
            get => _company;
            set
            {
                if (_company == value)
                {
                    return;
                }
                _company = value;
                Raise(nameof(Company));
                Raise(nameof(CompanyText));
                Raise(nameof(Tone));
            }
        }
        public string Signature
        {
            get => _signature;
            set
            {
                if (_signature == value)
                {
                    return;
                }
                _signature = value;
                Raise(nameof(Signature));
                Raise(nameof(SigTone));
                Raise(nameof(Tone));
            }
        }

        // Seuils lisibles plutôt qu'exacts : part de toute la machine pour le CPU, mémoire privée pour la RAM.
        public string CpuLevel => _cpu >= .25 ? "Bad" : _cpu >= .05 ? "Warn" : "";
        public string MemLevel => _mem >= 1536L * 1024 * 1024 ? "Bad" : _mem >= 400L * 1024 * 1024 ? "Warn" : "";
        public string SigTone => SysTools.SigTone(_signature);
        // Les processus du noyau (vmmemWSL, Memory Compression) n'ont qu'un nom pour chemin : rien à attribuer ni à vérifier.
        public bool OnDisk => _path.IndexOf('\\') >= 0;
        public bool UnknownPublisher => _company.Length == 0 && OnDisk;
        public string CompanyText => UnknownPublisher ? "Éditeur inconnu" : _company;

        /// <summary>Couleur de la ligne : le rouge prime, puis la provenance douteuse, puis la consommation moyenne.</summary>
        public string Tone => CpuLevel == "Bad" || MemLevel == "Bad" || SigTone == "Bad" ? "Bad"
            : SigTone == "Trust" || (UnknownPublisher && SigTone != "Good") ? "Trust"
            : CpuLevel == "Warn" || MemLevel == "Warn" ? "Warn" : "";

        public string CpuText => _cpu < .001 ? "0" : (_cpu * 100).ToString("0.0", CultureInfo.CurrentCulture);
        public string MemoryText => Fmt.Size(_mem);

        public event PropertyChangedEventHandler PropertyChanged;
        private void Raise(string n) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
    }

    public sealed class TopItem
    {
        public string Name { get; set; }
        public string Value { get; set; }
        public string Level { get; set; }
    }

    public sealed class SvcRow : INotifyPropertyChanged
    {
        private string _state;
        public string Name { get; set; }
        public string Display { get; set; }
        public string Description { get; set; }
        public string State
        {
            get => _state;
            set
            {
                _state = value;
                Raise(nameof(State));
                Raise(nameof(Running));
                Raise(nameof(StateText));
                Raise(nameof(StartText));
                Raise(nameof(Flag));
                Raise(nameof(Note));
            }
        }
        public string StartMode { get; set; }
        public bool Delayed { get; set; }
        public bool Triggered { get; set; }
        public string Account { get; set; }
        public string Path { get; set; }
        public string Company { get; set; }
        public bool NonMicrosoft { get; set; }
        public int ExitCode { get; set; }
        public int SpecificExit { get; set; }

        public bool Running => State == "Running";
        public bool Stopped => State == "Stopped";
        public bool Auto => StartMode == "Auto";
        public bool AutoStopped => Auto && Stopped;
        public bool Failed => AutoStopped && ExitCode != 0 && ExitCode != 1077;

        public string StateText => State switch
        {
            "Running" => "En cours", "Stopped" => "Arrêté", "Paused" => "En pause", "Start Pending" => "Démarrage…",
            "Stop Pending" => "Arrêt…", "Continue Pending" => "Reprise…", "Pause Pending" => "Mise en pause…", _ => State
        };

        public string StartText => StartMode switch
        {
            "Auto" => Delayed ? "Automatique (différé)" : "Automatique", "Manual" => "Manuel", "Disabled" => "Désactivé",
            "Boot" => "Démarrage", "System" => "Système", _ => StartMode
        };

        /// <summary>Failed : échec réel. Warn : automatique arrêté sans déclencheur. Soft : arrêt normal (déclenché ou différé achevé).</summary>
        public string Flag => Failed ? "Bad" : AutoStopped && !Triggered && !Delayed ? "Warn" : "";

        public string Note => Failed ? "Échec au démarrage, code " + (ExitCode == 1066 ? (SpecificExit < 0 ? "0x" + SpecificExit.ToString("X8") : SpecificExit.ToString()) : ExitCode.ToString())
            : !AutoStopped ? ""
            : Triggered ? "Démarre sur déclencheur : arrêt normal"
            : Delayed ? "Démarrage différé : arrêt souvent normal"
            : "Automatique mais arrêté";

        public event PropertyChangedEventHandler PropertyChanged;
        private void Raise(string n) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
    }

    public sealed class StartupItem : INotifyPropertyChanged
    {
        private string _state = "", _signature = "";
        public string Kind { get; set; }           // Registre / Dossier / Tâche / Service
        public string Source { get; set; }
        public string Name { get; set; }
        public string Command { get; set; }
        public string Target { get; set; } = "";
        public string Publisher { get; set; } = "";
        public string Impact { get; set; } = "—";
        public bool Missing { get; set; }
        public bool CanToggle { get; set; }
        public bool Enabled { get; set; } = true;
        public RegistryHive ApprovedHive;
        public string ApprovedKey;                 // Run, Run32 ou StartupFolder
        public string ApprovedValue;
        public string ToggleHint { get; set; } = "";

        public string State
        {
            get => _state;
            set
            {
                _state = value;
                Raise(nameof(State));
            }
        }
        public string Signature
        {
            get => _signature;
            set
            {
                _signature = value;
                Raise(nameof(Signature));
                Raise(nameof(SigTone));
                Raise(nameof(Flag));
                Raise(nameof(Note));
            }
        }
        public string SigTone => SysTools.SigTone(_signature);
        public string Flag => SigTone == "Bad" ? "Bad" : Missing ? "Warn" : SigTone == "Trust" ? "Trust" : "";
        public string Note => Missing ? "Fichier cible introuvable" : SigTone == "Bad" ? "Signature altérée" : SigTone == "Trust" ? "Provenance à vérifier" : "";

        public event PropertyChangedEventHandler PropertyChanged;
        private void Raise(string n) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
    }

    public sealed class SignatureInfo
    {
        public string Status, Signer;
        public string Text => Status == "Valid" ? "Signé" + (string.IsNullOrEmpty(Signer) ? "" : " · " + Signer)
            : Status == "NotSigned" ? "Non signé"
            : Status == "HashMismatch" ? "Signature altérée"
            : Status == "NotTrusted" ? "Signataire non approuvé"
            : string.IsNullOrEmpty(Status) || Status == "UnknownError" ? "Vérification impossible" : Status;
    }

    public sealed class ProcSample
    {
        public int Pid, Parent, Session;
        public string Name;
        public long Ticks, WsPrivate, Created;
    }

    // ---------- Services système ----------

    public static class SysTools
    {
        private static readonly HashSet<string> Critical = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "csrss", "wininit", "smss", "lsass", "services", "winlogon", "system", "registry", "memory compression" };

        /// <summary>Services dont l'arrêt peut rendre la machine instable : confirmation renforcée.</summary>
        public static readonly HashSet<string> SensitiveServices = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "RpcSs", "RpcEptMapper", "DcomLaunch", "LSM", "SamSs", "EventLog", "Winmgmt", "CryptSvc", "BFE", "mpssvc", "Dhcp", "Dnscache", "nsi", "Schedule" };

        /// <summary>Lecture du libellé de <see cref="SignatureInfo.Text"/>. Trust : aucun signataire connu. Dim : pas de réponse.</summary>
        public static string SigTone(string text)
        {
            if (string.IsNullOrEmpty(text) || text == "…")
            {
                return "";
            }
            if (text.StartsWith("Signé", StringComparison.Ordinal))
            {
                return "Good";
            }
            if (text == "Non signé" || text == "Signataire non approuvé")
            {
                return "Trust";
            }
            return text == "Signature altérée" ? "Bad" : "Dim";
        }

        public static bool IsCritical(string processName) =>
            Critical.Contains(Regex.Replace(processName ?? "", @"\.exe$", "", RegexOptions.IgnoreCase));

        // ---------- Processus ----------

        /// <summary>
        /// Instantané via NtQuerySystemInformation : un seul appel pour toute la machine, sans droit requis sur chaque
        /// processus, et avec le Working Set privé, celui affiché par le Gestionnaire des tâches.
        /// </summary>
        public static List<ProcSample> Snapshot()
        {
            var list = new List<ProcSample>();
            var size = 1 << 20;
            for (var attempt = 0; attempt < 5; attempt++)
            {
                var buf = Marshal.AllocHGlobal(size);
                try
                {
                    var st = NtQuerySystemInformation(5, buf, size, out var needed);
                    if (st == unchecked((int)0xC0000004))
                    {
                        size = Math.Max(size * 2, needed + 65536);
                        continue;
                    }
                    if (st != 0)
                    {
                        return list;
                    }
                    var p = buf;
                    while (true)
                    {
                        var e = Marshal.PtrToStructure<SystemProcessInfo>(p);
                        var pid = (int)e.UniqueProcessId;
                        if (pid != 0)
                        {
                            var name = e.ImageName.Buffer == IntPtr.Zero ? (pid == 4 ? "System" : "?") : Marshal.PtrToStringUni(e.ImageName.Buffer, e.ImageName.Length / 2);
                            list.Add(new ProcSample
                            {
                                Pid = pid, Parent = (int)e.InheritedFromUniqueProcessId, Session = (int)e.SessionId,
                                Name = name, Ticks = e.UserTime + e.KernelTime, WsPrivate = e.WorkingSetPrivateSize, Created = e.CreateTime
                            });
                        }
                        if (e.NextEntryOffset == 0)
                        {
                            break;
                        }
                        p += (int)e.NextEntryOffset;
                    }
                    return list;
                }
                finally
                {
                    Marshal.FreeHGlobal(buf);
                }
            }
            return list;
        }

        public static Dictionary<int, string> ProcessNames()
        {
            var d = new Dictionary<int, string>();
            foreach (var s in Snapshot())
            {
                d[s.Pid] = s.Name;
            }
            return d;
        }

        private static readonly Lazy<Dictionary<string, string>> DeviceMap = new Lazy<Dictionary<string, string>>(() =>
        {
            var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var sb = new StringBuilder(512);
            for (var c = 'A'; c <= 'Z'; c++)
            {
                if (QueryDosDevice(c + ":", sb, 512) > 0)
                {
                    d[sb.ToString()] = c + ":";
                }
            }
            return d;
        });

        /// <summary>Chemin d'un processus sans lui ouvrir de handle, donc y compris ceux du système en session non élevée.</summary>
        public static string ImagePath(int pid)
        {
            var buf = Marshal.AllocHGlobal(1024);
            var info = new SystemProcessIdInfo { ProcessId = (IntPtr)pid, Length = 0, MaximumLength = 1024, Buffer = buf };
            try
            {
                if (NtQuerySystemInformation(88, ref info, Marshal.SizeOf<SystemProcessIdInfo>(), out _) != 0 || info.Length == 0)
                {
                    return "";
                }
                var nt = Marshal.PtrToStringUni(buf, info.Length / 2);
                var parts = nt.Split('\\');
                if (parts.Length > 3 && DeviceMap.Value.TryGetValue("\\" + parts[1] + "\\" + parts[2], out var drive))
                {
                    return drive + "\\" + string.Join("\\", parts.Skip(3));
                }
                return nt;
            }
            catch
            {
                return "";
            }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }
        }

        /// <summary>Compte propriétaire, ou vide si Windows refuse sans élévation.</summary>
        public static string OwnerOf(int pid)
        {
            var h = OpenProcess(0x1000, false, pid);
            if (h == IntPtr.Zero)
            {
                return "";
            }
            try
            {
                if (!OpenProcessToken(h, 8, out var tok))
                {
                    return "";
                }
                try
                {
                    using var id = new WindowsIdentity(tok);
                    return id.Name;
                }
                catch
                {
                    return "";
                }
                finally
                {
                    CloseHandle(tok);
                }
            }
            finally
            {
                CloseHandle(h);
            }
        }

        private static readonly Dictionary<string, string> CompanyCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public static string CompanyOf(string path)
        {
            if (string.IsNullOrEmpty(path))
            {
                return "";
            }
            lock (CompanyCache)
            {
                if (CompanyCache.TryGetValue(path, out var c))
                {
                    return c;
                }
                try
                {
                    c = FileVersionInfo.GetVersionInfo(path).CompanyName?.Trim() ?? "";
                }
                catch
                {
                    c = "";
                }
                return CompanyCache[path] = c;
            }
        }

        // « Windows (R) Win 7 DDK provider » : nom laissé par le kit de pilotes dans des binaires signés Microsoft.
        public static bool IsMicrosoft(string company) =>
            (company ?? "").IndexOf("Microsoft", StringComparison.OrdinalIgnoreCase) >= 0 || (company ?? "").StartsWith("Windows (R)", StringComparison.OrdinalIgnoreCase);

        /// <summary>Processus et tous ses descendants, feuilles d'abord. Le contrôle d'horodatage écarte les PID recyclés.</summary>
        public static List<ProcRow> TreeOf(ProcRow root, IEnumerable<ProcRow> all)
        {
            var kids = all.ToLookup(p => p.Parent);
            var res = new List<ProcRow>();
            void Walk(ProcRow p)
            {
                foreach (var c in kids[p.Pid].Where(c => c.Created >= p.Created && c.Pid != p.Pid))
                {
                    Walk(c);
                }
                res.Add(p);
            }
            Walk(root);
            return res;
        }

        /// <summary>Termine un processus en vérifiant qu'il s'agit bien du même qu'à l'affichage (les PID sont recyclés).</summary>
        public static string Kill(ProcRow r)
        {
            try
            {
                using var p = Process.GetProcessById(r.Pid);
                if (Snapshot().FirstOrDefault(s => s.Pid == r.Pid)?.Created != r.Created)
                {
                    return "Ce processus n'existe plus.";
                }
                p.Kill();
                return null;
            }
            catch (ArgumentException)
            {
                return "Ce processus n'existe plus.";
            }
            catch (Exception ex)
            {
                return ex.Message;
            }
        }

        public static void Reveal(string path)
        {
            try
            {
                Process.Start(new ProcessStartInfo(Sh.Explorer, "/select,\"" + path + "\"") { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                Toast.Show("Impossible d'ouvrir : " + ex.Message, ToastKind.Error);
            }
        }

        // ---------- Signatures ----------

        private static readonly Dictionary<string, SignatureInfo> SigCache = new Dictionary<string, SignatureInfo>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Get-AuthenticodeSignature couvre les signatures de catalogue, celles de presque tous les fichiers Windows,
        /// que WinVerifyTrust seul ne verrait pas. Lancé à la demande, par lots tenant dans une ligne de commande.
        /// </summary>
        public static async Task<Dictionary<string, SignatureInfo>> Signatures(IEnumerable<string> paths, CancellationToken ct = default)
        {
            var res = new Dictionary<string, SignatureInfo>(StringComparer.OrdinalIgnoreCase);
            var todo = new List<string>();
            foreach (var p in paths.Where(x => !string.IsNullOrEmpty(x)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                lock (SigCache)
                {
                    if (SigCache.TryGetValue(p, out var c))
                    {
                        res[p] = c;
                    }
                    else
                    {
                        todo.Add(p);
                    }
                }
            }

            var batch = new List<string>();
            var chars = 0;
            async Task Flush()
            {
                if (batch.Count == 0)
                {
                    return;
                }
                var script = "@(" + string.Join(",", batch.Select(NetCmd.Q)) + ")|ForEach-Object{$s=Get-AuthenticodeSignature -LiteralPath $_ -ErrorAction SilentlyContinue;" +
                             "[pscustomobject]@{P=$_;S=\"$($s.Status)\";N=$s.SignerCertificate.Subject}}";
                foreach (var r in await Sh.PsRows(script, 2, ct).ConfigureAwait(false))
                {
                    var m = Regex.Match(r.S("N"), "CN=\"?([^,\"]+)");
                    var info = new SignatureInfo { Status = r.S("S"), Signer = m.Success ? m.Groups[1].Value : "" };
                    lock (SigCache)
                    {
                        SigCache[r.S("P")] = info;
                    }
                    res[r.S("P")] = info;
                }
                batch.Clear();
                chars = 0;
            }

            foreach (var p in todo)
            {
                ct.ThrowIfCancellationRequested();
                batch.Add(p);
                chars += p.Length + 3;
                if (chars > 9000)
                {
                    await Flush().ConfigureAwait(false);
                }
            }
            await Flush().ConfigureAwait(false);
            return res;
        }

        // ---------- Services ----------

        public static List<SvcRow> Services()
        {
            var list = new List<SvcRow>();
            using var hk = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            foreach (var o in Health.Query("SELECT Name,DisplayName,Description,State,StartMode,StartName,PathName,DelayedAutoStart,ExitCode,ServiceSpecificExitCode FROM Win32_Service"))
            {
                var path = o["PathName"]?.ToString() ?? "";
                var name = o["Name"]?.ToString() ?? "";
                var delayed = false;
                try
                {
                    delayed = o["DelayedAutoStart"] is bool d && d;
                }
                catch { }
                var triggered = false;
                var exe = "";
                try
                {
                    using var k = hk.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + name);
                    // Sans élévation, WMI masque le chemin de certains services protégés : le registre le donne.
                    if (path.Length == 0)
                    {
                        path = k?.GetValue("ImagePath") as string ?? "";
                    }
                    exe = ResolveExe(path).Path;
                    if (k != null)
                    {
                        using (var t = k.OpenSubKey("TriggerInfo"))
                        {
                            triggered = t != null;
                        }
                        // Un service hébergé par svchost a pour vrai éditeur celui de sa DLL.
                        if (Path.GetFileName(exe).Equals("svchost.exe", StringComparison.OrdinalIgnoreCase))
                        {
                            using var p = k.OpenSubKey("Parameters");
                            var dll = p?.GetValue("ServiceDll") as string;
                            if (!string.IsNullOrEmpty(dll))
                            {
                                exe = Environment.ExpandEnvironmentVariables(dll);
                            }
                        }
                    }
                }
                catch { }

                var company = CompanyOf(exe);
                list.Add(new SvcRow
                {
                    Name = name, Display = o["DisplayName"]?.ToString() ?? name, Description = o["Description"]?.ToString() ?? "",
                    State = o["State"]?.ToString() ?? "", StartMode = o["StartMode"]?.ToString() ?? "", Account = o["StartName"]?.ToString() ?? "",
                    Path = path, Company = company, NonMicrosoft = !IsMicrosoft(company) && !IsWindowsPath(exe), Delayed = delayed, Triggered = triggered,
                    ExitCode = Code(o["ExitCode"]), SpecificExit = Code(o["ServiceSpecificExitCode"])
                });
            }
            return list.OrderBy(s => s.Display, StringComparer.CurrentCultureIgnoreCase).ToList();
        }

        // uint32 côté WMI : les codes HRESULT dépassent Int32.
        private static int Code(object o) => o == null ? 0 : unchecked((int)Convert.ToUInt32(o));

        private static bool IsWindowsPath(string exe) =>
            !string.IsNullOrEmpty(exe) && string.IsNullOrEmpty(CompanyOf(exe)) &&
            exe.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.Windows), StringComparison.OrdinalIgnoreCase);

        public static string ServiceScript(string action, string name) => action switch
        {
            "start" => "Start-Service -Name " + NetCmd.Q(name) + " -ErrorAction Stop",
            "stop" => "Stop-Service -Name " + NetCmd.Q(name) + " -Force -ErrorAction Stop",
            "restart" => "Restart-Service -Name " + NetCmd.Q(name) + " -Force -ErrorAction Stop",
            _ => throw new ArgumentException(action)
        };

        public static string StartTypeScript(string name, string mode)
        {
            var v = mode switch { "auto" => "auto", "delayed" => "delayed-auto", "demand" => "demand", "disabled" => "disabled", _ => throw new ArgumentException(mode) };
            return "& sc.exe config " + NetCmd.Q(name) + " start= " + v + ";exit $LASTEXITCODE";
        }

        // ---------- Résolution d'une commande vers son fichier ----------

        /// <summary>
        /// Trouve l'exécutable d'une ligne de commande, y compris non citée avec des espaces.
        /// Path vide si rien n'est lisible, Known=false si on ne peut pas conclure (pas de fausse alerte « fichier absent »).
        /// </summary>
        public static (string Path, bool Exists, bool Known) ResolveExe(string cmd)
        {
            cmd = Environment.ExpandEnvironmentVariables((cmd ?? "").Trim());
            if (cmd.Length == 0)
            {
                return ("", false, false);
            }
            if (cmd.StartsWith(@"\??\", StringComparison.Ordinal))
            {
                cmd = cmd.Substring(4);
            }
            if (cmd.StartsWith(@"\SystemRoot\", StringComparison.OrdinalIgnoreCase))
            {
                cmd = Environment.GetFolderPath(Environment.SpecialFolder.Windows) + cmd.Substring(11);
            }
            else if (cmd.StartsWith(@"system32\", StringComparison.OrdinalIgnoreCase))
            {
                cmd = Environment.GetFolderPath(Environment.SpecialFolder.Windows) + "\\" + cmd;
            }

            string exe, rest;
            if (cmd[0] == '"')
            {
                var end = cmd.IndexOf('"', 1);
                exe = end > 0 ? cmd.Substring(1, end - 1) : cmd.Substring(1);
                rest = end > 0 ? cmd.Substring(end + 1).Trim() : "";
            }
            else
            {
                exe = null;
                rest = "";
                // Découpe progressive : « C:\Program Files\X\a.exe -b » peut s'arrêter à n'importe quel espace.
                var i = -1;
                while ((i = cmd.IndexOf(' ', i + 1)) > 0)
                {
                    var head = cmd.Substring(0, i);
                    if (Regex.IsMatch(head, @"\.(exe|cmd|bat|com|dll|sys|scr|vbs|js|ps1|lnk)$", RegexOptions.IgnoreCase) && Find(head) != null)
                    {
                        exe = head;
                        rest = cmd.Substring(i + 1).Trim();
                        break;
                    }
                }
                if (exe == null)
                {
                    if (Find(cmd) != null)
                    {
                        exe = cmd;
                    }
                    else
                    {
                        var m = Regex.Match(cmd, @"^(.+?\.(exe|cmd|bat|com|dll|sys|scr))(\s|$)", RegexOptions.IgnoreCase);
                        exe = m.Success ? m.Groups[1].Value : cmd.Split(' ')[0];
                    }
                }
            }

            var full = Find(exe);
            if (full == null)
            {
                var rooted = exe.Length > 2 && exe[1] == ':' || exe.StartsWith(@"\\", StringComparison.Ordinal);
                return (exe, false, rooted);
            }

            // rundll32 n'est qu'un lanceur : la cible est sa DLL.
            if (Path.GetFileName(full).Equals("rundll32.exe", StringComparison.OrdinalIgnoreCase) && rest.Length > 0)
            {
                var dll = rest.Trim('"').Split(',')[0].Trim('"');
                if (dll.Length > 0)
                {
                    var f = Find(dll);
                    return f != null ? (f, true, true) : (dll, false, dll.Length > 2 && dll[1] == ':');
                }
            }
            return (full, true, true);
        }

        private static string Find(string f)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(f) || f.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
                {
                    return null;
                }
                if (Path.IsPathRooted(f))
                {
                    return File.Exists(f) ? f : null;
                }
                var names = Path.HasExtension(f) ? new[] { f } : new[] { f + ".exe", f };
                var sys = Environment.GetFolderPath(Environment.SpecialFolder.System);
                var dirs = new[] { sys, Environment.GetFolderPath(Environment.SpecialFolder.Windows) }
                    .Concat((Environment.GetEnvironmentVariable("PATH") ?? "").Split(';').Where(d => d.Length > 0));
                foreach (var d in dirs)
                {
                    foreach (var n in names)
                    {
                        var full = Path.Combine(d.Trim(), n);
                        if (File.Exists(full))
                        {
                            return full;
                        }
                    }
                }
            }
            catch { }
            return null;
        }

        // ---------- StartupApproved ----------

        private const string ApprovedRoot = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\";

        public static bool IsApprovedEnabled(byte[] v) => v == null || v.Length == 0 || (v[0] & 1) == 0;

        /// <summary>Valeur StartupApproved : 02 activé, 03 désactivé, suivi de l'horodatage de désactivation comme le fait Windows.</summary>
        public static byte[] ApprovedBytes(bool enable, DateTime now)
        {
            var v = new byte[12];
            v[0] = (byte)(enable ? 2 : 3);
            if (!enable)
            {
                Array.Copy(BitConverter.GetBytes(now.ToFileTimeUtc()), 0, v, 4, 8);
            }
            return v;
        }

        /// <summary>Écrit l'état dans la clé donnée, sans jamais toucher à l'entrée de démarrage elle-même.</summary>
        public static void WriteApproved(RegistryKey root, string keyPath, string valueName, bool enable)
        {
            using var k = root.CreateSubKey(keyPath, true);
            k.SetValue(valueName, ApprovedBytes(enable, DateTime.Now), RegistryValueKind.Binary);
        }

        public static string SetStartup(StartupItem it, bool enable)
        {
            try
            {
                using var root = RegistryKey.OpenBaseKey(it.ApprovedHive, RegistryView.Registry64);
                WriteApproved(root, ApprovedRoot + it.ApprovedKey, it.ApprovedValue, enable);
                it.Enabled = enable;
                it.State = enable ? "Activé" : "Désactivé";
                return null;
            }
            catch (UnauthorizedAccessException)
            {
                return "Droits administrateur requis pour cette entrée.";
            }
            catch (Exception ex)
            {
                return ex.Message;
            }
        }

        private static bool ReadApproved(RegistryKey root, string sub, string value)
        {
            try
            {
                using var k = root.OpenSubKey(ApprovedRoot + sub);
                return IsApprovedEnabled(k?.GetValue(value) as byte[]);
            }
            catch
            {
                return true;
            }
        }

        // ---------- Inventaire du démarrage ----------

        public static async Task<List<StartupItem>> Startup(List<SvcRow> services)
        {
            var list = await Task.Run(() =>
            {
                var l = new List<StartupItem>();
                using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                using var hkcu = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
                const string run = @"SOFTWARE\Microsoft\Windows\CurrentVersion\";
                const string wow = @"SOFTWARE\Wow6432Node\Microsoft\Windows\CurrentVersion\";

                Reg(l, hklm, run + "Run", "HKLM Run", RegistryHive.LocalMachine, "Run");
                Reg(l, hklm, wow + "Run", "HKLM Run (32 bits)", RegistryHive.LocalMachine, "Run32");
                Reg(l, hkcu, run + "Run", "HKCU Run", RegistryHive.CurrentUser, "Run");
                Reg(l, hkcu, wow + "Run", "HKCU Run (32 bits)", RegistryHive.CurrentUser, "Run32");
                Reg(l, hklm, run + "RunOnce", "HKLM RunOnce", RegistryHive.LocalMachine, null);
                Reg(l, hklm, wow + "RunOnce", "HKLM RunOnce (32 bits)", RegistryHive.LocalMachine, null);
                Reg(l, hkcu, run + "RunOnce", "HKCU RunOnce", RegistryHive.CurrentUser, null);
                Reg(l, hkcu, wow + "RunOnce", "HKCU RunOnce (32 bits)", RegistryHive.CurrentUser, null);

                Folder(l, Environment.GetFolderPath(Environment.SpecialFolder.Startup), "Dossier Démarrage (utilisateur)", RegistryHive.CurrentUser);
                Folder(l, Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup), "Dossier Démarrage (commun)", RegistryHive.LocalMachine);
                return l;
            }).ConfigureAwait(false);

            foreach (var r in await Sh.PsRows(
                "Get-ScheduledTask -ErrorAction SilentlyContinue | Where-Object { $_.TaskPath -notlike '\\Microsoft\\*' -and " +
                "@($_.Triggers | Where-Object { $_.CimClass.CimClassName -eq 'MSFT_TaskLogonTrigger' }).Count -gt 0 } | ForEach-Object { " +
                "$x=@($_.Actions)[0]; [pscustomobject]@{N=$_.TaskName;P=$_.TaskPath;S=\"$($_.State)\";E=$x.Execute;A=$x.Arguments} }").ConfigureAwait(false))
            {
                var cmd = (r.S("E") + " " + r.S("A")).Trim();
                var res = ResolveExe("\"" + r.S("E").Trim('"') + "\"");
                var company = res.Exists ? CompanyOf(res.Path) : "";
                if (IsMicrosoft(company))
                {
                    continue;
                }
                list.Add(new StartupItem
                {
                    Kind = "Tâche", Source = "Tâche planifiée " + r.S("P"), Name = r.S("N"), Command = cmd, Target = res.Exists ? res.Path : "",
                    Publisher = company, Missing = res.Known && !res.Exists, State = r.S("S") == "Disabled" ? "Désactivé" : "Activé",
                    Enabled = r.S("S") != "Disabled", ToggleHint = "Une tâche planifiée se pilote depuis le Planificateur de tâches."
                });
            }

            foreach (var s in (services ?? new List<SvcRow>()).Where(x => x.Auto && x.NonMicrosoft))
            {
                var res = ResolveExe(s.Path);
                list.Add(new StartupItem
                {
                    Kind = "Service", Source = "Service automatique", Name = s.Display, Command = s.Path, Target = res.Exists ? res.Path : "",
                    Publisher = s.Company, Missing = res.Known && !res.Exists, State = s.StateText, Enabled = true,
                    ToggleHint = "Un service se pilote depuis l'onglet Services."
                });
            }

            ApplyImpact(list);
            return list;
        }

        /// <summary>Ce qui se lance réellement d'abord, puis l'ordre habituel : services en fin, fichiers manquants en tête.</summary>
        public static List<StartupItem> OrderStartup(IEnumerable<StartupItem> items) =>
            items.OrderByDescending(i => i.Enabled).ThenBy(i => i.Kind == "Service").ThenByDescending(i => i.Missing)
                .ThenBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase).ToList();

        private static void Reg(List<StartupItem> l, RegistryKey hive, string path, string label, RegistryHive h, string approved)
        {
            try
            {
                using var k = hive.OpenSubKey(path);
                if (k == null)
                {
                    return;
                }
                foreach (var n in k.GetValueNames().Where(x => x.Length > 0))
                {
                    var cmd = k.GetValue(n)?.ToString() ?? "";
                    var res = ResolveExe(cmd);
                    var on = approved == null || ReadApproved(hive, approved, n);
                    l.Add(new StartupItem
                    {
                        Kind = "Registre", Source = label, Name = n, Command = cmd, Target = res.Exists ? res.Path : "",
                        Publisher = res.Exists ? CompanyOf(res.Path) : "", Missing = res.Known && !res.Exists,
                        CanToggle = approved != null, ApprovedHive = h, ApprovedKey = approved, ApprovedValue = n,
                        Enabled = on, State = on ? "Activé" : "Désactivé",
                        ToggleHint = approved == null ? "RunOnce ne passe pas par StartupApproved : entrée à usage unique, non désactivable ici." : ""
                    });
                }
            }
            catch { }
        }

        private static void Folder(List<StartupItem> l, string dir, string label, RegistryHive h)
        {
            try
            {
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
                {
                    return;
                }
                using var root = RegistryKey.OpenBaseKey(h, RegistryView.Registry64);
                foreach (var f in Directory.GetFiles(dir).Where(x => !Path.GetFileName(x).Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)))
                {
                    var name = Path.GetFileName(f);
                    var target = f.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) ? ShortcutTarget(f) : f;
                    var exists = !string.IsNullOrEmpty(target) && File.Exists(target);
                    var on = ReadApproved(root, "StartupFolder", name);
                    l.Add(new StartupItem
                    {
                        Kind = "Dossier", Source = label, Name = Path.GetFileNameWithoutExtension(f), Command = string.IsNullOrEmpty(target) ? f : target,
                        Target = exists ? target : "", Publisher = exists ? CompanyOf(target) : "", Missing = !string.IsNullOrEmpty(target) && !exists,
                        CanToggle = true, ApprovedHive = h, ApprovedKey = "StartupFolder", ApprovedValue = name,
                        Enabled = on, State = on ? "Activé" : "Désactivé"
                    });
                }
            }
            catch { }
        }

        private static string ShortcutTarget(string lnk)
        {
            object shell = null, link = null;
            try
            {
                var t = Type.GetTypeFromProgID("WScript.Shell");
                shell = Activator.CreateInstance(t);
                link = t.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { lnk });
                return link.GetType().InvokeMember("TargetPath", BindingFlags.GetProperty, null, link, null) as string ?? "";
            }
            catch
            {
                return "";
            }
            finally
            {
                if (link != null)
                {
                    Marshal.ReleaseComObject(link);
                }
                if (shell != null)
                {
                    Marshal.ReleaseComObject(shell);
                }
            }
        }

        /// <summary>
        /// Mesures de démarrage de Windows (celles du Gestionnaire des tâches), lisibles seulement en administrateur.
        /// Seuils repris du Gestionnaire. Sans ces fichiers l'impact reste « — ».
        /// </summary>
        private static void ApplyImpact(List<StartupItem> list)
        {
            try
            {
                var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"wdi\LogFiles\StartupInfo");
                if (!Directory.Exists(dir))
                {
                    return;
                }
                var last = new DirectoryInfo(dir).GetFiles("*StartupInfo*.xml").OrderByDescending(f => f.LastWriteTime).FirstOrDefault();
                if (last == null)
                {
                    return;
                }
                var byName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var p in XDocument.Load(last.FullName).Descendants().Where(e => e.Name.LocalName == "Process"))
                {
                    var name = Path.GetFileName((string)p.Attribute("Name") ?? "");
                    var cpu = Num(p, "CpuUsage");
                    var disk = Num(p, "DiskUsage");
                    if (name.Length == 0)
                    {
                        continue;
                    }
                    byName[name] = cpu > 1000 || disk > 3_000_000 ? "Élevé" : cpu > 300 || disk > 300_000 ? "Moyen" : "Faible";
                }
                foreach (var it in list)
                {
                    if (it.Target.Length > 0 && byName.TryGetValue(Path.GetFileName(it.Target), out var v))
                    {
                        it.Impact = v;
                    }
                }
            }
            catch { }
        }

        private static double Num(XElement p, string child)
        {
            var e = p.Elements().FirstOrDefault(x => x.Name.LocalName == child);
            return e != null && double.TryParse(e.Value, NumberStyles.Any, CultureInfo.InvariantCulture, out var v) ? v : 0;
        }

        // ---------- Codes du Gestionnaire de périphériques ----------

        private static readonly Dictionary<int, (string Short, string Long)> DeviceErrors = new Dictionary<int, (string, string)>
        {
            [1] = ("mal configuré", "Windows n'a pas de configuration valable pour ce périphérique. Mettre à jour le pilote, ou le désinstaller puis relancer une recherche de matériel."),
            [3] = ("pilote endommagé ou mémoire insuffisante", "Le pilote n'a pas pu se charger, soit parce qu'il est abîmé, soit faute de mémoire. Fermer des applications, puis réinstaller le pilote."),
            [10] = ("impossible de démarrer", "Le périphérique ou son pilote a refusé de démarrer. Très fréquent après une mise à jour : réinstaller le pilote du fabricant, puis vérifier le branchement."),
            [12] = ("ressources insuffisantes", "Deux périphériques se disputent les mêmes ressources (IRQ, mémoire). Désactiver un périphérique inutile ou mettre à jour le BIOS."),
            [14] = ("redémarrage requis", "Le périphérique ne fonctionnera qu'après un redémarrage de Windows."),
            [16] = ("ressources non identifiées", "Windows ne sait pas identifier toutes les ressources utilisées. Une configuration manuelle dans l'onglet Ressources peut être nécessaire."),
            [18] = ("pilote à réinstaller", "L'installation du pilote est incomplète. Le réinstaller depuis le Gestionnaire de périphériques."),
            [19] = ("configuration du registre abîmée", "Les informations de ce périphérique dans le registre sont incomplètes. Désinstaller le périphérique, puis relancer une recherche de matériel."),
            [21] = ("suppression en cours", "Windows est en train de retirer ce périphérique. Patienter, ou redémarrer si l'état persiste."),
            [22] = ("désactivé", "Le périphérique a été désactivé, par un utilisateur ou un logiciel. Ce n'est pas une panne : il suffit de le réactiver (clic droit, Activer le périphérique) s'il est nécessaire."),
            [24] = ("absent ou mal détecté", "Le périphérique n'est pas présent, fonctionne mal, ou son installation est incomplète. Vérifier le branchement, ou un matériel défaillant."),
            [28] = ("pilote non installé", "Aucun pilote n'est installé pour ce périphérique. Le récupérer chez le fabricant, ou via Windows Update."),
            [29] = ("désactivé par le micrologiciel", "Le BIOS/UEFI désactive ce périphérique. L'activer dans la configuration du micrologiciel."),
            [31] = ("pilote requis non chargé", "Windows n'arrive pas à charger les pilotes nécessaires. Mettre à jour ou réinstaller le pilote."),
            [32] = ("service du pilote désactivé", "Le type de démarrage du service de ce pilote est sur Désactivé. Réinstaller le pilote ou corriger le type de démarrage."),
            [33] = ("ressources matérielles indéterminées", "Windows ne peut pas déterminer les ressources nécessaires. Souvent un matériel défaillant : le remplacer ou contacter le fabricant."),
            [34] = ("configuration manuelle requise", "Le périphérique doit être configuré manuellement. Se reporter à sa documentation."),
            [35] = ("micrologiciel incomplet", "Le BIOS/UEFI ne fournit pas les informations requises. Mettre à jour le micrologiciel."),
            [36] = ("conflit d'interruption", "Une demande d'IRQ PCI a été traduite en ISA. Revoir les réservations d'IRQ dans le BIOS."),
            [37] = ("initialisation du pilote échouée", "Le pilote a renvoyé une erreur à son lancement. Le désinstaller puis réinstaller une version compatible."),
            [38] = ("ancienne instance en mémoire", "Une instance précédente du pilote est encore chargée. Redémarrer Windows."),
            [39] = ("pilote absent ou endommagé", "Windows ne peut pas charger le pilote : fichier manquant, abîmé, ou bloqué. Réinstaller le pilote."),
            [40] = ("clé de service abîmée", "L'entrée du pilote dans le registre est invalide. Réinstaller le pilote."),
            [41] = ("périphérique non détecté par le pilote", "Le pilote s'est chargé mais ne trouve pas le matériel. Souvent un matériel ancien, ou un pilote qui ne lui correspond pas."),
            [42] = ("pilote en double", "Un doublon du pilote tourne déjà. Redémarrer Windows."),
            [43] = ("arrêté par Windows suite à une erreur", "Le pilote a signalé une défaillance du périphérique. Cas typique d'un USB ou d'une carte graphique : réinstaller le pilote, tester un autre port, puis suspecter le matériel."),
            [44] = ("arrêté par un logiciel", "Une application ou un service a arrêté ce périphérique. Redémarrer Windows."),
            [45] = ("non connecté", "Le périphérique était présent mais n'est plus branché. Sans gravité s'il a été retiré volontairement."),
            [46] = ("Windows s'arrête", "Inaccessible parce que Windows est en cours d'arrêt. Disparaît au prochain démarrage."),
            [47] = ("retrait sécurisé en cours", "Le périphérique a été préparé pour un retrait sécurisé. Le débrancher et le rebrancher."),
            [48] = ("pilote bloqué pour incompatibilité", "Le pilote est bloqué car incompatible avec cette version de Windows. Installer une version récente du fabricant."),
            [49] = ("ruche système trop volumineuse", "La ruche système du registre dépasse sa limite. Désinstaller les périphériques inutilisés."),
            [50] = ("propriétés non appliquées", "Windows ne peut pas appliquer toutes les propriétés du pilote. Mettre à jour le pilote."),
            [51] = ("attend un autre périphérique", "Le périphérique attend qu'un périphérique dont il dépend démarre. Corriger d'abord celui-là."),
            [52] = ("signature du pilote invalide", "Windows ne peut pas vérifier la signature du pilote. Installer une version signée. Le pilote peut aussi être altéré."),
            [53] = ("réservé par le débogueur", "Ce périphérique est réservé au débogueur du noyau."),
            [54] = ("échec, réinitialisation en cours", "Échec intermittent : le périphérique se réinitialise. Peut disparaître seul, sinon redémarrer."),
            [56] = ("configuration en attente", "Windows applique encore la configuration de ce périphérique. Patienter, ou redémarrer si l'état persiste."),
        };

        public static string ErrorShort(int code) => DeviceErrors.TryGetValue(code, out var e) ? e.Short : "erreur inconnue";

        public static string ErrorLong(int code) => DeviceErrors.TryGetValue(code, out var e) ? e.Long : "Code non répertorié : voir la documentation Microsoft sur les codes d'erreur du Gestionnaire de périphériques.";

        // ---------- Natif ----------

        [StructLayout(LayoutKind.Sequential)]
        private struct UnicodeString
        {
            public ushort Length, MaximumLength;
            public IntPtr Buffer;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SystemProcessInfo
        {
            public uint NextEntryOffset, NumberOfThreads;
            public long WorkingSetPrivateSize;
            public uint HardFaultCount, NumberOfThreadsHighWatermark;
            public ulong CycleTime;
            public long CreateTime, UserTime, KernelTime;
            public UnicodeString ImageName;
            public int BasePriority;
            public IntPtr UniqueProcessId, InheritedFromUniqueProcessId;
            public uint HandleCount, SessionId;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SystemProcessIdInfo
        {
            public IntPtr ProcessId;
            public ushort Length, MaximumLength;
            public IntPtr Buffer;
        }

        [DllImport("ntdll.dll")] private static extern int NtQuerySystemInformation(int cls, IntPtr info, int size, out int needed);
        [DllImport("ntdll.dll")] private static extern int NtQuerySystemInformation(int cls, ref SystemProcessIdInfo info, int size, out int needed);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern int QueryDosDevice(string name, StringBuilder target, int max);
        [DllImport("kernel32.dll")] private static extern IntPtr OpenProcess(int access, bool inherit, int pid);
        [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);
        [DllImport("advapi32.dll", SetLastError = true)] private static extern bool OpenProcessToken(IntPtr process, int access, out IntPtr token);
    }

    // ---------- Barre de recherche des tableaux ----------

    /// <summary>Recherche au-dessus d'un tableau : loupe, indication, compteur de résultats et effacement.</summary>
    public sealed class SearchBar : UserControl
    {
        private readonly TextBox _box = new TextBox
        {
            BorderThickness = new Thickness(0), Background = Brushes.Transparent, FontSize = 14.5,
            VerticalAlignment = VerticalAlignment.Center, Padding = new Thickness(0)
        };
        private readonly TextBlock _hint = new TextBlock { FontSize = 14.5, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false, Margin = new Thickness(2, 0, 0, 0) };
        private readonly TextBlock _count = new TextBlock { FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 4, 0) };
        private readonly Button _clear = new Button { Content = "\uE711", FontSize = 12, Padding = new Thickness(8), Visibility = Visibility.Collapsed, ToolTip = "Effacer (Échap)" };
        private readonly Border _frame = new Border { CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(1.5), Padding = new Thickness(12, 0, 4, 0) };

        public event TextChangedEventHandler Changed;

        public SearchBar()
        {
            Height = 42;
            var icon = new TextBlock { Text = "\uE721", FontSize = 17, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
            icon.SetResourceReference(TextBlock.FontFamilyProperty, "FontIcon");
            icon.SetResourceReference(TextBlock.ForegroundProperty, "B.Accent");
            _hint.SetResourceReference(TextBlock.ForegroundProperty, "B.Dim");
            _hint.SetResourceReference(TextBlock.FontFamilyProperty, "FontUi");
            _count.SetResourceReference(TextBlock.ForegroundProperty, "B.Dim");
            _count.SetResourceReference(TextBlock.FontFamilyProperty, "FontNum");
            _clear.SetResourceReference(StyleProperty, "Btn.Icon");
            _frame.SetResourceReference(Border.BackgroundProperty, "B.Input");
            _frame.SetResourceReference(Border.BorderBrushProperty, "B.Stroke");

            var field = new Grid { Children = { _box, _hint } };
            var row = new Grid
            {
                ColumnDefinitions =
                {
                    new ColumnDefinition { Width = GridLength.Auto }, new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) },
                    new ColumnDefinition { Width = GridLength.Auto }, new ColumnDefinition { Width = GridLength.Auto }
                }
            };
            Grid.SetColumn(field, 1);
            Grid.SetColumn(_count, 2);
            Grid.SetColumn(_clear, 3);
            row.Children.Add(icon);
            row.Children.Add(field);
            row.Children.Add(_count);
            row.Children.Add(_clear);
            _frame.Child = row;
            Content = _frame;

            _box.TextChanged += (s, e) =>
            {
                var empty = _box.Text.Length == 0;
                _hint.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
                _clear.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
                Changed?.Invoke(this, e);
            };
            _box.GotKeyboardFocus += (s, e) => _frame.SetResourceReference(Border.BorderBrushProperty, "B.Accent");
            _box.LostKeyboardFocus += (s, e) => _frame.SetResourceReference(Border.BorderBrushProperty, "B.Stroke");
            _box.PreviewKeyDown += (s, e) =>
            {
                if (e.Key != System.Windows.Input.Key.Escape || _box.Text.Length == 0)
                {
                    return;
                }
                _box.Clear();
                e.Handled = true;
            };
            _clear.Click += (s, e) =>
            {
                _box.Clear();
                _box.Focus();
            };
        }

        public string Text { get => _box.Text; set => _box.Text = value; }
        public string Query => _box.Text.Trim();
        public string Placeholder { get => _hint.Text; set => _hint.Text = value; }
        public string Count { get => _count.Text; set => _count.Text = value; }

        public void FocusInput()
        {
            _box.Focus();
            _box.SelectAll();
        }
    }

    // ---------- Aides d'interface partagées par NetworkPage et SystemPage ----------

    public static class PageKit
    {
        /// <summary>Applique une nouvelle liste sans recréer les lignes : sélection, défilement et tri survivent au rafraîchissement.</summary>
        public static void Sync<T, K>(ObservableCollection<T> target, IList<T> fresh, Func<T, K> key, Action<T, T> update)
        {
            var seen = new Dictionary<K, T>();
            foreach (var f in fresh)
            {
                seen[key(f)] = f;
            }
            for (var i = target.Count - 1; i >= 0; i--)
            {
                var k = key(target[i]);
                if (seen.TryGetValue(k, out var f))
                {
                    update(target[i], f);
                    seen.Remove(k);
                }
                else
                {
                    target.RemoveAt(i);
                }
            }
            foreach (var f in seen.Values)
            {
                target.Add(f);
            }
        }

        /// <summary>Clic droit : sélectionne la ligne visée, le DataGrid ne le fait pas de lui-même.</summary>
        public static void SelectRowUnderMouse(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            var d = e.OriginalSource as DependencyObject;
            while (d != null && !(d is DataGridRow))
            {
                d = d is System.Windows.Media.Visual || d is System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
            }
            if (d is DataGridRow row && sender is DataGrid g && !row.IsSelected)
            {
                g.SelectedItem = row.Item;
                row.Focus();
            }
        }

        /// <summary>Anneau de chargement tournant, animé seulement quand il est visible.</summary>
        public static void Spin(Ring ring, bool on)
        {
            if (!(ring.RenderTransform is RotateTransform rot))
            {
                ring.RenderTransformOrigin = new Point(.5, .5);
                ring.RenderTransform = rot = new RotateTransform();
            }
            rot.BeginAnimation(RotateTransform.AngleProperty,
                on ? new DoubleAnimation(0, 360, TimeSpan.FromSeconds(1.1)) { RepeatBehavior = RepeatBehavior.Forever } : null);
        }

        public static bool Has(string haystack, string needle) =>
            (haystack ?? "").IndexOf(needle, StringComparison.CurrentCultureIgnoreCase) >= 0;
    }
}
