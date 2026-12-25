using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Vigie.Core.Virt
{
    /// <summary>
    /// Windows Server installé sans surveillance : fichier de réponse sur un second lecteur, puis un script de première ouverture de session
    /// qui installe AD DS et crée la forêt. Windows signale chaque étape à l'hôte par l'échange KVP de Hyper-V
    /// (clé HKLM\SOFTWARE\Microsoft\Virtual Machine\Guest de l'invité) : aucun réseau ni compte n'est nécessaire pour suivre l'installation.
    /// </summary>
    public static class WinSetup
    {
        public const string Volume = "VIGIE_AD";
        public const string ScriptName = "vigie-ad.ps1";
        // Guest : le lot que l'invité destine à l'hôte (GuestExchangeItems). Auto est réservé aux valeurs que Windows publie lui-même.
        private const string Kvp = @"HKLM:\SOFTWARE\Microsoft\Virtual Machine\Guest";
        private const string Shell = "processorArchitecture=\"amd64\" publicKeyToken=\"31bf3856ad364e35\" language=\"neutral\" versionScope=\"nonSxS\"";

        private static readonly Regex CultureRx = new Regex(@"(?:^|[_\-.])([a-z]{2})-([a-z]{2})(?:[_\-.]|\.iso\z)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>
        /// Langue de l'ISO, lue dans le nom que Microsoft lui donne (…_x64FRE_fr-fr.iso) : le fichier de réponse doit la nommer exactement,
        /// sinon l'installation s'arrête. Anglais par défaut, la langue la plus téléchargée.
        /// </summary>
        public static string Language(string iso)
        {
            var m = CultureRx.Matches(Path.GetFileName(iso ?? "")).Cast<Match>().LastOrDefault();
            return m == null ? "en-US" : m.Groups[1].Value.ToLowerInvariant() + "-" + m.Groups[2].Value.ToUpperInvariant();
        }

        /// <summary>Le compte intégré porte un nom traduit : Administrateur sur un Windows français.</summary>
        public static string AdminName(string lang) => lang.StartsWith("fr", StringComparison.OrdinalIgnoreCase) ? "Administrateur" : "Administrator";

        // Encodage du fichier de réponse : base64 de l'UTF-16 du mot de passe suivi du nom de l'élément. Ce n'est pas un chiffrement,
        // seulement ce qu'attend Windows ; le lecteur qui le porte est fermé aux autres comptes et effacé à la fin.
        private static string Encoded(string password, string element) => Convert.ToBase64String(Encoding.Unicode.GetBytes(password + element));

        private static string X(string s) => SecurityElement.Escape(s);

        public static string Unattend(string computer, string password, int index, string lang)
        {
            var admin = AdminName(lang);
            var locale = lang.StartsWith("fr", StringComparison.OrdinalIgnoreCase) ? "040c:0000040c" : "0409:00000409";
            var run = "powershell -NoProfile -ExecutionPolicy Bypass -Command \"$f = Get-PSDrive -PSProvider FileSystem | ForEach-Object { Join-Path $_.Root '" + ScriptName
                + "' } | Where-Object { Test-Path $_ } | Select-Object -First 1; if ($f) { &amp; $f }\"";
            var b = new StringBuilder();
            b.Append("<?xml version=\"1.0\" encoding=\"utf-8\"?>\n");
            b.Append("<unattend xmlns=\"urn:schemas-microsoft-com:unattend\" xmlns:wcm=\"http://schemas.microsoft.com/WMIConfig/2002/State\">\n");
            b.Append("  <settings pass=\"windowsPE\">\n");
            b.Append("    <component name=\"Microsoft-Windows-International-Core-WinPE\" ").Append(Shell).Append(">\n");
            b.Append("      <SetupUILanguage><UILanguage>").Append(lang).Append("</UILanguage></SetupUILanguage>\n");
            b.Append("      <InputLocale>").Append(locale).Append("</InputLocale><SystemLocale>").Append(lang).Append("</SystemLocale>");
            b.Append("<UILanguage>").Append(lang).Append("</UILanguage><UserLocale>").Append(lang).Append("</UserLocale>\n");
            b.Append("    </component>\n");
            b.Append("    <component name=\"Microsoft-Windows-Setup\" ").Append(Shell).Append(">\n");
            b.Append("      <DiskConfiguration><Disk wcm:action=\"add\"><DiskID>0</DiskID><WillWipeDisk>true</WillWipeDisk>\n");
            b.Append("        <CreatePartitions>\n");
            b.Append("          <CreatePartition wcm:action=\"add\"><Order>1</Order><Type>EFI</Type><Size>260</Size></CreatePartition>\n");
            b.Append("          <CreatePartition wcm:action=\"add\"><Order>2</Order><Type>MSR</Type><Size>16</Size></CreatePartition>\n");
            b.Append("          <CreatePartition wcm:action=\"add\"><Order>3</Order><Type>Primary</Type><Extend>true</Extend></CreatePartition>\n");
            b.Append("        </CreatePartitions>\n");
            b.Append("        <ModifyPartitions>\n");
            b.Append("          <ModifyPartition wcm:action=\"add\"><Order>1</Order><PartitionID>1</PartitionID><Format>FAT32</Format><Label>System</Label></ModifyPartition>\n");
            b.Append("          <ModifyPartition wcm:action=\"add\"><Order>2</Order><PartitionID>3</PartitionID><Format>NTFS</Format><Label>Windows</Label><Letter>C</Letter></ModifyPartition>\n");
            b.Append("        </ModifyPartitions>\n");
            b.Append("      </Disk></DiskConfiguration>\n");
            b.Append("      <ImageInstall><OSImage>\n");
            b.Append("        <InstallFrom><MetaData wcm:action=\"add\"><Key>/IMAGE/INDEX</Key><Value>").Append(index).Append("</Value></MetaData></InstallFrom>\n");
            b.Append("        <InstallTo><DiskID>0</DiskID><PartitionID>3</PartitionID></InstallTo>\n");
            b.Append("      </OSImage></ImageInstall>\n");
            b.Append("      <UserData><AcceptEula>true</AcceptEula><FullName>Vigie</FullName><Organization>Vigie</Organization></UserData>\n");
            b.Append("    </component>\n");
            b.Append("  </settings>\n");
            b.Append("  <settings pass=\"specialize\">\n");
            b.Append("    <component name=\"Microsoft-Windows-Shell-Setup\" ").Append(Shell).Append(">\n");
            b.Append("      <ComputerName>").Append(X(computer)).Append("</ComputerName><TimeZone>Romance Standard Time</TimeZone>\n");
            b.Append("    </component>\n");
            b.Append("  </settings>\n");
            b.Append("  <settings pass=\"oobeSystem\">\n");
            b.Append("    <component name=\"Microsoft-Windows-International-Core\" ").Append(Shell).Append(">\n");
            b.Append("      <InputLocale>").Append(locale).Append("</InputLocale><SystemLocale>").Append(lang).Append("</SystemLocale><UILanguage>").Append(lang).Append("</UILanguage><UserLocale>").Append(lang).Append("</UserLocale>\n");
            b.Append("    </component>\n");
            b.Append("    <component name=\"Microsoft-Windows-Shell-Setup\" ").Append(Shell).Append(">\n");
            b.Append("      <UserAccounts><AdministratorPassword><Value>").Append(Encoded(password, "AdministratorPassword")).Append("</Value><PlainText>false</PlainText></AdministratorPassword></UserAccounts>\n");
            b.Append("      <AutoLogon><Enabled>true</Enabled><Username>").Append(admin).Append("</Username><LogonCount>1</LogonCount>");
            b.Append("<Password><Value>").Append(Encoded(password, "Password")).Append("</Value><PlainText>false</PlainText></Password></AutoLogon>\n");
            b.Append("      <OOBE><HideEULAPage>true</HideEULAPage><ProtectYourPC>3</ProtectYourPC></OOBE>\n");
            b.Append("      <FirstLogonCommands><SynchronousCommand wcm:action=\"add\"><Order>1</Order><CommandLine>").Append(run).Append("</CommandLine>");
            b.Append("<Description>Vigie : Active Directory</Description></SynchronousCommand></FirstLogonCommands>\n");
            b.Append("    </component>\n");
            b.Append("  </settings>\n");
            b.Append("</unattend>\n");
            return b.ToString();
        }

        /// <summary>
        /// Script de première ouverture de session. Les valeurs ont été contrôlées par AppDeploy.Check (domaine, nom NetBIOS) ou tirées au hasard
        /// (mot de passe de restauration) : aucune ne contient d'apostrophe.
        /// </summary>
        public static string Script(string domain, string netbios, string dsrm)
        {
            if (new[] { domain, netbios, dsrm }.Any(v => v == null || v.IndexOfAny(new[] { '\'', '"', '`', '$', '\r', '\n' }) >= 0))
            {
                throw new ArgumentException("Valeur refusée pour Active Directory.");
            }
            var ready =
                "$k = '" + Kvp + "'\r\n" +
                "for ($i = 0; $i -lt 360; $i++) {\r\n" +
                "  if ((Get-Service NTDS -ErrorAction SilentlyContinue).Status -eq 'Running' -and (Get-Service ADWS -ErrorAction SilentlyContinue).Status -eq 'Running') {\r\n" +
                "    New-ItemProperty -Path $k -Name VigieStep -Value ready -PropertyType String -Force | Out-Null\r\n" +
                "    Unregister-ScheduledTask -TaskName VigieReady -Confirm:$false\r\n" +
                "    Remove-Item -LiteralPath $PSCommandPath -Force\r\n" +
                "    break\r\n  }\r\n  Start-Sleep 10\r\n}\r\n";
            return
                "$ErrorActionPreference = 'Stop'\r\n" +
                "$k = '" + Kvp + "'\r\n" +
                "function Step($v) { if (-not (Test-Path $k)) { New-Item -Path $k -Force | Out-Null }; New-ItemProperty -Path $k -Name VigieStep -Value $v -PropertyType String -Force | Out-Null }\r\n" +
                "try {\r\n" +
                "  Step 'windows'\r\n" +
                // Après la promotion, Windows redémarre et le compte local devient celui du domaine : une tâche du système signale la fin.
                "  New-Item -ItemType Directory -Force -Path C:\\ProgramData\\Vigie | Out-Null\r\n" +
                "  Set-Content -LiteralPath C:\\ProgramData\\Vigie\\ready.ps1 -Encoding UTF8 -Value @'\r\n" + ready + "'@\r\n" +
                "  $a = New-ScheduledTaskAction -Execute powershell.exe -Argument '-NoProfile -ExecutionPolicy Bypass -File C:\\ProgramData\\Vigie\\ready.ps1'\r\n" +
                "  Register-ScheduledTask -TaskName VigieReady -Action $a -Trigger (New-ScheduledTaskTrigger -AtStartup) -User SYSTEM -RunLevel Highest -Force | Out-Null\r\n" +
                "  Step 'adds'\r\n" +
                "  Install-WindowsFeature AD-Domain-Services -IncludeManagementTools | Out-Null\r\n" +
                "  Step 'promote'\r\n" +
                "  Import-Module ADDSDeployment\r\n" +
                "  Install-ADDSForest -DomainName '" + domain + "' -DomainNetbiosName '" + netbios + "' -InstallDns -Force -SafeModeAdministratorPassword (ConvertTo-SecureString '" + dsrm + "' -AsPlainText -Force) | Out-Null\r\n" +
                "} catch {\r\n" +
                "  Step 'failed'\r\n" +
                "  New-ItemProperty -Path $k -Name VigieError -Value ($_.Exception.Message.Substring(0, [Math]::Min(400, $_.Exception.Message.Length))) -PropertyType String -Force | Out-Null\r\n" +
                "}\r\n";
        }

        /// <summary>
        /// Un ISO de Windows attend une touche pour démarrer : sans elle, la VM passe au disque vide. Frappes par WMI (Msvm_Keyboard),
        /// jamais par la fenêtre active : rien ne traverse le bureau de l'utilisateur.
        /// </summary>
        public static Task PressKeys(Guid vm, int seconds) => HyperV.Ps(
            "$end = (Get-Date).AddSeconds(" + seconds + "); while ((Get-Date) -lt $end) { try { $k = Get-CimInstance -Namespace root\\virtualization\\v2 -ClassName Msvm_Keyboard -Filter \"SystemName='" + vm
            + "'\"; if ($k) { Invoke-CimMethod -InputObject $k -MethodName TypeKey -Arguments @{ keyCode = [uint32]13 } | Out-Null } } catch { }; Start-Sleep -Milliseconds 600 }");

        /// <summary>Valeurs « Vigie* » publiées par l'invité. Vide tant que Windows n'a pas démarré avec ses services d'intégration.</summary>
        public static async Task<Dictionary<string, string>> Stage(Guid vm)
        {
            var rows = await HyperV.Rows("$c = Get-CimInstance -Namespace root\\virtualization\\v2 -ClassName Msvm_KvpExchangeComponent -Filter \"SystemName='" + vm + "'\" -ErrorAction SilentlyContinue;"
                + " foreach ($i in @($c.GuestExchangeItems) + @($c.GuestIntrinsicExchangeItems)) { if ($i) { $x = [xml]$i; $n = ($x.INSTANCE.PROPERTY | Where-Object { $_.NAME -eq 'Name' }).VALUE;"
                + " if ($n -like 'Vigie*') { @{ Name = $n; Data = ($x.INSTANCE.PROPERTY | Where-Object { $_.NAME -eq 'Data' }).VALUE } } } }").ConfigureAwait(false);
            var d = new Dictionary<string, string>();
            foreach (var r in rows)
            {
                if (r.S("Name") is string n)
                {
                    d[n] = r.S("Data") ?? "";
                }
            }
            return d;
        }
    }
}
