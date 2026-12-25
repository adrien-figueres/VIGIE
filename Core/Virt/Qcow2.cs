using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;

namespace Vigie.Core.Virt
{
    /// <summary>
    /// Convertit une image qcow2 en VHD dynamique, seul format que Hyper-V sait reprendre : le format commun des images cloud
    /// des distributions, sans dépendre de qemu-img. Le fichier a passé le contrôle d'empreinte, mais ses offsets restent
    /// bornés : une image mal formée doit échouer, pas lire ou allouer n'importe quoi.
    /// </summary>
    public static class Qcow2
    {
        private const uint Magic = 0x514649FB;
        private const int BlockBytes = 2 << 20;
        private const ulong OffsetMask = 0x00FFFFFFFFFFFE00;
        private const long MaxDiskBytes = 256L << 30;

        private static ulong Be64(byte[] b, int at) => ((ulong)Be32(b, at) << 32) | Be32(b, at + 4);
        private static uint Be32(byte[] b, int at) => (uint)(b[at] << 24 | b[at + 1] << 16 | b[at + 2] << 8 | b[at + 3]);

        private static void Put(byte[] b, int at, ulong v)
        {
            Put(b, at, (uint)(v >> 32));
            Put(b, at + 4, (uint)v);
        }
        private static void Put(byte[] b, int at, uint v)
        {
            b[at] = (byte)(v >> 24);
            b[at + 1] = (byte)(v >> 16);
            b[at + 2] = (byte)(v >> 8);
            b[at + 3] = (byte)v;
        }

        private sealed class Image
        {
            public Stream File;
            public int ClusterBits, ClusterSize;
            public long Size;
            public byte[] L1;
            public byte[] L2;
            public long L2At = -1;

            public void Read(long at, byte[] into, int count)
            {
                if (at < 0 || at + count > File.Length)
                {
                    throw new InvalidDataException("Image qcow2 tronquée.");
                }
                File.Position = at;
                var got = 0;
                while (got < count)
                {
                    var n = File.Read(into, got, count - got);
                    if (n <= 0)
                    {
                        throw new InvalidDataException("Image qcow2 tronquée.");
                    }
                    got += n;
                }
            }
        }

        private static Image Open(Stream file)
        {
            var h = new byte[112];
            if (file.Length < h.Length)
            {
                throw new InvalidDataException("Fichier qcow2 trop court.");
            }
            var img = new Image { File = file };
            img.Read(0, h, h.Length);
            if (Be32(h, 0) != Magic)
            {
                throw new InvalidDataException("Ce fichier n'est pas une image qcow2.");
            }
            var version = Be32(h, 4);
            if (version != 2 && version != 3)
            {
                throw new InvalidDataException("Version de qcow2 non prise en charge.");
            }
            if (Be64(h, 8) != 0)
            {
                throw new InvalidDataException("Image qcow2 liée à un fichier de base : refusée.");
            }
            if (Be32(h, 32) != 0)
            {
                throw new InvalidDataException("Image qcow2 chiffrée : refusée.");
            }
            img.ClusterBits = (int)Be32(h, 20);
            if (img.ClusterBits < 9 || img.ClusterBits > 21)
            {
                throw new InvalidDataException("Taille de bloc qcow2 refusée.");
            }
            img.ClusterSize = 1 << img.ClusterBits;
            var size = Be64(h, 24);
            if (size == 0 || size > MaxDiskBytes)
            {
                throw new InvalidDataException("Taille de disque qcow2 refusée.");
            }
            img.Size = (long)size;
            // Bits d'incompatibilité : disque externe, compression zstd, L2 étendus, ou image marquée corrompue.
            if (version == 3 && Be64(h, 72) != 0)
            {
                throw new InvalidDataException("Variante de qcow2 non prise en charge.");
            }

            var l1Count = Be32(h, 36);
            var needed = (img.Size + (1L << (2 * img.ClusterBits - 3)) - 1) >> (2 * img.ClusterBits - 3);
            if (l1Count < needed || l1Count > 1 << 24)
            {
                throw new InvalidDataException("Table qcow2 incohérente.");
            }
            img.L1 = new byte[l1Count * 8];
            img.Read((long)Be64(h, 40), img.L1, img.L1.Length);
            img.L2 = new byte[img.ClusterSize];
            return img;
        }

        /// <summary>Remplit <paramref name="into"/> avec le bloc logique demandé. Faux si le bloc est vide.</summary>
        private static bool ReadCluster(Image img, long index, byte[] into, int at, byte[] packed)
        {
            var perL2 = img.ClusterSize / 8;
            var l1 = index / perL2;
            var entry = Be64(img.L1, (int)l1 * 8) & OffsetMask;
            if (entry == 0)
            {
                return false;
            }
            if ((long)entry != img.L2At)
            {
                img.Read((long)entry, img.L2, img.ClusterSize);
                img.L2At = (long)entry;
            }

            var e = Be64(img.L2, (int)(index % perL2) * 8);
            if ((e & (1UL << 62)) != 0)
            {
                var offsetBits = 62 - (img.ClusterBits - 8);
                var host = (long)(e & ((1UL << offsetBits) - 1));
                var sectors = (long)((e >> offsetBits) & ((1UL << (img.ClusterBits - 8)) - 1)) + 1;
                var length = (int)Math.Min(sectors * 512 - (host & 511), packed.Length);
                length = (int)Math.Min(length, Math.Max(0, img.File.Length - host));
                img.Read(host, packed, length);
                using var z = new DeflateStream(new MemoryStream(packed, 0, length), CompressionMode.Decompress);
                var got = 0;
                while (got < img.ClusterSize)
                {
                    var n = z.Read(into, at + got, img.ClusterSize - got);
                    if (n <= 0)
                    {
                        throw new InvalidDataException("Bloc compressé incomplet.");
                    }
                    got += n;
                }
                return true;
            }

            if ((e & 1) != 0)
            {
                return false; // bloc marqué tout à zéro
            }
            var offset = e & OffsetMask;
            if (offset == 0)
            {
                return false;
            }
            var data = new byte[img.ClusterSize];
            img.Read((long)offset, data, data.Length);
            Buffer.BlockCopy(data, 0, into, at, data.Length);
            return true;
        }

