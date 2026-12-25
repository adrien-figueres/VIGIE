using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Vigie.Core.Connect
{
    /// <summary>Dossier de ce poste ou partage réseau, présenté comme les autres explorateurs.</summary>
    public sealed class LocalFs : IRemoteFs
    {
        private const int MaxEntries = 50000;
        private readonly string _root;

        public string Title { get; }

        public LocalFs(string root)
        {
            if (string.IsNullOrWhiteSpace(root) || !Path.IsPathRooted(root))
            {
                throw new ArgumentException("Dossier refusé : chemin absolu attendu.");
            }
            _root = Path.GetFullPath(root);
            Title = _root;
        }

        public Task<string> Home(CancellationToken ct = default) => Task.FromResult(_root);

        public Task<List<RemoteItem>> List(string path, CancellationToken ct = default) => Task.Run(() =>
        {
            var dir = new DirectoryInfo(path);
            var items = new List<RemoteItem>();
            foreach (var i in dir.EnumerateFileSystemInfos())
            {
                ct.ThrowIfCancellationRequested();
                if (items.Count >= MaxEntries)
                {
                    break;
                }
                var isDir = (i.Attributes & FileAttributes.Directory) != 0;
                items.Add(new RemoteItem
                {
                    Name = i.Name,
                    Path = i.FullName,
                    Dir = isDir,
                    Link = (i.Attributes & FileAttributes.ReparsePoint) != 0,
                    Size = isDir ? 0 : ((FileInfo)i).Length,
                    Modified = i.LastWriteTimeUtc,
                });
            }
            return items.OrderByDescending(i => i.Dir).ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }, ct);

        public Task Download(RemoteItem item, string localFile, IProgress<long> progress, CancellationToken ct) =>
            Task.Run(() => Copy(item.Path, localFile, progress, ct), ct);

        public Task<string> Upload(string localFile, string remoteDir, IProgress<long> progress, CancellationToken ct) => Task.Run(() =>
        {
            var target = Path.Combine(remoteDir, CheckName(Path.GetFileName(localFile)));
            Copy(localFile, target, progress, ct);
            return target;
        }, ct);

        public Task MakeDir(string parent, string name, CancellationToken ct = default) =>
            Task.Run(() => { Directory.CreateDirectory(Path.Combine(parent, CheckName(name))); }, ct);

        public Task Delete(RemoteItem item, CancellationToken ct = default) => Task.Run(() =>
        {
            if (item.Dir)
            {
                if (Directory.EnumerateFileSystemEntries(item.Path).Any())
                {
                    throw new IOException("Le dossier « " + item.Name + " » n'a pas pu être supprimé : il doit être vide.");
                }
                Directory.Delete(item.Path, false);
            }
            else
            {
                File.Delete(item.Path);
            }
        }, ct);

        public Task Rename(RemoteItem item, string newName, CancellationToken ct = default) => Task.Run(() =>
        {
            var target = Path.Combine(Path.GetDirectoryName(item.Path) ?? _root, CheckName(newName));
            if (item.Dir)
            {
                Directory.Move(item.Path, target);
            }
            else
            {
                File.Move(item.Path, target);
            }
        }, ct);

        public string Parent(string path)
        {
            try
            {
                return Directory.GetParent(path.TrimEnd('\\', '/') + (path.EndsWith(":\\", StringComparison.Ordinal) ? "\\" : ""))?.FullName;
            }
            catch (Exception ex) when (ex is ArgumentException || ex is IOException)
            {
                return null;
            }
        }

        public void Dispose() { }

        private static string CheckName(string name)
        {
            if (string.IsNullOrEmpty(name) || name == "." || name == ".." || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                throw new IOException("Nom refusé : ni séparateur, ni « . » ou « .. », ni caractère interdit.");
            }
            return name;
        }

        private static void Copy(string from, string to, IProgress<long> progress, CancellationToken ct)
        {
            var part = to + ".part";
            var ok = false;
            try
            {
                using (var src = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var dst = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    var buf = new byte[256 * 1024];
                    long done = 0;
                    int n;
                    while ((n = src.Read(buf, 0, buf.Length)) > 0)
                    {
                        ct.ThrowIfCancellationRequested();
                        dst.Write(buf, 0, n);
                        done += n;
                        progress?.Report(done);
                    }
                }
                ok = true;
            }
            finally
            {
                if (!ok)
                {
                    try
                    {
                        File.Delete(part);
                    }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
                }
            }
            if (File.Exists(to))
            {
                File.Delete(to);
            }
            File.Move(part, to);
        }
    }
}
