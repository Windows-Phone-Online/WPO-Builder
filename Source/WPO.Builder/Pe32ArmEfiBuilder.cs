using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace WPO.Builder;

public sealed record Pe32ArmEfiReport(
    String InputElfPath,
    String OutputEfiPath,
    UInt32 ImageBase,
    UInt32 EntryRva,
    UInt16 Subsystem,
    Int32 SectionCount,
    Int32 RelocationCount,
    UInt32 SizeOfImage,
    UInt32 CheckSum,
    Int64 OutputBytes,
    String OutputSha256);

/// <summary>
/// Converts a position-independent ARMv7 Thumb-2 ELF32 binary (linked with -pie) into a
/// spec-compliant PE32 ARMNT (Machine 0x01C4) UEFI / Windows Boot Application (.efi) image
/// with exact IMAGE_REL_BASED_HIGHLOW base relocations and Windows PE checksum.
/// </summary>
public static class Pe32ArmEfiBuilder
{
    private const UInt16 ImageFileMachineArmNt = 0x01C4;
    private const UInt16 ImageCharacteristics = 0x0122; // EXECUTABLE_IMAGE | LARGE_ADDRESS_AWARE | 32BIT_MACHINE
    private const UInt16 Pe32Magic = 0x010B;
    private const UInt16 SubsystemEfiApplication = 10;
    private const UInt16 SubsystemWindowsBootApplication = 16;
    private const UInt32 SectionAlignment = 0x1000U;
    private const UInt32 FileAlignment = 0x0200U;
    private const UInt32 HeadersSize = 0x0400U;
    private const UInt32 DefaultImageBase = 0x00400000U;

    private const UInt32 PtLoad = 1U;
    private const UInt32 ShtRel = 9U;
    private const UInt32 RArmRelative = 23U;
    private const UInt32 RArmAbs32 = 2U;

