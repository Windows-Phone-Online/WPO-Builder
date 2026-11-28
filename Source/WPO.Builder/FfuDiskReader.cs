using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace WPO.Builder;

public sealed record GptPartition(String Name, Int64 FirstSector, Int64 LastSector, Int32 SectorSize)
{
    public Int64 OffsetBytes => checked(FirstSector * SectorSize);
    public Int64 LengthBytes => checked((LastSector - FirstSector + 1) * SectorSize);
}

/// <summary>
/// Cross-platform read-only Stream view of a Lumia v1 signed FFU image + GPT parser.
/// Enables mounting NTFS/FAT partitions directly from an FFU with zero temporary disk copies.
/// </summary>
public sealed class FfuDiskReader : Stream
{
    private readonly FileStream _source;
    private readonly Dictionary<Int64, Int64> _blocks = [];
    private readonly Int32 _blockSize;
    private Int64 _position;

    public Int32 SectorSize { get; }
    public String PlatformId { get; }
    public IReadOnlyList<GptPartition> Partitions { get; }
    public override Int64 Length { get; }
    public override Boolean CanRead => true;
    public override Boolean CanWrite => false;
    public override Boolean CanSeek => true;
    public override Int64 Position
    {
        get => _position;
        set => _position = value >= 0 ? value : throw new ArgumentOutOfRangeException(nameof(value));
    }

    public FfuDiskReader(String ffuPath)
    {
        _source = File.OpenRead(Path.GetFullPath(ffuPath));
        try
        {
            Byte[] secHdr = new Byte[32];
            _source.ReadExactly(secHdr);
            UInt32 secStruct = BinaryPrimitives.ReadUInt32LittleEndian(secHdr.AsSpan(0, 4));
            if (secStruct != 32U || !secHdr.AsSpan(4, 12).SequenceEqual("SignedImage "u8))
                throw new InvalidDataException("Expected a Lumia v1 signed FFU (SignedImage header).");

            Int32 chunkKb = BinaryPrimitives.ReadInt32LittleEndian(secHdr.AsSpan(16, 4));
            Int32 chunkBytes = checked(chunkKb * 1024);
            UInt32 catalogSize = BinaryPrimitives.ReadUInt32LittleEndian(secHdr.AsSpan(24, 4));
            UInt32 hashTableSize = BinaryPrimitives.ReadUInt32LittleEndian(secHdr.AsSpan(28, 4));
            Int64 secAligned = AlignUp(checked((Int64)secStruct + catalogSize + hashTableSize), chunkBytes);

            _source.Position = secAligned;
            Byte[] imgHdr = new Byte[24];
            _source.ReadExactly(imgHdr);
            UInt32 imgStruct = BinaryPrimitives.ReadUInt32LittleEndian(imgHdr.AsSpan(0, 4));
            if (imgStruct != 24U || !imgHdr.AsSpan(4, 12).SequenceEqual("ImageFlash  "u8))
                throw new InvalidDataException("Unsupported FFU ImageFlash header.");

            Int32 manifestLen = BinaryPrimitives.ReadInt32LittleEndian(imgHdr.AsSpan(16, 4));
            Byte[] manifestBytes = new Byte[manifestLen];
            _source.ReadExactly(manifestBytes);
            String manifest = Encoding.ASCII.GetString(manifestBytes);

            Match storeMatch = Regex.Match(manifest, @"(?im)^\[Store\][^\S\n]*$");
            if (!storeMatch.Success) throw new InvalidDataException("Missing [Store] section in FFU manifest.");
            String storeSection = manifest[(storeMatch.Index + storeMatch.Length)..].Split("\n[", 2)[0];
            SectorSize = checked((Int32)ParseSetting(storeSection, "SectorSize"));
            Length = checked(ParseSetting(storeSection, "MinSectorCount") * SectorSize);

            Int64 storeOffset = AlignUp(secAligned + imgStruct + manifestLen, chunkBytes);
            _source.Position = storeOffset;
            Byte[] storeHdr = new Byte[248];
            _source.ReadExactly(storeHdr);
            PlatformId = Encoding.ASCII.GetString(storeHdr, 12, 192).TrimEnd('\0', ' ');
            _blockSize = BinaryPrimitives.ReadInt32LittleEndian(storeHdr.AsSpan(204, 4));
            Int32 writeDescCount = BinaryPrimitives.ReadInt32LittleEndian(storeHdr.AsSpan(208, 4));
            Int32 writeDescLen = BinaryPrimitives.ReadInt32LittleEndian(storeHdr.AsSpan(212, 4));
            Int32 valDescLen = BinaryPrimitives.ReadInt32LittleEndian(storeHdr.AsSpan(220, 4));

            if (valDescLen > 0) _source.Seek(valDescLen, SeekOrigin.Current);
            ReadMappings(writeDescCount, writeDescLen);
            Partitions = ReadGptPartitions();
            _position = 0;
        }
        catch
        {
            _source.Dispose();
            throw;
        }
    }

