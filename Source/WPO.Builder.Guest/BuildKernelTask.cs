using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace WPO.Builder.Guest;

public sealed record KernelDriverInjection(
    [property: JsonPropertyName("sourceFile")] String SourceFile,
    [property: JsonPropertyName("destPath")] String DestPath,
    [property: JsonPropertyName("kconfigFile")] String KconfigFile,
    [property: JsonPropertyName("kconfigSnippet")] String KconfigSnippet,
    [property: JsonPropertyName("makefilePath")] String MakefilePath,
    [property: JsonPropertyName("makefileLine")] String MakefileLine);

public sealed record KernelBuildManifest(
    [property: JsonPropertyName("kernelDirName")] String KernelDirName,
    [property: JsonPropertyName("defconfig")] String Defconfig,
    [property: JsonPropertyName("fragments")] String[] Fragments,
    [property: JsonPropertyName("dtsDestDir")] String DtsDestDir,
    [property: JsonPropertyName("dtsFiles")] String[] DtsFiles,
    [property: JsonPropertyName("dtsMakefileLine")] String DtsMakefileLine,
    [property: JsonPropertyName("dtsMakefileMarker")] String DtsMakefileMarker,
    [property: JsonPropertyName("dtbTargets")] String[] DtbTargets,
    [property: JsonPropertyName("requiredConfigs")] String[] RequiredConfigs,
    [property: JsonPropertyName("drivers")] KernelDriverInjection[] Drivers);

public sealed record KernelPatchOp(
    [property: JsonPropertyName("file")] String File,
    [property: JsonPropertyName("label")] String Label,
    [property: JsonPropertyName("old")] String Old,
    [property: JsonPropertyName("new")] String New,
    [property: JsonPropertyName("skipIfContains")] String? SkipIfContains = null,
    [property: JsonPropertyName("ifContains")] String? IfContains = null,
    [property: JsonPropertyName("altOld")] String? AltOld = null,
    [property: JsonPropertyName("altNew")] String? AltNew = null,
    [property: JsonPropertyName("requireUnique")] Boolean RequireUnique = true);

public sealed record KernelPatchSet(
    [property: JsonPropertyName("name")] String Name,
    [property: JsonPropertyName("ops")] KernelPatchOp[] Ops);

