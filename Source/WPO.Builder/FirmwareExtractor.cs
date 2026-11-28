using System.Security.Cryptography;
using DiscUtils;
using DiscUtils.Fat;
using DiscUtils.Ntfs;

namespace WPO.Builder;

/// <summary>
/// Pure cross-platform .NET 11 firmware fetcher & stock FFU/partition blob extractor.
/// Downloads redistributable upstream linux-firmware with SHA-256 verification and extracts
/// Qualcomm PIL / Wi-Fi NV blobs directly from a user's stock Lumia FFU (Windows, Linux, macOS).
/// </summary>
public static class FirmwareExtractor
{
    private static readonly HttpClient Http = CreateHttpClient();

    private static HttpClient CreateHttpClient()
    {
        HttpClient c = new() { Timeout = TimeSpan.FromMinutes(5) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("WPO-Builder/1.0");
        return c;
    }

    public static async Task ExtractAsync(
        DeviceManifest manifest,
        String outFirmwareDir,
        String? ffuPath,
        String? preExtractedBlobsDir)
    {
        String outRoot = Path.GetFullPath(outFirmwareDir);
        Directory.CreateDirectory(outRoot);

        // 1. Download redistributable upstream firmware (e.g. Adreno a330_pfp.fw / a330_pm4.fw)
        foreach (UpstreamFirmwareItem item in manifest.Firmware.Upstream)
        {
            await EnsureUpstreamFileAsync(item, outRoot);
        }

        // 2. Import pre-extracted blobs if provided (e.g. from handset backup)
        if (!String.IsNullOrWhiteSpace(preExtractedBlobsDir))
        {
            String srcBlobs = Path.GetFullPath(preExtractedBlobsDir);
            if (!Directory.Exists(srcBlobs))
                throw new DirectoryNotFoundException($"Pre-extracted blobs directory not found: {srcBlobs}");
            CopyDirectorySkippingExistingUpstream(srcBlobs, outRoot, manifest.Firmware.Upstream);
            Console.WriteLine($"[firmware] Imported local blobs from {srcBlobs}");
        }

        // 3. Extract directly from stock Lumia FFU in pure C# (NTFS/FAT + Qualcomm PIL split)
        if (!String.IsNullOrWhiteSpace(ffuPath))
        {
            ExtractFromFfu(manifest, Path.GetFullPath(ffuPath), outRoot);
        }
    }

    private static async Task EnsureUpstreamFileAsync(UpstreamFirmwareItem item, String outRoot)
    {
        Boolean allValid = item.Dest.Length > 0 && item.Dest.All(rel =>
        {
            String p = Path.Combine(outRoot, rel.Replace('/', Path.DirectorySeparatorChar));
            return File.Exists(p) && String.Equals(Sha256File(p), item.Sha256, StringComparison.OrdinalIgnoreCase);
        });

        if (allValid)
        {
            Console.WriteLine($"[firmware] Verified cached upstream: {item.Dest[0]} ({item.Sha256[..12]}...)");
            return;
        }

        Console.WriteLine($"[firmware] Downloading {item.Url}...");
        Byte[] data = await Http.GetByteArrayAsync(item.Url);
        String actual = Convert.ToHexString(SHA256.HashData(data));
        if (!String.Equals(actual, item.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"SHA-256 mismatch for {item.Url}: expected {item.Sha256}, got {actual}");

        foreach (String rel in item.Dest)
        {
            String dst = Path.Combine(outRoot, rel.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            await File.WriteAllBytesAsync(dst, data);
            Console.WriteLine($"[firmware] Verified upstream -> {rel} ({data.Length} B, SHA256={actual[..12]}...)");
        }
    }

    private static void ExtractFromFfu(DeviceManifest manifest, String ffuPath, String outRoot)
    {
        Console.WriteLine($"[firmware] Opening stock FFU: {ffuPath}");
        using FfuDiskReader disk = new(ffuPath);
        Console.WriteLine($"[firmware] FFU platform={disk.PlatformId}, sectorSize={disk.SectorSize}, partitions={disk.Partitions.Count}");

        Dictionary<String, DiscFileSystem> mounted = new(StringComparer.OrdinalIgnoreCase);
        try
        {
            DiscFileSystem GetFs(String partitionName)
            {
                if (mounted.TryGetValue(partitionName, out DiscFileSystem? existing))
                    return existing;
                Stream partStream = disk.OpenPartition(partitionName);
                DiscFileSystem fs = OpenPartitionFs(partStream, partitionName);
                mounted[partitionName] = fs;
                return fs;
            }

            // Extract & PIL-split .mbn firmware files
            String tmpMbnDir = Path.Combine(Path.GetTempPath(), $"wpo-pil-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tmpMbnDir);
            try
            {
                foreach (FfuPilRule rule in manifest.Firmware.FfuPil)
                {
                    DiscFileSystem fs = GetFs(rule.Partition);
                    String? foundPath = FindFileCaseInsensitive(fs, rule.FileName);
                    if (foundPath is null)
                    {
                        if (rule.Optional)
                        {
                            Console.WriteLine($"[firmware] Optional {rule.FileName} not present in {rule.Partition}, skipping.");
                            continue;
                        }
                        throw new FileNotFoundException($"Required firmware '{rule.FileName}' not found in FFU partition '{rule.Partition}'.");
                    }

                    String tmpMbn = Path.Combine(tmpMbnDir, Path.GetFileName(foundPath));
                    using (Stream src = fs.OpenFile(foundPath, FileMode.Open, FileAccess.Read))
                    using (FileStream dst = File.Create(tmpMbn))
                        src.CopyTo(dst);

                    PilSplitReport report = QualcommPilSplitter.SplitMbn(tmpMbn, outRoot, rule.PilBase);
                    Console.WriteLine($"[firmware] Split {rule.Partition}:{foundPath} -> {rule.PilBase}.* ({report.GeneratedFiles.Length} files, {report.ProgramHeaderCount} PHDRs)");

                    if (!String.IsNullOrWhiteSpace(rule.AlsoCopyRawAs))
                    {
                        String rawDst = Path.Combine(outRoot, rule.AlsoCopyRawAs.Replace('/', Path.DirectorySeparatorChar));
                        Directory.CreateDirectory(Path.GetDirectoryName(rawDst)!);
                        File.Copy(tmpMbn, rawDst, overwrite: true);
                        Console.WriteLine($"[firmware] Copied raw -> {rule.AlsoCopyRawAs}");
                    }
                }

                // Extract raw non-PIL files (e.g. Wi-Fi NV calibration)
                foreach (FfuRawRule rule in manifest.Firmware.FfuRaw)
                {
                    DiscFileSystem? fs = null;
                    try
                    {
                        fs = GetFs(rule.Partition);
                    }
                    catch when (rule.Optional)
                    {
                        Console.WriteLine($"[firmware] Optional partition '{rule.Partition}' is unformatted/blank in FFU, skipping {rule.FileName}.");
                        continue;
                    }

                    String? foundPath = FindFileCaseInsensitive(fs, rule.FileName);
                    if (foundPath is null)
                    {
                        if (rule.Optional)
                        {
                            Console.WriteLine($"[firmware] Optional {rule.FileName} not present in {rule.Partition}, skipping.");
                            continue;
                        }
                        throw new FileNotFoundException($"Required file '{rule.FileName}' not found in FFU partition '{rule.Partition}'.");
                    }

                    String dstPath = Path.Combine(outRoot, rule.Dest.Replace('/', Path.DirectorySeparatorChar));
                    Directory.CreateDirectory(Path.GetDirectoryName(dstPath)!);
                    using (Stream src = fs.OpenFile(foundPath, FileMode.Open, FileAccess.Read))
                    using (FileStream dst = File.Create(dstPath))
                        src.CopyTo(dst);
                    Console.WriteLine($"[firmware] Extracted {rule.Partition}:{foundPath} -> {rule.Dest} ({new FileInfo(dstPath).Length} B)");
                }
            }
            finally
            {
                if (Directory.Exists(tmpMbnDir)) Directory.Delete(tmpMbnDir, recursive: true);
            }
        }
        finally
        {
            foreach (DiscFileSystem fs in mounted.Values) fs.Dispose();
        }
    }

    private static DiscFileSystem OpenPartitionFs(Stream stream, String name)
    {
        stream.Position = 0;
        if (NtfsFileSystem.Detect(stream))
        {
            stream.Position = 0;
            return new NtfsFileSystem(stream);
        }
        stream.Position = 0;
        if (FatFileSystem.Detect(stream))
        {
            stream.Position = 0;
            return new FatFileSystem(stream);
        }
        throw new InvalidDataException($"Partition '{name}' is neither NTFS nor FAT.");
    }

    private static String? FindFileCaseInsensitive(DiscFileSystem fs, String targetFileName)
    {
        Queue<String> dirs = new();
        dirs.Enqueue(String.Empty);
        while (dirs.Count > 0)
        {
            String cur = dirs.Dequeue();
            try
            {
                foreach (String file in fs.GetFiles(cur))
                {
                    String leaf = file.Split(['\\', '/']).Last();
                    if (String.Equals(leaf, targetFileName, StringComparison.OrdinalIgnoreCase))
                        return file;
                }
                foreach (String sub in fs.GetDirectories(cur))
                    dirs.Enqueue(sub);
            }
            catch
            {
                // Skip unreadable system metadata dirs ($Extend, etc.)
            }
        }
        return null;
    }

    private static void CopyDirectorySkippingExistingUpstream(String srcDir, String dstDir, UpstreamFirmwareItem[] upstream)
    {
        HashSet<String> protectedRel = new(
            upstream.SelectMany(u => u.Dest).Select(p => p.Replace('/', Path.DirectorySeparatorChar)),
            StringComparer.OrdinalIgnoreCase);

        foreach (String file in Directory.GetFiles(srcDir, "*", SearchOption.AllDirectories))
        {
            String rel = Path.GetRelativePath(srcDir, file);
            String dst = Path.Combine(dstDir, rel);
            if (protectedRel.Contains(rel) && File.Exists(dst))
                continue;
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            File.Copy(file, dst, overwrite: true);
        }
    }

    public static String Sha256File(String path)
    {
        using FileStream fs = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(fs));
    }
}
