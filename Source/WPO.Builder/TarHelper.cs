using System.Formats.Tar;
using System.Text;

namespace WPO.Builder;

/// <summary>
/// Pure .NET 11 cross-platform TAR archive helper (zero external tar.exe dependency).
/// Automatically normalizes LF line endings and sets 0755 Unix mode on shell scripts.
/// </summary>
public static class TarHelper
{
    public static void PackDirectory(
        String sourceDir,
        String destTarPath,
        String[]? includeRoots = null,
        String[]? excludeDirNames = null)
    {
        String fullRoot = Path.GetFullPath(sourceDir);
        HashSet<String> excluded = new(excludeDirNames ?? [".git", "bin", "obj", ".vs", "artifacts"], StringComparer.OrdinalIgnoreCase);

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(destTarPath))!);
        using FileStream fs = File.Create(destTarPath);
        using TarWriter writer = new(fs, TarEntryFormat.Ustar, leaveOpen: false);

        if (includeRoots is { Length: > 0 })
        {
            foreach (String rel in includeRoots)
            {
                String item = Path.Combine(fullRoot, rel);
                if (File.Exists(item))
                    WriteFileEntry(writer, item, rel.Replace('\\', '/'));
                else if (Directory.Exists(item))
                    WriteDirectoryRecursive(writer, fullRoot, item, excluded, prefixDotSlash: false);
                else
                    throw new FileNotFoundException($"TAR include path not found: {item}");
            }
        }
        else
        {
            WriteDirectoryRecursive(writer, fullRoot, fullRoot, excluded, prefixDotSlash: true);
        }
    }

    public static void ExtractTar(String tarPath, String destDir)
    {
        String fullDest = Path.GetFullPath(destDir);
        Directory.CreateDirectory(fullDest);
        using FileStream fs = File.OpenRead(tarPath);
        using TarReader reader = new(fs, leaveOpen: false);
        while (reader.GetNextEntry() is { } entry)
        {
            if (String.IsNullOrWhiteSpace(entry.Name)) continue;
            String cleanName = entry.Name.TrimStart('/', '.').TrimStart('/');
            if (String.IsNullOrEmpty(cleanName) || cleanName.Contains("..", StringComparison.Ordinal))
                continue;

            String targetPath = Path.GetFullPath(Path.Combine(fullDest, cleanName.Replace('/', Path.DirectorySeparatorChar)));
            if (!targetPath.StartsWith(fullDest, StringComparison.OrdinalIgnoreCase))
                continue;

            if (entry.EntryType == TarEntryType.Directory)
            {
                Directory.CreateDirectory(targetPath);
            }
            else if (entry.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
                entry.ExtractToFile(targetPath, overwrite: true);
            }
        }
    }

    private static void WriteDirectoryRecursive(TarWriter writer, String rootDir, String currentDir, HashSet<String> excluded, Boolean prefixDotSlash)
    {
        String relDir = Path.GetRelativePath(rootDir, currentDir).Replace('\\', '/');
        if (relDir != ".")
        {
            String entryName = (prefixDotSlash ? "./" + relDir : relDir).TrimEnd('/') + "/";
            UstarTarEntry dirEntry = new(TarEntryType.Directory, entryName)
            {
                Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                       UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                       UnixFileMode.OtherRead | UnixFileMode.OtherExecute
            };
            writer.WriteEntry(dirEntry);
        }

        foreach (String file in Directory.GetFiles(currentDir).OrderBy(static f => f, StringComparer.Ordinal))
        {
            String rel = Path.GetRelativePath(rootDir, file).Replace('\\', '/');
            WriteFileEntry(writer, file, prefixDotSlash ? "./" + rel : rel);
        }

        foreach (String sub in Directory.GetDirectories(currentDir).OrderBy(static d => d, StringComparer.Ordinal))
        {
            if (excluded.Contains(Path.GetFileName(sub))) continue;
            WriteDirectoryRecursive(writer, rootDir, sub, excluded, prefixDotSlash);
        }
    }

    private static void WriteFileEntry(TarWriter writer, String filePath, String entryName)
    {
        Boolean isTextScript = entryName.EndsWith(".sh", StringComparison.OrdinalIgnoreCase);
        Boolean isExecBin = entryName.EndsWith("wpo-dsi-guard", StringComparison.OrdinalIgnoreCase) ||
                            entryName.EndsWith("wpo-guest", StringComparison.OrdinalIgnoreCase);

        if (isTextScript)
        {
            String text = File.ReadAllText(filePath).Replace("\r\n", "\n");
            Byte[] bytes = new UTF8Encoding(false).GetBytes(text);
            using MemoryStream ms = new(bytes);
            UstarTarEntry entry = new(TarEntryType.RegularFile, entryName)
            {
                DataStream = ms,
                Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                       UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                       UnixFileMode.OtherRead | UnixFileMode.OtherExecute
            };
            writer.WriteEntry(entry);
            return;
        }

        using FileStream fs = File.OpenRead(filePath);
        UstarTarEntry fileEntry = new(TarEntryType.RegularFile, entryName)
        {
            DataStream = fs,
            Mode = isExecBin
                ? (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                   UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                   UnixFileMode.OtherRead | UnixFileMode.OtherExecute)
                : (UnixFileMode.UserRead | UnixFileMode.UserWrite |
                   UnixFileMode.GroupRead | UnixFileMode.OtherRead)
        };
        writer.WriteEntry(fileEntry);
    }
}