    public static Pe32ArmEfiReport BuildFromElf(
        String elfPath,
        String outputEfiPath,
        Boolean windowsBootApplication = true)
    {
        if (String.IsNullOrWhiteSpace(elfPath))
            throw new ArgumentException("ELF path is required.", nameof(elfPath));
        if (String.IsNullOrWhiteSpace(outputEfiPath))
            throw new ArgumentException("Output EFI path is required.", nameof(outputEfiPath));

        Byte[] elf = File.ReadAllBytes(Path.GetFullPath(elfPath));
        Byte[] pe = ConvertElfToPe32(
            elf,
            windowsBootApplication ? SubsystemWindowsBootApplication : SubsystemEfiApplication,
            out UInt32 imageBase,
            out UInt32 entryRva,
            out Int32 sectionCount,
            out Int32 relocCount,
            out UInt32 sizeOfImage,
            out UInt32 checksum);

        String fullOut = Path.GetFullPath(outputEfiPath);
        String? dir = Path.GetDirectoryName(fullOut);
        if (!String.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        File.WriteAllBytes(fullOut, pe);

        String sha256 = Convert.ToHexString(SHA256.HashData(pe));
        return new Pe32ArmEfiReport(
            Path.GetFullPath(elfPath),
            fullOut,
            imageBase,
            entryRva,
            windowsBootApplication ? SubsystemWindowsBootApplication : SubsystemEfiApplication,
            sectionCount,
            relocCount,
            sizeOfImage,
            checksum,
            pe.LongLength,
            sha256);
    }

    public static Byte[] ConvertElfToPe32(
        Byte[] elf,
        UInt16 subsystem,
        out UInt32 imageBase,
        out UInt32 entryRva,
        out Int32 sectionCount,
        out Int32 relocCount,
        out UInt32 sizeOfImage,
        out UInt32 checksum)
    {
        if (elf.Length < 52 || elf[0] != 0x7F || elf[1] != (Byte)'E' || elf[2] != (Byte)'L' || elf[3] != (Byte)'F')
            throw new InvalidDataException("Input is not a valid ELF file.");
        if (elf[4] != 1 || elf[5] != 1)
            throw new InvalidDataException("Input must be a 32-bit little-endian ELF.");
        UInt16 eMachine = BinaryPrimitives.ReadUInt16LittleEndian(elf.AsSpan(18, 2));
        if (eMachine != 40)
            throw new InvalidDataException($"Expected ARM ELF (e_machine=40), found {eMachine}.");

        UInt32 eEntry = BinaryPrimitives.ReadUInt32LittleEndian(elf.AsSpan(24, 4));
        UInt32 ePhOff = BinaryPrimitives.ReadUInt32LittleEndian(elf.AsSpan(28, 4));
        UInt32 eShOff = BinaryPrimitives.ReadUInt32LittleEndian(elf.AsSpan(32, 4));
        UInt16 ePhEntSize = BinaryPrimitives.ReadUInt16LittleEndian(elf.AsSpan(42, 2));
        UInt16 ePhNum = BinaryPrimitives.ReadUInt16LittleEndian(elf.AsSpan(44, 2));
        UInt16 eShEntSize = BinaryPrimitives.ReadUInt16LittleEndian(elf.AsSpan(46, 2));
        UInt16 eShNum = BinaryPrimitives.ReadUInt16LittleEndian(elf.AsSpan(48, 2));

        List<(UInt32 VAddr, UInt32 Offset, UInt32 FileSz, UInt32 MemSz, UInt32 Flags)> loads = [];
        for (Int32 i = 0; i < ePhNum; i++)
        {
            Int32 o = checked((Int32)(ePhOff + (UInt32)(i * ePhEntSize)));
            UInt32 pType = BinaryPrimitives.ReadUInt32LittleEndian(elf.AsSpan(o, 4));
            if (pType != PtLoad)
                continue;
            UInt32 pOffset = BinaryPrimitives.ReadUInt32LittleEndian(elf.AsSpan(o + 4, 4));
            UInt32 pVaddr = BinaryPrimitives.ReadUInt32LittleEndian(elf.AsSpan(o + 8, 4));
            UInt32 pFileSz = BinaryPrimitives.ReadUInt32LittleEndian(elf.AsSpan(o + 16, 4));
            UInt32 pMemSz = BinaryPrimitives.ReadUInt32LittleEndian(elf.AsSpan(o + 20, 4));
            UInt32 pFlags = BinaryPrimitives.ReadUInt32LittleEndian(elf.AsSpan(o + 24, 4));
            if (pMemSz == 0U)
                continue;
            loads.Add((pVaddr, pOffset, pFileSz, pMemSz, pFlags));
        }

        if (loads.Count == 0)
            throw new InvalidDataException("ELF contains no PT_LOAD segments.");

        loads.Sort((a, b) => a.VAddr.CompareTo(b.VAddr));

        // Base address must be 64 KiB aligned and strictly below the first segment (RVA >= 0x1000).
        UInt32 minVaddr = loads[0].VAddr;
        imageBase = minVaddr >= DefaultImageBase + SectionAlignment
            ? DefaultImageBase
            : (minVaddr & 0xFFFF0000U);
        if (minVaddr < imageBase + SectionAlignment)
            throw new InvalidDataException($"First PT_LOAD VAddr 0x{minVaddr:X8} must be >= ImageBase + 0x1000 (0x{imageBase + SectionAlignment:X8}).");

        if (eEntry < imageBase + SectionAlignment)
            throw new InvalidDataException($"ELF entry point 0x{eEntry:X8} is below ImageBase + 0x1000.");
        entryRva = eEntry - imageBase;

        // Collect all 32-bit pointer relocations (R_ARM_RELATIVE and R_ARM_ABS32) from SHT_REL sections.
        SortedSet<UInt32> relocRvas = [];
        for (Int32 i = 0; i < eShNum; i++)
        {
            Int32 o = checked((Int32)(eShOff + (UInt32)(i * eShEntSize)));
            UInt32 shType = BinaryPrimitives.ReadUInt32LittleEndian(elf.AsSpan(o + 4, 4));
            if (shType != ShtRel)
                continue;
            UInt32 shOff = BinaryPrimitives.ReadUInt32LittleEndian(elf.AsSpan(o + 16, 4));
            UInt32 shSize = BinaryPrimitives.ReadUInt32LittleEndian(elf.AsSpan(o + 20, 4));
            for (UInt32 p = 0U; p + 8U <= shSize; p += 8U)
            {
                UInt32 rOff = BinaryPrimitives.ReadUInt32LittleEndian(elf.AsSpan(checked((Int32)(shOff + p)), 4));
                UInt32 rInfo = BinaryPrimitives.ReadUInt32LittleEndian(elf.AsSpan(checked((Int32)(shOff + p + 4U)), 4));
                UInt32 rType = rInfo & 0xFFU;
                if (rType == RArmRelative || rType == RArmAbs32)
                {
                    if (rOff < imageBase + SectionAlignment)
                        throw new InvalidDataException($"Relocation address 0x{rOff:X8} is below ImageBase + 0x1000.");
                    relocRvas.Add(rOff - imageBase);
                }
                else if (rType != 0U)
                {
                    throw new InvalidDataException($"Unsupported ARM ELF relocation type {rType} at 0x{rOff:X8}.");
                }
            }
        }

        // Flatten all PT_LOAD segments into one contiguous RWX image payload (or split .text/.data).
        // Keeping separate .text (RX) and .data (RW) sections matches BootShim.efi cleanly!
        List<PeSectionSpec> sections = [];
        UInt32 nextRva = SectionAlignment;

        for (Int32 i = 0; i < loads.Count; i++)
        {
            (UInt32 vaddr, UInt32 offset, UInt32 fileSz, UInt32 memSz, UInt32 flags) = loads[i];
            UInt32 rva = vaddr - imageBase;
            if ((rva & (SectionAlignment - 1U)) != 0U)
                throw new InvalidDataException($"PT_LOAD[{i}] RVA 0x{rva:X8} is not 4 KiB aligned.");
            if (rva < nextRva)
                throw new InvalidDataException($"PT_LOAD[{i}] overlaps previous segment at RVA 0x{rva:X8}.");

            Byte[] rawBytes = new Byte[AlignUp(fileSz, FileAlignment)];
            if (fileSz > 0U)
                Buffer.BlockCopy(elf, checked((Int32)offset), rawBytes, 0, checked((Int32)fileSz));

            Boolean isExec = (flags & 1U) != 0U;
            Boolean isWrite = (flags & 2U) != 0U;
            String secName = isExec ? ".text" : (isWrite ? ".data" : ".rdata");
            if (sections.Exists(s => s.Name == secName))
                secName = $".seg{i}";

            UInt32 peFlags = 0x40000000U; // IMAGE_SCN_MEM_READ
            if (isExec) peFlags |= 0x20000020U; // IMAGE_SCN_CNT_CODE | IMAGE_SCN_MEM_EXECUTE
            else peFlags |= 0x00000040U; // IMAGE_SCN_CNT_INITIALIZED_DATA
            if (isWrite) peFlags |= 0x80000000U; // IMAGE_SCN_MEM_WRITE

            sections.Add(new PeSectionSpec(secName, rva, memSz, rawBytes, peFlags));
            nextRva = AlignUp(rva + memSz, SectionAlignment);
        }

        // Build .reloc section (always present, even if minimal dummy block when relocRvas is empty).
        Byte[] relocPayload = BuildBaseRelocTable(relocRvas);
        Byte[] relocRaw = new Byte[AlignUp((UInt32)relocPayload.Length, FileAlignment)];
        Buffer.BlockCopy(relocPayload, 0, relocRaw, 0, relocPayload.Length);
        UInt32 relocRva = nextRva;
        sections.Add(new PeSectionSpec(
            ".reloc",
            relocRva,
            (UInt32)relocPayload.Length,
            relocRaw,
            0x42000040U)); // INITIALIZED_DATA | MEM_DISCARDABLE | MEM_READ

        sizeOfImage = AlignUp(relocRva + (UInt32)relocPayload.Length, SectionAlignment);
        sectionCount = sections.Count;
        relocCount = relocRvas.Count;

        // Compute file offsets for all sections.
        UInt32 fileCursor = HeadersSize;
        UInt32[] secRawOffs = new UInt32[sections.Count];
        UInt32 sizeOfCode = 0U;
        UInt32 sizeOfInitData = 0U;
        UInt32 baseOfCode = sections[0].Rva;
        UInt32 baseOfData = sections[0].Rva;
        Boolean sawData = false;

        for (Int32 i = 0; i < sections.Count; i++)
        {
            secRawOffs[i] = fileCursor;
            fileCursor += (UInt32)sections[i].RawData.Length;
            if ((sections[i].Characteristics & 0x20U) != 0U)
                sizeOfCode += (UInt32)sections[i].RawData.Length;
            else
            {
                sizeOfInitData += (UInt32)sections[i].RawData.Length;
                if (!sawData)
                {
                    baseOfData = sections[i].Rva;
                    sawData = true;
                }
            }
        }

        Byte[] pe = new Byte[fileCursor];

        // 1. Minimal DOS Header (0x00..0x3F) + e_lfanew = 0x80
        pe[0] = (Byte)'M';
        pe[1] = (Byte)'Z';
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(0x02, 2), 0x0090);
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(0x04, 2), 0x0003);
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(0x08, 2), 0x0004);
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(0x18, 2), 0x0040);
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(0x3C, 4), 0x00000080U);

        // 2. PE Signature + COFF File Header (0x80..0x97)
        Int32 peOff = 0x80;
        pe[peOff + 0] = (Byte)'P';
        pe[peOff + 1] = (Byte)'E';
        pe[peOff + 2] = 0;
        pe[peOff + 3] = 0;
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(peOff + 4, 2), ImageFileMachineArmNt);
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(peOff + 6, 2), checked((UInt16)sections.Count));
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(peOff + 8, 4), 0x691D0000U); // Deterministic timestamp
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(peOff + 20, 2), 224);       // SizeOfOptionalHeader (PE32)
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(peOff + 22, 2), ImageCharacteristics);

        // 3. PE32 Optional Header (0x98..0x177)
        Int32 opt = peOff + 24;
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(opt + 0, 2), Pe32Magic);
        pe[opt + 2] = 14; // MajorLinkerVersion
        pe[opt + 3] = 0;  // MinorLinkerVersion
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(opt + 4, 4), sizeOfCode);
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(opt + 8, 4), sizeOfInitData);
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(opt + 16, 4), entryRva);
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(opt + 20, 4), baseOfCode);
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(opt + 24, 4), baseOfData);
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(opt + 28, 4), imageBase);
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(opt + 32, 4), SectionAlignment);
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(opt + 36, 4), FileAlignment);
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(opt + 40, 2), 6);   // MajorOperatingSystemVersion
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(opt + 42, 2), 3);   // MinorOperatingSystemVersion
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(opt + 44, 2), 1);   // MajorImageVersion
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(opt + 48, 2), 6);   // MajorSubsystemVersion
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(opt + 50, 2), 3);   // MinorSubsystemVersion
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(opt + 56, 4), sizeOfImage);
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(opt + 60, 4), HeadersSize);
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(opt + 68, 2), subsystem);
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(opt + 70, 2), 0);   // DllCharacteristics
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(opt + 72, 4), 0x00100000U); // SizeOfStackReserve
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(opt + 76, 4), 0x00004000U); // SizeOfStackCommit
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(opt + 80, 4), 0x00100000U); // SizeOfHeapReserve
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(opt + 84, 4), 0x00001000U); // SizeOfHeapCommit
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(opt + 92, 4), 16U);         // NumberOfRvaAndSizes

        // DataDirectory[5] = Base Relocation Table
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(opt + 96 + (5 * 8), 4), relocRva);
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(opt + 96 + (5 * 8) + 4, 4), (UInt32)relocPayload.Length);

        // 4. Section Headers (0x178..) + Section Payloads
        Int32 secTable = opt + 224;
        if (secTable + (sections.Count * 40) > HeadersSize)
            throw new InvalidDataException("Too many ELF sections to fit in 0x400-byte PE header.");

        for (Int32 i = 0; i < sections.Count; i++)
        {
            PeSectionSpec s = sections[i];
            Int32 sh = secTable + (i * 40);
            Byte[] nameBytes = Encoding.ASCII.GetBytes(s.Name);
            Buffer.BlockCopy(nameBytes, 0, pe, sh, Math.Min(8, nameBytes.Length));
            BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(sh + 8, 4), s.VirtualSize);
            BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(sh + 12, 4), s.Rva);
            BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(sh + 16, 4), (UInt32)s.RawData.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(sh + 20, 4), secRawOffs[i]);
            BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(sh + 36, 4), s.Characteristics);

            Buffer.BlockCopy(s.RawData, 0, pe, checked((Int32)secRawOffs[i]), s.RawData.Length);
        }

        // 5. Compute and write Windows PE32 CheckSum at opt + 64
        checksum = ComputePeChecksum(pe, opt + 64);
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(opt + 64, 4), checksum);
        return pe;
    }

    public static UInt32 ComputePeChecksum(Byte[] pe, Int32 checksumFieldOffset)
    {
        UInt64 sum = 0UL;
        Int32 length = pe.Length;
        for (Int32 i = 0; i < length; i += 2)
        {
            if (i == checksumFieldOffset || i == checksumFieldOffset + 2)
                continue;
            UInt16 word = (i + 1 < length)
                ? (UInt16)(pe[i] | (pe[i + 1] << 8))
                : pe[i];
            sum += word;
            sum = (sum & 0xFFFFUL) + (sum >> 16);
        }
        sum = (sum & 0xFFFFUL) + (sum >> 16);
        return unchecked((UInt32)sum + (UInt32)length);
    }

    private static Byte[] BuildBaseRelocTable(SortedSet<UInt32> rvas)
    {
        using MemoryStream ms = new();
        if (rvas.Count == 0)
        {
            // Minimal valid 12-byte base relocation block (1 IMAGE_REL_BASED_ABSOLUTE padding entry).
            WriteU32(ms, SectionAlignment);
            WriteU32(ms, 12U);
            WriteU16(ms, 0);
            WriteU16(ms, 0);
            return ms.ToArray();
        }

        SortedDictionary<UInt32, List<UInt16>> byPage = [];
        foreach (UInt32 rva in rvas)
        {
            UInt32 page = rva & 0xFFFFF000U;
            UInt16 entry = (UInt16)((3U << 12) | (rva & 0x0FFFU)); // IMAGE_REL_BASED_HIGHLOW (3)
            if (!byPage.TryGetValue(page, out List<UInt16>? list))
            {
                list = [];
                byPage[page] = list;
            }
            list.Add(entry);
        }

        foreach (KeyValuePair<UInt32, List<UInt16>> kvp in byPage)
        {
            List<UInt16> entries = kvp.Value;
            if ((entries.Count & 1) != 0)
                entries.Add(0); // Pad block to 4-byte boundary with IMAGE_REL_BASED_ABSOLUTE (0).

            UInt32 blockSize = checked((UInt32)(8 + (entries.Count * 2)));
            WriteU32(ms, kvp.Key);
            WriteU32(ms, blockSize);
            foreach (UInt16 e in entries)
                WriteU16(ms, e);
        }

        return ms.ToArray();
    }

    private static UInt32 AlignUp(UInt32 value, UInt32 alignment) =>
        (value + alignment - 1U) & ~(alignment - 1U);

    private static void WriteU32(MemoryStream ms, UInt32 value)
    {
        Span<Byte> buf = stackalloc Byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(buf, value);
        ms.Write(buf);
    }

    private static void WriteU16(MemoryStream ms, UInt16 value)
    {
        Span<Byte> buf = stackalloc Byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(buf, value);
        ms.Write(buf);
    }

    private sealed record PeSectionSpec(
        String Name,
        UInt32 Rva,
        UInt32 VirtualSize,
        Byte[] RawData,
        UInt32 Characteristics);
}
