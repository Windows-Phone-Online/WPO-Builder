using System.Buffers.Binary;
using System.Security.Cryptography;

namespace WPO.Builder;

public sealed record PilSplitFileRecord(String FileName, String Path, Int64 Bytes, String Sha256);

public sealed record PilSplitReport(
    String SourcePath,
    String SourceSha256,
    String BaseName,
    UInt16 ProgramHeaderCount,
    PilSplitFileRecord[] GeneratedFiles);

public static class QualcommPilSplitter
{
    public static readonly (String WindowsMbnBase, String LinuxPilBase)[] Msm8974FirmwareMap =
    [
        ("qcadsp8974", "adsp"),
        ("qcwcnss8974", "wcnss"),
        ("qcvss8974", "venus"),
        ("qcdsp1v28974", "mba"),
        ("qcdsp28974", "modem")
    ];

    public static PilSplitReport SplitMbn(String mbnPath, String outputDirectory, String baseName)
    {
        if (String.IsNullOrWhiteSpace(baseName))
            throw new ArgumentException("Expected a non-empty PIL firmware base name.", nameof(baseName));

        String fullMbn = Path.GetFullPath(mbnPath);
        Byte[] data = File.ReadAllBytes(fullMbn);
        if (data.Length < 52 || !data.AsSpan(0, 4).SequenceEqual("\u007fELF"u8))
            throw new InvalidDataException($"{Path.GetFileName(fullMbn)} is not an ELF Qualcomm PIL image.");

        Byte elfClass = data[4];
        if (elfClass != 1)
            throw new InvalidDataException($"Unsupported ELF class {elfClass} in {Path.GetFileName(fullMbn)} (expected ELF32).");

        UInt32 ePhOff = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(0x1C));
        UInt16 ePhEntSize = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(0x2A));
        UInt16 ePhNum = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(0x2C));
        if (ePhNum == 0 || ePhEntSize < 32 || (UInt64)ePhOff + ((UInt64)ePhNum * ePhEntSize) > (UInt64)data.Length)
            throw new InvalidDataException($"Invalid program header table in {Path.GetFileName(fullMbn)}.");

        String outDir = Path.GetFullPath(outputDirectory);
        Directory.CreateDirectory(outDir);

        List<PilSplitFileRecord> generated = new List<PilSplitFileRecord>();
        if (ePhNum == 1)
        {
            ReadOnlySpan<Byte> ph0 = data.AsSpan(checked((Int32)ePhOff), ePhEntSize);
            UInt32 segOff = BinaryPrimitives.ReadUInt32LittleEndian(ph0[4..]);
            UInt32 segFileSz = BinaryPrimitives.ReadUInt32LittleEndian(ph0[16..]);
            if ((UInt64)segOff + segFileSz > (UInt64)data.Length)
                throw new InvalidDataException("PIL single segment exceeds file bounds.");
            Byte[] segBytes = data.AsSpan(checked((Int32)segOff), checked((Int32)segFileSz)).ToArray();
            String b00Path = Path.Combine(outDir, $"{baseName}.b00");
            File.WriteAllBytes(b00Path, segBytes);
            generated.Add(new PilSplitFileRecord($"{baseName}.b00", b00Path, segBytes.Length, Convert.ToHexString(SHA256.HashData(segBytes))));
        }
        else
        {
            Byte[][] parts = new Byte[ePhNum][];
            for (Int32 index = 0; index < ePhNum; index++)
            {
                ReadOnlySpan<Byte> ph = data.AsSpan(checked((Int32)ePhOff + (index * ePhEntSize)), ePhEntSize);
                UInt32 segOff = BinaryPrimitives.ReadUInt32LittleEndian(ph[4..]);
                UInt32 segFileSz = BinaryPrimitives.ReadUInt32LittleEndian(ph[16..]);
                if (segFileSz > 0U && (UInt64)segOff + segFileSz > (UInt64)data.Length)
                    throw new InvalidDataException($"PIL segment {index} exceeds file bounds.");
                parts[index] = segFileSz > 0U
                    ? data.AsSpan(checked((Int32)segOff), checked((Int32)segFileSz)).ToArray()
                    : [];
            }

            Byte[] mdtBytes = new Byte[parts[0].Length + parts[1].Length];
            parts[0].CopyTo(mdtBytes, 0);
            parts[1].CopyTo(mdtBytes.AsSpan(parts[0].Length));
            String mdtPath = Path.Combine(outDir, $"{baseName}.mdt");
            File.WriteAllBytes(mdtPath, mdtBytes);
            generated.Add(new PilSplitFileRecord($"{baseName}.mdt", mdtPath, mdtBytes.Length, Convert.ToHexString(SHA256.HashData(mdtBytes))));

            for (Int32 index = 0; index < ePhNum; index++)
            {
                String segName = $"{baseName}.b{index:D2}";
                String segPath = Path.Combine(outDir, segName);
                File.WriteAllBytes(segPath, parts[index]);
                generated.Add(new PilSplitFileRecord(segName, segPath, parts[index].Length, Convert.ToHexString(SHA256.HashData(parts[index]))));
            }
        }

        return new PilSplitReport(
            fullMbn,
            Convert.ToHexString(SHA256.HashData(data)),
            baseName,
            ePhNum,
            generated.ToArray());
    }
}
