using System;
using Vigie.Core.Virt;

namespace Vigie.Tests
{
    /// <summary>Réglages d'une VM : ce qui part à chaud, ce qui demande un arrêt, et ce qui entre dans le script.</summary>
    internal static class VmTuningTests
    {
        private static VmRes Machine(string state, bool dynamicMemory)
        {
            return new VmRes
            {
                Id = new Guid("11111111-2222-3333-4444-555555555555"),
                Name = "essai'; Stop-Service x",
                State = state,
                Cores = 1,
                StartupMb = 1024,
                MinMb = 512,
                MaxMb = 1536,
                Dynamic = dynamicMemory,
                DisplayWidth = 1920,
                DisplayHeight = 1200
            };
        }

        public static void ProcessorLimitsAndPrioritiesApplyLive()
        {
            VmRes current = Machine("Running", false);
            VmRes wanted = current.Copy();

            wanted.CpuLimit = 50;
            wanted.CpuReserve = 10;
            wanted.CpuWeight = 200;
            wanted.MemoryPriority = 80;

            Check.Equal(0, VmTuning.NeedsStop(current, wanted).Count);
            Check.False(VmTuning.HasBlock(HostResources.Check(current, wanted)), "réglages à chaud bloqués");
            Check.Equal("$v = (Get-VM -Id '11111111-2222-3333-4444-555555555555');Set-VMProcessor -VM $v -Maximum 50 -Reserve 10 -RelativeWeight 200;Set-VMMemory -VM $v -Priority 80;",
                HostResources.ApplyScript(current, wanted));
        }

        public static void FixedMemoryChangesLiveButDynamicStartupDoesNot()
        {
            VmRes current = Machine("Running", false);
            VmRes wanted = current.Copy();

            wanted.StartupMb = 1280;
            Check.Equal(0, VmTuning.NeedsStop(current, wanted).Count);

            current.Dynamic = true;
            wanted.Dynamic = true;
            Check.Equal(1, VmTuning.NeedsStop(current, wanted).Count);

            current = Machine("Saved", false);
            wanted = current.Copy();
            wanted.StartupMb = 1280;
            Check.Equal(1, VmTuning.NeedsStop(current, wanted).Count);
        }

        public static void DynamicBoundsMoveOneWayWhileRunning()
        {
            VmRes current = Machine("Running", true);
            VmRes wanted = current.Copy();

            wanted.MinMb = 256;
            wanted.MaxMb = 2048;
            Check.Equal(0, VmTuning.NeedsStop(current, wanted).Count);

            wanted.MinMb = 768;
            wanted.MaxMb = 1280;
            Check.Equal(2, VmTuning.NeedsStop(current, wanted).Count);
        }

        public static void CoresAndDisplayNeedAStoppedMachine()
        {
            VmRes current = Machine("Running", false);
            VmRes wanted = current.Copy();

            wanted.Cores = 2;
            wanted.DisplayMode = VmTuning.DisplaySingle;
            wanted.DisplayWidth = 1280;
            wanted.DisplayHeight = 720;

            Check.Equal(2, VmTuning.NeedsStop(current, wanted).Count);
            Check.True(VmTuning.HasBlock(VmTuning.CheckAll(current, wanted, false)), "changement à froid accepté en marche");
            Check.False(VmTuning.HasBlock(VmTuning.CheckAll(current, wanted, true)), "changement refusé malgré l'arrêt");
            Check.True(HostResources.ApplyScript(current, wanted).EndsWith("Set-VMVideo -VM $v -ResolutionType Single -HorizontalResolution 1280 -VerticalResolution 720;", StringComparison.Ordinal), "script de résolution");
        }

        public static void InvalidValuesAreBlocked()
        {
            VmRes current = Machine("Off", false);
            VmRes wanted = current.Copy();

            Check.False(VmTuning.IsValidSize(1921, 1080), "largeur impaire");
            Check.False(VmTuning.IsValidSize(320, 200), "trop petit");
            Check.True(VmTuning.IsValidSize(1366, 768), "taille courante");

            wanted.CpuReserve = 60;
            wanted.CpuLimit = 50;
            Check.True(VmTuning.HasBlock(VmTuning.Check(current, wanted)), "réserve au-dessus de la limite");
        }

        public static void UnknownDisplayModeNeverReachesTheScript()
        {
            VmRes current = Machine("Off", false);
            VmRes wanted = current.Copy();
            bool isRefused = false;

            wanted.DisplayMode = "Single; Stop-Service x";
            try
            {
                HostResources.ApplyScript(current, wanted);
            }
            catch (ArgumentException)
            {
                isRefused = true;
            }
            Check.True(isRefused, "mode d'écran inconnu refusé");
        }
    }
}