    public Stream OpenPartition(String partitionName)
    {
        GptPartition? part = Partitions.FirstOrDefault(p => String.Equals(p.Name, partitionName, StringComparison.OrdinalIgnoreCase));
        if (part is null)
            throw new FileNotFoundException($"Partition '{partitionName}' not found in FFU GPT (available: {String.Join(", ", Partitions.Select(p => p.Name))}).");
        return new PartitionSubStream(this, part.OffsetBytes, part.LengthBytes);
    }

    private void ReadMappings(Int32 count, Int32 length)
    {
        Int64 end = checked(_source.Position + length);
        Int64 payload = AlignUp(end, _blockSize);
        Int64 diskBlocks = Length / _blockSize;
        using BinaryReader br = new(_source, Encoding.ASCII, leaveOpen: true);

        for (Int32 d = 0; d < count; d++)
        {
            Int32 locations = br.ReadInt32();
            Int32 span = br.ReadInt32();
            for (Int32 l = 0; l < locations; l++)
            {
                UInt32 method = br.ReadUInt32();
                UInt32 index = br.ReadUInt32();
                Int64 start = method switch
                {
                    0 => index,
                    2 when span == 1 => diskBlocks - 1 - index,
                    _ => throw new InvalidDataException($"Unsupported FFU disk addressing mode {method}.")
                };
                for (Int32 i = 0; i < span; i++)
                    _blocks[start + i] = payload + ((Int64)i * _blockSize);
            }
            payload += (Int64)span * _blockSize;
        }
    }

    private List<GptPartition> ReadGptPartitions()
    {
        Byte[] hdr = new Byte[SectorSize];
        Position = SectorSize;
        ReadExactly(hdr);
        if (!hdr.AsSpan(0, 8).SequenceEqual("EFI PART"u8))
            throw new InvalidDataException("Missing EFI PART primary GPT header in FFU.");

        Int64 entryLba = BinaryPrimitives.ReadInt64LittleEndian(hdr.AsSpan(72, 8));
        Int32 entryCount = BinaryPrimitives.ReadInt32LittleEndian(hdr.AsSpan(80, 4));
        Int32 entrySize = BinaryPrimitives.ReadInt32LittleEndian(hdr.AsSpan(84, 4));

        Byte[] entries = new Byte[checked(entryCount * entrySize)];
        Position = checked(entryLba * SectorSize);
        ReadExactly(entries);

        List<GptPartition> list = [];
        for (Int32 i = 0; i < entryCount; i++)
        {
            ReadOnlySpan<Byte> e = entries.AsSpan(i * entrySize, entrySize);
            Boolean allZero = true;
            for (Int32 j = 0; j < 16; j++) if (e[j] != 0) { allZero = false; break; }
            if (allZero) continue;

            Int64 firstLba = BinaryPrimitives.ReadInt64LittleEndian(e.Slice(32, 8));
            Int64 lastLba = BinaryPrimitives.ReadInt64LittleEndian(e.Slice(40, 8));
            String name = Encoding.Unicode.GetString(e.Slice(56, Math.Min(72, entrySize - 56))).TrimEnd('\0');
            if (!String.IsNullOrWhiteSpace(name))
                list.Add(new GptPartition(name, firstLba, lastLba, SectorSize));
        }
        return list;
    }

