using System;
using System.IO;
using System.Reflection;
using Vigie.Core;
using Vigie.Core.Updates;

namespace Vigie.Tests
{
    internal static class UpdateTests
    {
        private const string Digest = "0d9e0228b2674137ea1a2853566c98a0278ad52ab2582c3d6dbd75373848c395";

        public static void TagFollowsTheVersionFormat()
        {
            Check.Equal(new Version(1, 1, 2), UpdateRelease.ParseTag("v1.001.02"));
            Check.Equal(new Version(9, 999, 99), UpdateRelease.ParseTag("v9.999.99"));
            Check.Equal(null, UpdateRelease.ParseTag("v1.1.2"));
            Check.Equal(null, UpdateRelease.ParseTag("1.001.02"));
            Check.Equal(null, UpdateRelease.ParseTag("v1.001.02\n"));
            Check.Equal(null, UpdateRelease.ParseTag("v1.001.02-beta"));
            Check.Equal(null, UpdateRelease.ParseTag(null));
        }

        public static void OnlyAStrictlyNewerVersionIsOffered()
        {
            Check.True(UpdateRelease.IsNewer(new Version(1, 1, 2), new Version(1, 1, 1, 0)), "build suivant");
            Check.True(UpdateRelease.IsNewer(new Version(1, 2, 1), new Version(1, 1, 99, 0)), "mineure après le build 99");
            Check.True(UpdateRelease.IsNewer(new Version(1, 10, 1), new Version(1, 9, 1, 0)), "comparaison par nombres");
            Check.False(UpdateRelease.IsNewer(new Version(1, 1, 1), new Version(1, 1, 1, 0)), "même version");
            Check.False(UpdateRelease.IsNewer(new Version(1, 1, 1), new Version(1, 2, 1, 0)), "version plus ancienne");
        }

        public static void ReleaseIsRead()
        {
            UpdateRelease release = UpdateRelease.Parse(ReleaseJson("v1.001.02", "v1.001.02", "sha256:" + Digest));

            Check.Equal("1.001.02", release.DisplayVersion);
            Check.Equal(Digest, release.Sha256);
            Check.Equal(4096L, release.Size);
        }

        public static void SuspiciousReleasesAreRefused()
        {
            AssertRefused(ReleaseJson("v1.1.2", "v1.1.2", "sha256:" + Digest), "ancien format");
            AssertRefused(ReleaseJson("v1.001.02", "v1.001.01", "sha256:" + Digest), "fichier d'une autre version");
            AssertRefused(ReleaseJson("v1.001.02", "v1.001.02", ""), "empreinte absente");
            AssertRefused("{\"tag_name\":\"v1.001.02\",\"assets\":[]}", "aucun fichier");
            AssertRefused("pas du JSON", "réponse illisible");
        }

        public static void ReplacementKeepsThePreviousVersion()
        {
            string folder = CreateFolder();
            string executablePath = Path.Combine(folder, "Vigie.exe");
            string newPath = executablePath + ".maj";

            try
            {
                File.WriteAllText(executablePath, "ancien");
                File.WriteAllText(newPath, "nouveau");
                using (new FileStream(newPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
                {
                    UpdateInstaller.Replace(newPath, executablePath);
                }
                Check.Equal("nouveau", File.ReadAllText(executablePath));
                Check.Equal("ancien", File.ReadAllText(executablePath + ".ancien"));
            }
            finally
            {
                Directory.Delete(folder, true);
            }
        }

        public static void FailedReplacementRestoresTheExecutable()
        {
            string folder = CreateFolder();
            string executablePath = Path.Combine(folder, "Vigie.exe");
            bool failed = false;

            try
            {
                File.WriteAllText(executablePath, "ancien");
                try
                {
                    UpdateInstaller.Replace(Path.Combine(folder, "absent.exe"), executablePath);
                }
                catch (FileNotFoundException)
                {
                    failed = true;
                }
                Check.True(failed, "échec signalé");
                Check.Equal("ancien", File.ReadAllText(executablePath));
            }
            finally
            {
                Directory.Delete(folder, true);
            }
        }

        public static void UnsignedFileIsRefused()
        {
            string unsignedPath = Assembly.GetExecutingAssembly().Location;

            using (FileStream file = new FileStream(unsignedPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Check.True(Authenticode.CompareSigner(file, unsignedPath) != null, "fichier sans signature refusé");
            }
        }

        private static string CreateFolder()
        {
            string folder = Path.Combine(Path.GetTempPath(), "Vigie-tests-" + Guid.NewGuid().ToString("N"));

            Directory.CreateDirectory(folder);
            return folder;
        }

        private static string ReleaseJson(string tag, string fileTag, string digest)
        {
            return "{\"tag_name\":\"" + tag + "\",\"assets\":[{\"name\":\"Vigie.exe\",\"size\":4096,\"digest\":\"" + digest
                + "\",\"browser_download_url\":\"https://github.com/adrien-figueres/VIGIE/releases/download/" + fileTag + "/Vigie.exe\"}]}";
        }

        private static void AssertRefused(string json, string description)
        {
            bool refused = false;

            try
            {
                UpdateRelease.Parse(json);
            }
            catch (UpdateException)
            {
                refused = true;
            }
            Check.True(refused, description);
        }
    }
}