internal static class BuildKernelTask
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    public static void Run(GuestTaskSpec spec)
    {
        Console.WriteLine("=== [WPO-Builder PURE C# ARMv7 KERNEL BUILDER] ===");
        GuestProc.Run("apk", ["update"]);
        GuestProc.Run("apk", [
            "add", "--no-cache",
            "alpine-keys", "clang", "lld", "llvm", "make", "bison", "flex", "bc", "perl", "python3",
            "openssl-dev", "dtc", "xz", "tar", "bash", "findutils", "grep", "sed",
            "gawk", "coreutils", "musl-dev", "e2fsprogs"
        ]);

        // 1. Compile optional ARMv7 helper tools (wpo-init, wpo-audio, wpo-rmtfs)
        Console.WriteLine("=== [1/5] Pulling Alpine ARMv7 musl sysroot & compiling helper tools ===");
        const String sysroot = "/sysroot-armv7";
        if (Directory.Exists(sysroot)) Directory.Delete(sysroot, true);
        Directory.CreateDirectory(Path.Combine(sysroot, "etc", "apk"));
        File.Copy("/etc/apk/repositories", Path.Combine(sysroot, "etc", "apk", "repositories"), true);
        GuestProc.Run("apk", [
            "--arch", "armv7", "--root", sysroot,
            "--keys-dir", "/usr/share/apk/keys/armv7",
            "--initdb", "--no-scripts", "add",
            "musl-dev", "linux-headers", "compiler-rt"
        ]);

        Directory.CreateDirectory("/out");
        String rtA = GuestProc.FindFirstFile(sysroot, "libclang_rt.builtins*.a")
            ?? throw new FileNotFoundException("Missing ARMv7 libclang_rt.builtins*.a");

        CompileStaticTool(sysroot, rtA, "/work/src/wpo_init.c", "/out/wpo-init");
        if (File.Exists("/work/src/wpo_audio.c") && File.Exists("/work/src/minimp3.h"))
            CompileStaticTool(sysroot, rtA, "/work/src/wpo_audio.c", "/out/wpo-audio", extraLib: "-lm");
        CompileStaticTool(sysroot, rtA, "/work/src/wpo_rmtfs.c", "/out/wpo-rmtfs");
        Directory.Delete(sysroot, true);

        // 2. Load declarative kernel-build.json
        String manifestPath = "/work/src/kernel-build.json";
        if (!File.Exists(manifestPath))
            throw new FileNotFoundException($"Missing declarative {manifestPath}");
        KernelBuildManifest kbuild = JsonSerializer.Deserialize<KernelBuildManifest>(File.ReadAllText(manifestPath), JsonOpts)
            ?? throw new InvalidDataException($"Failed to parse {manifestPath}");

        String tarball = spec.KernelTarball
            ?? Directory.GetFiles("/work/src", "linux-*.tar.xz").Select(Path.GetFileName).FirstOrDefault()
            ?? throw new FileNotFoundException("Missing kernel tarball in /work/src");

        Console.WriteLine($"=== [2/5] Extracting vanilla kernel.org {tarball} ===");
        GuestProc.Run("tar", ["-xf", Path.Combine("/work/src", tarball), "-C", "/work"]);
        File.Delete(Path.Combine("/work/src", tarball));

        String kroot = Path.Combine("/work", kbuild.KernelDirName);
        if (!Directory.Exists(kroot))
            throw new DirectoryNotFoundException($"Extracted kernel directory missing: {kroot}");

        // 3. Apply all declarative *.patch.json files in sorted order (ZERO Python!)
        Console.WriteLine("=== [3/5] Applying declarative JSON kernel patches & injecting device drivers ===");
        foreach (String patchFile in Directory.GetFiles("/work/src", "*.patch.json").OrderBy(static f => f, StringComparer.Ordinal))
            ApplyPatchSet(kroot, patchFile);

        foreach (KernelDriverInjection drv in kbuild.Drivers)
        {
            String src = Path.Combine("/work/src", drv.SourceFile);
            String dst = Path.Combine(kroot, drv.DestPath);
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            File.Copy(src, dst, true);

            String kcPath = Path.Combine(kroot, drv.KconfigFile);
            String kcText = File.ReadAllText(kcPath);
            if (!kcText.Contains(drv.KconfigSnippet.Trim(), StringComparison.Ordinal))
                File.AppendAllText(kcPath, "\n" + drv.KconfigSnippet.Replace("\r\n", "\n") + "\n", GuestProc.Utf8NoBom);

            String mkPath = Path.Combine(kroot, drv.MakefilePath);
            String mkText = File.ReadAllText(mkPath);
            if (!mkText.Contains(drv.MakefileLine, StringComparison.Ordinal))
                File.AppendAllText(mkPath, drv.MakefileLine + "\n", GuestProc.Utf8NoBom);
        }

        foreach (String dts in kbuild.DtsFiles)
        {
            String src = Path.Combine("/work/src", dts);
            if (File.Exists(src))
                File.Copy(src, Path.Combine(kroot, kbuild.DtsDestDir, dts), true);
        }

        String dtsMkPath = Path.Combine(kroot, kbuild.DtsDestDir, "Makefile");
        String dtsMkText = File.ReadAllText(dtsMkPath);
        if (!dtsMkText.Contains(kbuild.DtsMakefileMarker, StringComparison.Ordinal))
            File.AppendAllText(dtsMkPath, "\n" + kbuild.DtsMakefileLine + "\n", GuestProc.Utf8NoBom);

        // 4. Configure kernel via pure C# Kconfig merger + olddefconfig
        Console.WriteLine($"=== [4/5] Configuring {kbuild.Defconfig} + fragments ===");
        GuestProc.Run("make", ["ARCH=arm", "LLVM=1", kbuild.Defconfig], workDir: kroot);
        MergeKconfigFragments(
            Path.Combine(kroot, ".config"),
            kbuild.Fragments.Select(f => Path.Combine("/work/src", f)).ToArray());
        GuestProc.Run("make", ["ARCH=arm", "LLVM=1", "olddefconfig"], workDir: kroot);

        HashSet<String> cfgLines = new(File.ReadAllLines(Path.Combine(kroot, ".config")), StringComparer.Ordinal);
        foreach (String req in kbuild.RequiredConfigs)
        {
            if (!cfgLines.Contains(req))
                throw new InvalidOperationException($"FATAL: Required kernel config option missing: {req}");
        }

        GuestProc.Run("make", ["ARCH=arm", "LLVM=1", "prepare"], workDir: kroot);

        // Prune unused architectures and drivers to preserve tmpfs headroom
        PruneUnusedSources(kroot);

        // 5. Compile zImage + modules + DTBs
        Console.WriteLine("=== [5/5] Compiling zImage + modules + DTBs ===");
        List<String> makeArgs = ["ARCH=arm", "LLVM=1", "-j6", "zImage", "modules"];
        makeArgs.AddRange(kbuild.DtbTargets);
        GuestProc.Run("make", makeArgs, workDir: kroot);

        File.Copy(Path.Combine(kroot, "arch/arm/boot/zImage"), "/out/zImage", true);
        List<String> tarEntries = ["zImage"];
        foreach (String dtbRel in kbuild.DtbTargets)
        {
            String dtbLeaf = Path.GetFileName(dtbRel);
            File.Copy(Path.Combine(kroot, "arch/arm/boot/dts", dtbRel), Path.Combine("/out", dtbLeaf), true);
            tarEntries.Add(dtbLeaf);
        }

        Directory.CreateDirectory("/out/modules");
        foreach (String ko in Directory.EnumerateFiles(kroot, "*.ko", SearchOption.AllDirectories))
        {
            String dst = Path.Combine("/out/modules", Path.GetFileName(ko));
            File.Copy(ko, dst, true);
            Console.WriteLine($"  Module: {Path.GetFileName(ko)} ({new FileInfo(dst).Length} B)");
        }

        File.Copy(Path.Combine(kroot, ".config"), "/out/kernel.config", true);
        String krel = GuestProc.Capture("make", ["ARCH=arm", "LLVM=1", "-s", "kernelrelease"], workDir: kroot).Trim();
        GuestProc.WriteLfFile("/out/kernel.release", krel + "\n");

        tarEntries.AddRange(["modules", "wpo-init", "wpo-rmtfs", "kernel.config", "kernel.release"]);
        GuestProc.Run("tar", ["-cf", "/dev/vdb", "-C", "/out", .. tarEntries]);
        GuestProc.Sync();
        Console.WriteLine($"=== [WPO-Builder KERNEL {krel}] SUCCESS ===");
    }

    private static void CompileStaticTool(String sysroot, String rtA, String src, String outBin, String? extraLib = null)
    {
        List<String> args =
        [
            "--target=armv7a-alpine-linux-musleabihf",
            $"--sysroot={sysroot}",
            "-I/work/src",
            "-fuse-ld=lld", "-static", "-O2", "-Wall", "-Wextra",
            "-nostartfiles", "-nodefaultlibs", $"-L{sysroot}/usr/lib",
            src, "-o", outBin,
            $"{sysroot}/usr/lib/crt1.o", $"{sysroot}/usr/lib/crti.o", "-lc"
        ];
        if (extraLib is not null) args.Add(extraLib);
        args.AddRange([rtA, $"{sysroot}/usr/lib/crtn.o"]);
        GuestProc.Run("clang", args);
        Console.WriteLine($"  Built {outBin} ({new FileInfo(outBin).Length} B)");
    }

    private static void ApplyPatchSet(String kroot, String patchJsonPath)
    {
        KernelPatchSet set = JsonSerializer.Deserialize<KernelPatchSet>(File.ReadAllText(patchJsonPath), JsonOpts)
            ?? throw new InvalidDataException($"Failed to parse patch set {patchJsonPath}");
        Console.WriteLine($"Applying patch set: {set.Name} ({set.Ops.Length} ops)");

        foreach (KernelPatchOp op in set.Ops)
        {
            String filePath = Path.Combine(kroot, op.File);
            String text = File.ReadAllText(filePath);

            if (!String.IsNullOrEmpty(op.SkipIfContains) && text.Contains(op.SkipIfContains, StringComparison.Ordinal))
            {
                Console.WriteLine($"  [skip] {op.File}: {op.Label}");
                continue;
            }

            if (!String.IsNullOrEmpty(op.IfContains) && !text.Contains(op.IfContains, StringComparison.Ordinal))
            {
                Console.WriteLine($"  [cond-skip] {op.File}: {op.Label}");
                continue;
            }

            String targetOld = op.Old;
            String targetNew = op.New;
            Int32 firstIdx = text.IndexOf(targetOld, StringComparison.Ordinal);
            if (firstIdx < 0 && !String.IsNullOrEmpty(op.AltOld) && op.AltNew is not null)
            {
                targetOld = op.AltOld;
                targetNew = op.AltNew;
                firstIdx = text.IndexOf(targetOld, StringComparison.Ordinal);
            }

            if (firstIdx < 0)
                throw new InvalidOperationException($"Missing patch anchor for '{op.Label}' in {op.File}");

            if (op.RequireUnique)
            {
                Int32 secondIdx = text.IndexOf(targetOld, firstIdx + 1, StringComparison.Ordinal);
                if (secondIdx >= 0)
                    throw new InvalidOperationException($"Ambiguous patch anchor for '{op.Label}' in {op.File}");
            }

            String updated = String.Concat(text.AsSpan(0, firstIdx), targetNew, text.AsSpan(firstIdx + targetOld.Length));
            File.WriteAllText(filePath, updated, GuestProc.Utf8NoBom);
            Console.WriteLine($"  Patched {op.File}: {op.Label}");
        }
    }

    private static void MergeKconfigFragments(String configPath, String[] fragmentPaths)
    {
        List<String> lines = [.. File.ReadAllLines(configPath)];
        foreach (String frag in fragmentPaths)
        {
            if (!File.Exists(frag)) throw new FileNotFoundException($"Missing Kconfig fragment: {frag}");
            foreach (String raw in File.ReadAllLines(frag))
            {
                String line = raw.Trim();
                if (String.IsNullOrEmpty(line)) continue;
                String? sym = ExtractConfigSymbol(line);
                if (sym is not null)
                {
                    lines.RemoveAll(l =>
                        l.StartsWith(sym + "=", StringComparison.Ordinal) ||
                        l.Equals($"# {sym} is not set", StringComparison.Ordinal));
                    lines.Add(line);
                }
            }
        }
        File.WriteAllLines(configPath, lines, GuestProc.Utf8NoBom);
    }

    private static String? ExtractConfigSymbol(String line)
    {
        if (line.StartsWith("CONFIG_", StringComparison.Ordinal))
        {
            Int32 eq = line.IndexOf('=');
            if (eq > 7) return line[..eq];
        }
        else if (line.StartsWith("# CONFIG_", StringComparison.Ordinal) && line.EndsWith(" is not set", StringComparison.Ordinal))
        {
            return line[2..(line.Length - " is not set".Length)];
        }
        return null;
    }

    private static void PruneUnusedSources(String kroot)
    {
        String archDir = Path.Combine(kroot, "arch");
        foreach (String dir in Directory.GetDirectories(archDir))
        {
            if (Path.GetFileName(dir) == "arm") continue;
            PruneTreeKeepBuildMeta(dir);
        }

        String[] pruneDirs =
        [
            "Documentation", "samples",
            "drivers/gpu/drm/amd", "drivers/gpu/drm/nouveau", "drivers/gpu/drm/i915", "drivers/gpu/drm/xe",
            "drivers/staging",
            "drivers/media/dvb-frontends", "drivers/media/pci", "drivers/media/radio", "drivers/media/tuners", "drivers/media/usb",
            "drivers/net/ethernet",
            "drivers/net/wireless/intel", "drivers/net/wireless/broadcom", "drivers/net/wireless/realtek",
            "drivers/net/wireless/mediatek", "drivers/net/wireless/marvell"
        ];
        foreach (String rel in pruneDirs)
        {
            String full = Path.Combine(kroot, rel);
            if (Directory.Exists(full)) PruneTreeKeepBuildMeta(full);
        }
    }

    private static void PruneTreeKeepBuildMeta(String rootDir)
    {
        foreach (String file in Directory.EnumerateFiles(rootDir, "*", SearchOption.AllDirectories))
        {
            String name = Path.GetFileName(file);
            if (name.StartsWith("Kconfig", StringComparison.Ordinal) ||
                name.StartsWith("Makefile", StringComparison.Ordinal) ||
                name.EndsWith(".tbl", StringComparison.Ordinal))
                continue;
            try { File.Delete(file); } catch { }
        }
    }
}
