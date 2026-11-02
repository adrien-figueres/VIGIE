using System;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Vigie.Core.Term;

namespace Vigie.Core.Virt
{
    /// <summary>
    /// Machine dont on gère les paquets. Le script voyage encodé en base64 : aucun guillemet ni caractère spécial ne traverse
    /// la ligne de commande Windows ni le shell de l'invité avant le décodage.
    /// </summary>
    public abstract class PkgTarget
    {
        public string Name { get; protected set; }
        public PkgProbe Probe { get; set; }
        public bool IsVm { get; protected set; }

        /// <summary>L'élévation demande une saisie : l'action se déroule alors dans un terminal, où seul sudo voit le mot de passe.</summary>
        public virtual bool NeedsTerminal => false;

        protected static string Pipe(string script, bool root, bool free) =>
            "echo " + Convert.ToBase64String(new UTF8Encoding(false).GetBytes(script)) + " | base64 -d | " + (root ? free ? "sudo -n sh" : "sudo sh" : "sh");

        public abstract Task<ShResult> Read(string script, CancellationToken ct = default);
        public abstract Task<ShResult> Write(string script, Action<string> onLine, CancellationToken ct);
        public virtual TermSession OpenWrite(string script, int cols, int rows) => throw new NotSupportedException();
    }

    public sealed class WslTarget : PkgTarget
    {
        public WslTarget(string distro) { Name = distro; }

        // Le compte root de WSL s'obtient sans mot de passe : -u root évite de dépendre de sudo, absent de certaines images.
        private Task<ShResult> Exec(string script, Action<string> onLine, CancellationToken ct) => Sh.Run(Wsl.Exe,
            "-d " + Wsl.CheckName(Name) + " -u root --exec /bin/sh -c \"" + Pipe(script, false, false) + "\"", onLine, ct, new UTF8Encoding(false));

        public override Task<ShResult> Read(string script, CancellationToken ct = default) => Exec(script, null, ct);
        public override Task<ShResult> Write(string script, Action<string> onLine, CancellationToken ct) => Exec(script, onLine, ct);
    }

    public sealed class VmTarget : PkgTarget
    {
        private readonly Guid _vm;
        private readonly string _ip, _user;

        public VmTarget(Guid vm, string name, string ip, string user)
        {
            _vm = vm;
            Name = name;
            _ip = ip;
            _user = user;
            IsVm = true;
        }

        public override bool NeedsTerminal => Probe != null && !Probe.Root && !Probe.SudoFree;

        private string Remote(string script, bool free)
        {
            var asRoot = Probe != null && Probe.Root;
            return Pipe(script, !asRoot, free);
        }

        public string User => _user;

        public override Task<ShResult> Read(string script, CancellationToken ct = default) =>
            DockerProbe.Stream(_ip, _user, Pipe(script, false, false), VmKeys.Options(_vm), null, ct);

        public override Task<ShResult> Write(string script, Action<string> onLine, CancellationToken ct) =>
            DockerProbe.Stream(_ip, _user, Remote(script, true), VmKeys.Options(_vm), onLine, ct);

        public override TermSession OpenWrite(string script, int cols, int rows)
        {
            var s = new TermSession(Name, cols, rows);
            s.Start(DockerProbe.SshExe, DockerProbe.TtyArgs(_ip, _user, Remote(script, false), VmKeys.Options(_vm)));
            return s;
        }

        /// <summary>Script qui installe la clé propre à cette VM, créée ici au besoin.</summary>
        public async Task<string> PrepareKey() => VmKeys.InstallScript(await VmKeys.Ensure(_vm));

        /// <summary>Session libre : le seul accès à une VM cloud, dont le compte n'a pas de mot de passe sur la console.</summary>
        public TermSession OpenShell(int cols, int rows)
        {
            var s = new TermSession(Name, cols, rows);
            s.Start(DockerProbe.SshExe, DockerProbe.TtyArgs(_ip, _user, "exec $SHELL -l", VmKeys.Options(_vm)));
            return s;
        }

        public TermSession OpenFirstLogin(string script, int cols, int rows)
        {
            var s = new TermSession(Name, cols, rows);
            s.Start(DockerProbe.SshExe, DockerProbe.FirstLoginArgs(_ip, _user, Pipe(script, false, false)));
            return s;
        }
    }
}
