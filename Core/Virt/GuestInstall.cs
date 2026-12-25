using System;
using System.IO;
using System.Linq;
using System.Management;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Xml;

namespace Vigie.Core.Virt
{
    /// <summary>
    /// Installation de Vigie dans une VM Windows en marche, sans compte de l'invité ni réseau : les fichiers passent par le service
    /// d'invité de Hyper-V (Copy-VMFile). Vigie est copié dans C:\Vigie avec un raccourci sur le bureau public.
    /// </summary>
    public static class GuestInstall
    {
        public const string Folder = @"C:\Vigie";
        private const string Shortcut = @"C:\Users\Public\Desktop\Vigie.lnk";
        // Interface de services d'invité : son nom est traduit selon la langue de l'hôte, son identifiant jamais.
        private const string GuestServiceId = "6C09BB55-D683-4DA0-8931-C9BF705F6480";

        /// <summary>
        /// Nom du système invité publié par l'échange KVP (« Windows Server 2022 Datacenter »…), ou null tant qu'il ne l'a pas publié.
        /// WMI direct : le Guid ne laisse rien injecter dans la requête.
        /// </summary>
        public static Task<string> GuestOs(Guid vm) => Task.Run(() =>
        {
            try
            {
                using var s = new ManagementObjectSearcher(new ManagementScope(@"root\virtualization\v2"),
                    new ObjectQuery("SELECT GuestIntrinsicExchangeItems FROM Msvm_KvpExchangeComponent WHERE SystemName='" + vm + "'"));
                foreach (ManagementObject o in s.Get())
                {
                    using (o)
                    {
                        foreach (var item in o["GuestIntrinsicExchangeItems"] as string[] ?? new string[0])
                        {
                            var x = new XmlDocument { XmlResolver = null };
                            // Ce texte vient de l'invité : aucune DTD, donc aucune entité à développer.
                            using (var reader = XmlReader.Create(new StringReader(item), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null }))
                            {
                                x.Load(reader);
                            }
                            string Prop(string n) => x.SelectSingleNode("/INSTANCE/PROPERTY[@NAME='" + n + "']/VALUE")?.InnerText;
                            if (Prop("Name") == "OSName")
                            {
                                return Prop("Data");
                            }
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is ManagementException || ex is COMException || ex is UnauthorizedAccessException || ex is XmlException) { }
            return null;
        });

        public static bool IsWindows(string os) => os != null && os.IndexOf("Windows", StringComparison.OrdinalIgnoreCase) >= 0;

        /// <summary>Chaîne PowerShell entre apostrophes. PowerShell prend aussi les apostrophes typographiques pour des délimiteurs : toutes sont doublées.</summary>
        private static string Q(string s)
        {
            var b = new StringBuilder("'");
            foreach (var c in s)
            {
                if (c == '\r' || c == '\n' || c == '\0')
                {
                    throw new ArgumentException("Chemin refusé.");
                }
                if (c == '\'' || c == '\u2018' || c == '\u2019' || c == '\u201A' || c == '\u201B')
                {
                    b.Append(c);
                }
                b.Append(c);
            }
            return b.Append('\'').ToString();
        }

        /// <summary>Message d'erreur, ou null si Vigie est en place dans la VM.</summary>
        public static async Task<string> Install(VmInfo vm, Action<string> log)
        {
            var exe = Assembly.GetEntryAssembly()?.Location;
            if (string.IsNullOrEmpty(exe) || !File.Exists(exe))
            {
                return "Exécutable de Vigie introuvable sur ce poste.";
            }

            // Dossier temporaire du compte Windows courant, fermé aux autres comptes.
            var stage = Path.Combine(Path.GetTempPath(), "vigie-vm-" + Guid.NewGuid().ToString("N"));
            if (stage.IndexOfAny(new[] { '[', ']', '*', '?', '`' }) >= 0)
            {
                return "Le dossier temporaire de ce compte contient un caractère refusé par Hyper-V.";
            }
            try
            {
                Directory.CreateDirectory(stage);
                var copy = Path.Combine(stage, "Vigie.exe");
                File.Copy(exe, copy);
                var lnk = Path.Combine(stage, "Vigie.lnk");

                var target = Folder + @"\Vigie.exe";
                var script = new StringBuilder();
                script.Append("$v = Get-VM -Id '").Append(vm.Id).Append("'\n");
                script.Append("$s = New-Object -ComObject WScript.Shell; $l = $s.CreateShortcut(").Append(Q(lnk)).Append("); $l.TargetPath = ").Append(Q(target))
                    .Append("; $l.WorkingDirectory = ").Append(Q(Folder)).Append("; $l.Description = 'Vigie'; $l.Save()\n");
                script.Append("$g = Get-VMIntegrationService -VM $v | Where-Object { $_.Id -like '*").Append(GuestServiceId).Append("' }\n");
                script.Append("if (-not $g) { throw 'vigie-no-gsi' }\n");
                script.Append("if (-not $g.Enabled) { Enable-VMIntegrationService -VMIntegrationService $g; 'Service d''invité activé sur la VM.' }\n");
                // Juste après son activation, le service de l'invité met quelques secondes à répondre.
                script.Append("function Send($from, $to) { for ($i = 0; ; $i++) { try { Copy-VMFile -VM $v -SourcePath $from -DestinationPath $to -CreateFullPath -FileSource Host -Force; \"Copié : $to\"; return }")
                    .Append(" catch { if ($i -ge 12) { throw }; Start-Sleep 5 } } }\n");
                script.Append("Send ").Append(Q(copy)).Append(' ').Append(Q(target)).Append('\n');
                script.Append("Send ").Append(Q(lnk)).Append(' ').Append(Q(Shortcut)).Append('\n');

                var r = await HyperV.Ps(script.ToString());
                foreach (var line in (r.Out ?? "").Replace("\r", "").Split('\n').Where(l => l.Length > 0))
                {
                    log(line);
                }
                if (r.Ok)
                {
                    return null;
                }
                log(r.Err);
                if (r.Err.Contains("vigie-no-gsi"))
                {
                    return "Cette VM n'a pas de service d'invité Hyper-V : sa version de configuration est trop ancienne.";
                }
                // Messages traduits selon la langue de l'hôte : le code d'erreur Windows, lui, y figure toujours.
                if (r.Err.Contains("0x80070020"))
                {
                    return "Vigie est ouvert dans la VM : fermez-le, puis recommencez.";
                }
                return "Copie refusée par Hyper-V. La VM doit être un Windows démarré, avec ses services d'intégration (voir la Boîte noire).";
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException)
            {
                return "Préparation impossible : " + ex.Message;
            }
            finally
            {
                try
                {
                    if (Directory.Exists(stage))
                    {
                        Directory.Delete(stage, true);
                    }
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    Journal.Note("Dossier temporaire non effacé", stage, JournalLevel.Warning);
                }
            }
        }
    }
}