        /// <summary>Écrit un VHD dynamique. Les blocs vides ne sont pas écrits : une image de 10 Go n'en occupe que les données utiles.</summary>
        public static void ToVhd(string source, string target, Action<double> progress, CancellationToken ct)
        {
            using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
            var img = Open(input);
            var blocks = (img.Size + BlockBytes - 1) / BlockBytes;
            var diskBytes = blocks * BlockBytes; // Hyper-V redimensionne ensuite : l'alignement simplifie le format
            var tableBytes = (blocks * 4 + 511) / 512 * 512;
            var perBlock = BlockBytes / img.ClusterSize;
            if (img.ClusterSize > BlockBytes)
            {
                throw new InvalidDataException("Taille de bloc qcow2 refusée.");
            }

            var bat = Enumerable.Repeat((byte)0xFF, (int)tableBytes).ToArray();
            var id = Guid.NewGuid().ToByteArray();
            using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20);
            const long headerAt = 512;
            const long tableAt = headerAt + 1024;
            var next = tableAt + tableBytes;
            output.Write(Footer(diskBytes, id), 0, 512);
            output.Write(Header(tableAt, (uint)blocks), 0, 1024);
            output.Write(bat, 0, bat.Length);

            var block = new byte[BlockBytes];
            var bitmap = Enumerable.Repeat((byte)0xFF, 512).ToArray();
            var packed = new byte[img.ClusterSize + 1024];
            for (long b = 0; b < blocks; b++)
            {
                ct.ThrowIfCancellationRequested();
                Array.Clear(block, 0, block.Length);
                var used = false;
                for (var c = 0; c < perBlock; c++)
                {
                    var cluster = b * perBlock + c;
                    if (cluster << img.ClusterBits >= img.Size)
                    {
                        break;
                    }
                    used |= ReadCluster(img, cluster, block, c * img.ClusterSize, packed);
                }
                if (used && block.Any(x => x != 0))
                {
                    Put(bat, (int)b * 4, (uint)(next / 512));
                    output.Position = next;
                    output.Write(bitmap, 0, 512);
                    output.Write(block, 0, BlockBytes);
                    next += 512 + BlockBytes;
                }
                if ((b & 63) == 0)
                {
                    progress?.Invoke((double)(b + 1) / blocks);
                }
            }

            output.Position = next;
            output.Write(Footer(diskBytes, id), 0, 512);
            output.Position = tableAt;
            output.Write(bat, 0, bat.Length);
        }

        private static uint Checksum(byte[] b, int skipAt)
        {
            uint sum = 0;
            for (var i = 0; i < b.Length; i++)
            {
                if (i < skipAt || i >= skipAt + 4)
                {
                    sum += b[i];
                }
            }
            return ~sum;
        }

        private static byte[] Footer(long size, byte[] id)
        {
            var f = new byte[512];
            Encoding.ASCII.GetBytes("conectix").CopyTo(f, 0);
            Put(f, 8, 2u);                 // fonctions réservées
            Put(f, 12, 0x00010000u);       // version du format
            Put(f, 16, 512UL);             // position de l'en-tête dynamique
            Encoding.ASCII.GetBytes("vig ").CopyTo(f, 28);
            Put(f, 32, 0x00010000u);
            Encoding.ASCII.GetBytes("Wi2k").CopyTo(f, 36);
            Put(f, 40, (ulong)size);
            Put(f, 48, (ulong)size);
            Put(f, 56, Geometry(size));
            Put(f, 60, 3u);                // disque dynamique
            id.CopyTo(f, 68);
            Put(f, 64, Checksum(f, 64));
            return f;
        }

        private static byte[] Header(long tableAt, uint blocks)
        {
            var h = new byte[1024];
            Encoding.ASCII.GetBytes("cxsparse").CopyTo(h, 0);
            Put(h, 8, ulong.MaxValue);
            Put(h, 16, (ulong)tableAt);
            Put(h, 24, 0x00010000u);
            Put(h, 28, blocks);
            Put(h, 32, (uint)BlockBytes);
            Put(h, 36, Checksum(h, 36));
            return h;
        }

        /// <summary>Géométrie CHS exigée par le format, calcul de la spécification VHD.</summary>
        private static uint Geometry(long size)
        {
            var total = Math.Min(size / 512, 65535L * 16 * 255);
            int spt, heads;
            long cth;
            if (total >= 65535L * 16 * 63)
            {
                spt = 255;
                heads = 16;
                cth = total / spt;
            }
            else
            {
                spt = 17;
                cth = total / spt;
                heads = (int)Math.Max((cth + 1023) / 1024, 4);
                if (cth >= heads * 1024 || heads > 16)
                {
                    spt = 31;
                    heads = 16;
                    cth = total / spt;
                }
                if (cth >= heads * 1024)
                {
                    spt = 63;
                    heads = 16;
                    cth = total / spt;
                }
            }
            return (uint)((cth / heads) << 16 | (long)heads << 8 | (long)spt);
        }
    }
}
