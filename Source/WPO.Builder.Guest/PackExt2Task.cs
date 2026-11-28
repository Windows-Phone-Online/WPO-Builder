using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace WPO.Builder.Guest;

internal static class PackExt2Task
{
    public static void Run(GuestTaskSpec spec)
    {
        Console.WriteLine("=== [WPO-Builder C# PACK EXT2] Starting ===");
        GuestProc.Run("apk", ["update"]);
        GuestProc.Run("apk", ["add", "--no-cache", "e2fsprogs", "e2fsprogs-extra", "tar", "coreutils"]);

        const String dataRoot = "/mnt/data-root";
        Directory.CreateDirectory(dataRoot);
        GuestProc.Run("tar", ["-xf", "/work/src/data-root.tar", "-C", dataRoot]);
        GuestProc.ChmodExec(Path.Combine(dataRoot, "wpo-device-init.sh"));
        GuestProc.ChmodExec(Path.Combine(dataRoot, "wpo-dsi-guard"));

        Int64 verifyBytes = spec.VerifyExpandBytes > 0 ? spec.VerifyExpandBytes : 12949896192L;

        Console.WriteLine("=== [1/2] Packing ext2 image to /dev/vdb ===");
        GuestProc.Run("mke2fs", [
            "-F", "-t", "ext2", "-b", "4096", "-I", "128",
            "-O", "^64bit,^metadata_csum,^ext_attr,^resize_inode",
            "-L", "WPO_DATA", "-d", dataRoot, "/dev/vdb"
        ]);
        GuestProc.Run("e2fsck", ["-fn", "/dev/vdb"]);
        GuestProc.Sync();

        Console.WriteLine($"=== [2/2] Running resize2fs ({verifyBytes} B) + WPO-Bootloader pure C# ext2 readback test ===");
        const String testExt2 = "/tmp/test_expand.ext2";
        GuestProc.Run("cp", ["/dev/vdb", testExt2]);
        GuestProc.Run("truncate", ["-s", verifyBytes.ToString(), testExt2]);
        GuestProc.Run("e2fsck", ["-p", testExt2], ignoreExitCode: true);
        GuestProc.Run("resize2fs", [testExt2]);
        GuestProc.Run("e2fsck", ["-fn", testExt2]);

        String dump = GuestProc.Capture("dumpe2fs", ["-h", testExt2], ignoreExitCode: true);
        foreach (String line in dump.Split('\n'))
        {
            if (line.Contains("Filesystem features", StringComparison.Ordinal) ||
                line.Contains("Block count", StringComparison.Ordinal) ||
                line.Contains("Free blocks", StringComparison.Ordinal) ||
                line.Contains("Block size", StringComparison.Ordinal) ||
                line.Contains("Inode size", StringComparison.Ordinal) ||
                line.Contains("Blocks per group", StringComparison.Ordinal) ||
                line.Contains("Inodes per group", StringComparison.Ordinal))
            {
                Console.WriteLine(line.TrimEnd());
            }
        }

        VerifyExt2Readback(testExt2, dataRoot);
        if (File.Exists(testExt2)) File.Delete(testExt2);
        Console.WriteLine("=== [WPO-Builder PACK EXT2] SUCCESS ===");
    }

