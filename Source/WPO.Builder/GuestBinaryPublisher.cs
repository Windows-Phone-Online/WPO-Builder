namespace WPO.Builder;

/// <summary>
/// Compiles and caches the pure .NET 11 WPO.Builder.Guest single-file Linux x64 binary
/// for Alpine (linux-musl-x64) and Void glibc (linux-x64) builder VMs.
/// </summary>
public static class GuestBinaryPublisher
{
    public static String EnsureGuestBinary(String builderRoot, String rid)
    {
        String projDir = Path.Combine(builderRoot, "Source", "WPO.Builder.Guest");
        String projFile = Path.Combine(projDir, "WPO.Builder.Guest.csproj");
        if (!File.Exists(projFile))
            throw new FileNotFoundException($"Missing guest builder project: {projFile}");

        String outDir = Path.Combine(builderRoot, "artifacts", "guest-bin", rid);
        String outBin = Path.Combine(outDir, "wpo-guest");

        DateTime latestSrc = Directory.EnumerateFiles(projDir, "*", SearchOption.TopDirectoryOnly)
            .Where(static f => f.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            .Select(File.GetLastWriteTimeUtc)
            .DefaultIfEmpty(DateTime.MinValue)
            .Max();

        if (File.Exists(outBin) && File.GetLastWriteTimeUtc(outBin) >= latestSrc)
            return outBin;

        Directory.CreateDirectory(outDir);
        Console.WriteLine($"[guest] Publishing pure C# WPO.Builder.Guest ({rid})...");
        RepoResolver.RunProcess("dotnet", [
            "publish", projFile,
            "-c", "Release",
            "-r", rid,
            "--self-contained", "true",
            "-p:PublishSingleFile=true",
            "-p:IncludeNativeLibrariesForSelfExtract=true",
            "-p:EnableCompressionInSingleFile=true",
            "-p:InvariantGlobalization=true",
            "-p:DebugType=none",
            "-p:DebugSymbols=false",
            "-o", outDir
        ]);

        if (!File.Exists(outBin))
            throw new FileNotFoundException($"Expected published guest binary not found: {outBin}");

        Console.WriteLine($"[guest] Ready: {outBin} ({new FileInfo(outBin).Length / (1024 * 1024):F1} MiB)");
        return outBin;
    }
}
