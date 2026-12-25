using System;
using System.Collections.Generic;
using System.Linq;
using System.Security;
using Microsoft.Win32;

namespace Vigie.Core.Virt
{
    /// <summary>Redirection TCP de l'hôte vers une VM, telle que Windows la garde (service Assistance IP, portproxy).</summary>
    public sealed class PortForward
    {
        public uint Listen;
        public int Port, ToPort;
        public string To;

        /// <summary>Adresse d'écoute telle que gardée par Windows (« * » pour une entrée créée sans adresse) : la suppression doit la reprendre à l'identique.</summary>
        public string RawListen;

        /// <summary>VM visée, d'après l'adresse ou ce que Vigie a retenu en créant la redirection.</summary>
        public Guid? Vm;

        public bool Lan => Listen == 0;
        public string Key => Cidr.Format(Listen) + "/" + Port;
        public string Text => (Lan ? "Réseau local" : "Cet ordinateur") + " :" + Port + " → " + To + ":" + ToPort;
    }

    /// <summary>
    /// Ouvre une VM d'un réseau NAT au réseau de l'hôte : portproxy relaie le port, une règle du pare-feu ne l'ouvre qu'au sous-réseau local
    /// et aux profils Privé et Domaine. Lecture sans droits dans le registre, écriture élevée. Les valeurs entrent dans le script en nombres et adresses contrôlés.
    /// </summary>
    public static class PortProxy
    {
        private const string Key = @"SYSTEM\CurrentControlSet\Services\PortProxy\v4tov4\tcp";
        public const string RuleGroup = "Vigie VM";

        public static List<PortForward> Read()
        {
            var list = new List<PortForward>();
            try
            {
                using var k = Registry.LocalMachine.OpenSubKey(Key);
                if (k == null)
                {
                    return list;
                }
                foreach (var name in k.GetValueNames().Take(500))
                {
                    if (Parse(name, k.GetValue(name) as string) is PortForward f)
                    {
                        list.Add(f);
                    }
                }
            }
            catch (Exception ex) when (ex is SecurityException || ex is UnauthorizedAccessException || ex is System.IO.IOException) { }
            return list;
        }

        /// <summary>Les entrées qui ne sont pas en adresses IPv4 (noms d'hôte, IPv6) sont ignorées : Vigie ne les a pas créées.</summary>
        internal static PortForward Parse(string name, string value)
        {
            var a = (name ?? "").Split('/');
            var b = (value ?? "").Split('/');
            if (a.Length != 2 || b.Length != 2)
            {
                return null;
            }
            var listen = a[0] == "*" ? "0.0.0.0" : a[0];
            if (!Cidr.TryParseIp(listen, out var l) || !Cidr.TryParseIp(b[0], out _))
            {
                return null;
            }
            if (!int.TryParse(a[1], out var p) || !int.TryParse(b[1], out var q) || !ValidPort(p) || !ValidPort(q))
            {
                return null;
            }
            return new PortForward { Listen = l, Port = p, To = b[0], ToPort = q, RawListen = a[0] };
        }

        public static bool ValidPort(int p) => p >= 1 && p <= 65535;

        private static string RuleName(int port) => "Vigie-VM-TCP-" + port;

        /// <summary>Le service Assistance IP porte les redirections : désactivé, rien ne passerait, et Vigie ne le réactive pas d'office.</summary>
        public const string ServiceCheck =
            "$s = Get-Service iphlpsvc -ErrorAction Stop\n" +
            "if ($s.StartType -eq 'Disabled') { throw 'Service Assistance IP désactivé' }\n" +
            "if ($s.Status -ne 'Running') { Start-Service iphlpsvc }\n";

        public static string AddScript(PortForward f)
        {
            if (!ValidPort(f.Port) || !ValidPort(f.ToPort) || !Cidr.TryParseIp(f.To, out _))
            {
                throw new ArgumentException("Redirection refusée.");
            }
            var listen = f.Lan ? "0.0.0.0" : "127.0.0.1";
            var s = "netsh interface portproxy delete v4tov4 listenport=" + f.Port + " listenaddress=" + listen + " | Out-Null\n" +
                    "netsh interface portproxy add v4tov4 listenport=" + f.Port + " listenaddress=" + listen + " connectport=" + f.ToPort + " connectaddress=" + f.To + " | Out-Null\n" +
                    "if ($LASTEXITCODE) { throw 'portproxy " + f.Port + "' }\n";
            if (f.Lan)
            {
                s += "if (-not (Get-NetFirewallRule -Name '" + RuleName(f.Port) + "' -ErrorAction SilentlyContinue)) { " +
                     "New-NetFirewallRule -Name '" + RuleName(f.Port) + "' -DisplayName 'Vigie : VM, port " + f.Port + "' -Group '" + RuleGroup + "' " +
                     "-Direction Inbound -Action Allow -Protocol TCP -LocalPort " + f.Port + " -RemoteAddress LocalSubnet -Profile Domain,Private | Out-Null }\n";
            }
            return s;
        }

        public static string RemoveScript(PortForward f)
        {
            if (!ValidPort(f.Port))
            {
                throw new ArgumentException("Port refusé.");
            }
            var listen = f.RawListen == "*" ? "" : " listenaddress=" + Cidr.Format(f.Listen);
            return "netsh interface portproxy delete v4tov4 listenport=" + f.Port + listen + " | Out-Null\n" +
                   "if ($LASTEXITCODE) { throw 'portproxy " + f.Port + " toujours en place' }\n" +
                   "Remove-NetFirewallRule -Name '" + RuleName(f.Port) + "' -ErrorAction SilentlyContinue\n";
        }
    }
}