    private static void VerifyExt2Readback(String ext2Path, String dataRoot)
    {
        using FileStream fs = File.OpenRead(ext2Path);
        Byte[] sb = new Byte[1024];
        fs.Seek(1024, SeekOrigin.Begin);
        fs.ReadExactly(sb);

        UInt32 blocksCnt = BinaryPrimitives.ReadUInt32LittleEndian(sb.AsSpan(4, 4));
        UInt32 logBs = BinaryPrimitives.ReadUInt32LittleEndian(sb.AsSpan(24, 4));
        UInt32 blocksPerGrp = BinaryPrimitives.ReadUInt32LittleEndian(sb.AsSpan(32, 4));
        UInt32 inodesPerGrp = BinaryPrimitives.ReadUInt32LittleEndian(sb.AsSpan(40, 4));
        UInt16 magic = BinaryPrimitives.ReadUInt16LittleEndian(sb.AsSpan(56, 2));
        UInt16 inodeSz = BinaryPrimitives.ReadUInt16LittleEndian(sb.AsSpan(88, 2));
        Int32 bs = 1024 << (Int32)logBs;
        Int64 bgdtBlk = bs == 1024 ? 2 : 1;

        if (magic != 0xEF53 || bs != 4096 || inodeSz != 128)
            throw new InvalidDataException($"Invalid ext2 superblock: magic=0x{magic:X4} bs={bs} inodeSz={inodeSz}");

        Double gib = (blocksCnt * (Double)bs) / (1024.0 * 1024.0 * 1024.0);
        UInt32 groups = (blocksCnt + blocksPerGrp - 1) / blocksPerGrp;
        Console.WriteLine($"WPO-EXT2-VERIFY: blocks={blocksCnt} ({gib:F2} GiB), groups={groups}, bs={bs}, inode_sz={inodeSz}");

        (UInt32 Size, UInt32[] Blocks) ReadInode(UInt32 ino)
        {
            UInt32 grp = (ino - 1) / inodesPerGrp;
            UInt32 idx = (ino - 1) % inodesPerGrp;
            Byte[] bg = new Byte[32];
            fs.Seek((bgdtBlk * bs) + (grp * 32L), SeekOrigin.Begin);
            fs.ReadExactly(bg);
            UInt32 itableBlk = BinaryPrimitives.ReadUInt32LittleEndian(bg.AsSpan(8, 4));

            Byte[] raw = new Byte[128];
            fs.Seek(((Int64)itableBlk * bs) + ((Int64)idx * inodeSz), SeekOrigin.Begin);
            fs.ReadExactly(raw);
            UInt32 sizeLo = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(4, 4));
            UInt32[] blocks = new UInt32[15];
            for (Int32 i = 0; i < 15; i++)
                blocks[i] = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(40 + (i * 4), 4));
            return (sizeLo, blocks);
        }

        UInt32 ReadU32At(Int64 offset)
        {
            Span<Byte> b4 = stackalloc Byte[4];
            fs.Seek(offset, SeekOrigin.Begin);
            fs.ReadExactly(b4);
            return BinaryPrimitives.ReadUInt32LittleEndian(b4);
        }

        Byte[] ReadFileData(UInt32 size, UInt32[] blocks)
        {
            Byte[] output = new Byte[size];
            Int32 ptrs = bs / 4;
            Int32 outOff = 0;
            Int32 rem = (Int32)size;
            Int32 blkIdx = 0;

            UInt32 GetBlock(Int32 n)
            {
                if (n < 12) return blocks[n];
                n -= 12;
                if (n < ptrs)
                {
                    if (blocks[12] == 0) return 0;
                    return ReadU32At(((Int64)blocks[12] * bs) + (n * 4L));
                }
                n -= ptrs;
                if (n < ptrs * ptrs)
                {
                    if (blocks[13] == 0) return 0;
                    UInt32 l1 = ReadU32At(((Int64)blocks[13] * bs) + ((n / ptrs) * 4L));
                    if (l1 == 0) return 0;
                    return ReadU32At(((Int64)l1 * bs) + ((n % ptrs) * 4L));
                }
                throw new NotSupportedException("Triple-indirect ext2 blocks not supported by WPO-Bootloader.");
            }

            while (rem > 0)
            {
                UInt32 b = GetBlock(blkIdx++);
                Int32 chunk = Math.Min(rem, bs);
                if (b != 0)
                {
                    fs.Seek((Int64)b * bs, SeekOrigin.Begin);
                    fs.ReadExactly(output.AsSpan(outOff, chunk));
                }
                outOff += chunk;
                rem -= chunk;
            }
            return output;
        }

        Byte[] Lookup(String relPath)
        {
            UInt32 ino = 2;
            foreach (String part in relPath.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                (UInt32 dirSz, UInt32[] dirBlks) = ReadInode(ino);
                Byte[] data = ReadFileData(dirSz, dirBlks);
                Int32 pos = 0;
                UInt32 found = 0;
                while (pos + 8 <= data.Length)
                {
                    UInt32 eIno = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos, 4));
                    UInt16 recLen = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(pos + 4, 2));
                    Byte nameLen = data[pos + 6];
                    if (recLen == 0) break;
                    String name = Encoding.UTF8.GetString(data, pos + 8, nameLen);
                    if (eIno != 0 && name == part)
                    {
                        found = eIno;
                        break;
                    }
                    pos += recLen;
                }
                if (found == 0) throw new FileNotFoundException($"ext2 readback missing {relPath} at '{part}'");
                ino = found;
            }

            (UInt32 fSz, UInt32[] fBlks) = ReadInode(ino);
            return ReadFileData(fSz, fBlks);
        }

        List<String> checkFiles = ["/extlinux/extlinux.conf", "/bootlogo.bmp", "/zImage"];
        foreach (String file in Directory.GetFiles(dataRoot))
        {
            String name = Path.GetFileName(file);
            if (name.EndsWith(".cpio.gz", StringComparison.Ordinal) || name.EndsWith(".dtb", StringComparison.Ordinal))
                checkFiles.Add("/" + name);
        }

        foreach (String rel in checkFiles)
        {
            String full = dataRoot + rel;
            if (!File.Exists(full)) continue;
            Byte[] got = Lookup(rel);
            Byte[] exp = File.ReadAllBytes(full);
            if (!got.AsSpan().SequenceEqual(exp))
                throw new InvalidDataException($"ext2 readback MISMATCH on {rel}: {got.Length} vs {exp.Length}");
            String sha = Convert.ToHexString(SHA256.HashData(got)).ToLowerInvariant()[..16];
            Console.WriteLine($"  OK {rel}: {got.Length} bytes, sha256={sha}...");
        }

        Console.WriteLine("WPO-BOOTLOADER EXT2 READBACK 100% VERIFIED!");
    }
}