    private static Int64 ParseSetting(String text, String name)
    {
        Match m = Regex.Match(text, @"(?im)^[ \t]*" + Regex.Escape(name) + @"[ \t]*=[ \t]*(\d+)[^\S\n]*$");
        if (!m.Success) throw new InvalidDataException($"Missing FFU manifest setting '{name}'.");
        return Int64.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
    }

    private static Int64 AlignUp(Int64 val, Int32 unit) => checked((val + unit - 1) / unit * unit);

    public override Int32 Read(Span<Byte> buffer)
    {
        Int32 avail = (Int32)Math.Min(buffer.Length, Math.Max(0, Length - _position));
        Int32 done = 0;
        while (done < avail)
        {
            Int64 blk = Math.DivRem(_position, _blockSize, out Int64 off);
            Int32 take = Math.Min(avail - done, _blockSize - (Int32)off);
            Span<Byte> dst = buffer.Slice(done, take);
            if (_blocks.TryGetValue(blk, out Int64 payload))
            {
                _source.Position = payload + off;
                _source.ReadExactly(dst);
            }
            else
            {
                dst.Clear();
            }
            done += take;
            _position += take;
        }
        return done;
    }

    public override Int32 Read(Byte[] buffer, Int32 offset, Int32 count) => Read(buffer.AsSpan(offset, count));
    public override Int64 Seek(Int64 offset, SeekOrigin origin) => Position = origin switch
    {
        SeekOrigin.Begin => offset,
        SeekOrigin.Current => checked(_position + offset),
        SeekOrigin.End => checked(Length + offset),
        _ => throw new ArgumentOutOfRangeException(nameof(origin))
    };
    public override void Flush() { }
    public override void SetLength(Int64 value) => throw new NotSupportedException();
    public override void Write(Byte[] buffer, Int32 offset, Int32 count) => throw new NotSupportedException();
    protected override void Dispose(Boolean disposing)
    {
        if (disposing) _source.Dispose();
        base.Dispose(disposing);
    }
}

internal sealed class PartitionSubStream(Stream backing, Int64 offset, Int64 length) : Stream
{
    private Int64 _pos;
    public override Boolean CanRead => true;
    public override Boolean CanSeek => true;
    public override Boolean CanWrite => false;
    public override Int64 Length => length;
    public override Int64 Position
    {
        get => _pos;
        set => _pos = value >= 0 && value <= length ? value : throw new ArgumentOutOfRangeException(nameof(value));
    }

    public override Int32 Read(Byte[] buffer, Int32 off, Int32 count) => Read(buffer.AsSpan(off, count));
    public override Int32 Read(Span<Byte> buffer)
    {
        Int32 avail = (Int32)Math.Min(buffer.Length, Math.Max(0, length - _pos));
        if (avail <= 0) return 0;
        backing.Position = offset + _pos;
        Int32 read = backing.Read(buffer[..avail]);
        _pos += read;
        return read;
    }
    public override Int64 Seek(Int64 delta, SeekOrigin origin) => Position = origin switch
    {
        SeekOrigin.Begin => delta,
        SeekOrigin.Current => checked(_pos + delta),
        SeekOrigin.End => checked(length + delta),
        _ => throw new ArgumentOutOfRangeException(nameof(origin))
    };
    public override void Flush() { }
    public override void SetLength(Int64 value) => throw new NotSupportedException();
    public override void Write(Byte[] buffer, Int32 off, Int32 count) => throw new NotSupportedException();
}
