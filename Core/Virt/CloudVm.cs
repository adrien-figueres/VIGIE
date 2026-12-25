using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Vigie.Core.Virt
{
    /// <summary>
    /// VM créée depuis une image cloud : pas d'installateur, et SSH prêt sans qu'un mot de passe existe.
    /// Vigie choisit les deux clés avant le premier démarrage, celle du compte et celle de la machine : l'identité de la VM
    /// est connue d'avance, il n'y a jamais d'empreinte à valider à l'aveugle.
    /// </summary>
    public static class CloudVm
    {
        public const int WaitSeconds = 300;
        private const int PollMs = 5000;

        private static readonly HashSet<Guid> Running = new HashSet<Guid>();

        public static bool Watching(Guid vm)
        {
            lock (Running)
            {
                return Running.Contains(vm);
            }
        }

        /// <summary>Crée la VM éteinte, disque de premier démarrage branché. Une étape qui échoue ne laisse ni VM, ni disque, ni clé.</summary>
        /// <param name="keyboard">Disposition XKB à poser dans la VM (« fr »), ou null pour garder le QWERTY US de l'image.</param>
        public static async Task<Guid?> Create(VmSpec s, string image, Action<string> log, IProgress<double> progress, CancellationToken ct, string keyboard = null)
        {
            await HyperV.BuildDisk(s, image, log, progress, ct);
            var id = await HyperV.Create(s, log);
            if (id == null)
            {
                return null;
            }
            var vm = id.Value;
            try
            {
                var account = await VmKeys.Ensure(vm);
                var host = await VmKeys.NewHostKey(vm);
                var iso = Path.Combine(s.Folder, s.Name, CloudSeed.FileName);
                await Task.Run(() => CloudSeed.Write(iso, CloudSeed.UserData(s.Name, VmKeys.Authorized(account), host.Private, host.Public, keyboard), CloudSeed.MetaData(vm, s.Name)));
                if (!await HyperV.AttachSeed(vm, iso))
                {
                    File.Delete(iso);
                    throw new IOException("Le disque de premier démarrage n'a pas pu être branché, voir la Boîte noire.");
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException)
            {
                VmKeys.Forget(vm);
                await HyperV.Discard(vm, s);
                throw;
            }
            var entry = VmNet.VmEntry(vm);
            entry.SshUser = CloudSeed.Account;
            entry.FirstBoot = true;
            // Sans réglage, l'image garde son QWERTY US : « Coller dans la VM » doit le savoir.
            entry.Keyboard = (keyboard == null || keyboard == "us" ? GuestKeyboard.UsQwerty : GuestKeyboard.Host).ToString();
            VmNet.Save();
            return vm;
        }

        /// <summary>
        /// Attend la fin du premier démarrage puis retire le disque, qui contient la clé privée d'hôte. La réponse SSH n'est crue
        /// que signée par cette clé : une autre machine à cette adresse ne peut pas faire croire que la VM est prête.
        /// </summary>
        public static async Task<bool> Finish(Guid vm, int seconds)
        {
            lock (Running)
            {
                if (!Running.Add(vm))
                {
                    return false;
                }
            }
            try
            {
                var limit = DateTime.UtcNow.AddSeconds(seconds);
                do
                {
                    if (await Done(vm))
                    {
                        if (!await HyperV.DropSeed(vm))
                        {
                            return false;
                        }
                        VmNet.VmEntry(vm).FirstBoot = false;
                        VmNet.Save();
                        return true;
                    }
                    if (DateTime.UtcNow < limit)
                    {
                        await Task.Delay(PollMs);
                    }
                }
                while (DateTime.UtcNow < limit);
                return false;
            }
            finally
            {
                lock (Running)
                {
                    Running.Remove(vm);
                }
            }
        }

        private static async Task<bool> Done(Guid vm)
        {
            var net = await VmNet.Read();
            var ip = net.Nics.FirstOrDefault(n => n.Vm == vm && n.Ip != null)?.Ip;
            if (ip == null)
            {
                return false;
            }
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var r = await DockerProbe.Stream(ip, CloudSeed.Account, "test -f " + CloudSeed.DoneFile, VmKeys.Options(vm), null, cts.Token);
            return r.Ok;
        }

        /// <summary>La VM disparaît avant la fin de son premier démarrage : son disque de démarrage ne reste pas derrière elle.</summary>
        public static async Task Forget(Guid vm)
        {
            await HyperV.DropSeed(vm);
            VmNet.VmEntry(vm).FirstBoot = false;
            VmNet.Save();
        }
    }
}
