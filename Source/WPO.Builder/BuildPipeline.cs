using System.Text;
using System.Text.Json;

namespace WPO.Builder;

public sealed record BuildOptions(
    String DeviceDir,
    String? Variant,
    String Tag,
    String? FfuPath,
    String? BlobsDir,
    String? OsRepoOverride,
    String? OsSquashfsPath,
    String? WpeSquashfsPath,
    String? KernelDirOverride,
    String? InitramfsPathOverride,
    String? BootloaderEfiOverride,
    String? FirmwareDirOverride,
    Boolean ForceRemote);

public static class BuildPipeline
{
    public static String FindBuilderRoot()
    {
        String? cur = AppContext.BaseDirectory;
        for (Int32 i = 0; i < 8 && cur is not null; i++)
        {
            if (File.Exists(Path.Combine(cur, "Source", "WPO.Builder.Guest", "WPO.Builder.Guest.csproj")))
                return cur;
            cur = Path.GetDirectoryName(cur);
        }

        String? cwd = Environment.CurrentDirectory;
        for (Int32 i = 0; i < 6 && cwd is not null; i++)
        {
            if (File.Exists(Path.Combine(cwd, "Source", "WPO.Builder.Guest", "WPO.Builder.Guest.csproj")))
                return cwd;
            String sib = Path.Combine(cwd, "WPO-Builder");
            if (File.Exists(Path.Combine(sib, "Source", "WPO.Builder.Guest", "WPO.Builder.Guest.csproj")))
                return sib;
            cwd = Path.GetDirectoryName(cwd);
        }

        throw new DirectoryNotFoundException("Could not locate WPO-Builder/Source/WPO.Builder.Guest/WPO.Builder.Guest.csproj.");
    }

    private static void StageGuestRunner(String builderRoot, String stageDir, String rootfsTarGz, String rid, Object taskSpec)
    {
        String guestBin = GuestBinaryPublisher.EnsureGuestBinary(builderRoot, rid);
        File.Copy(rootfsTarGz, Path.Combine(stageDir, "guest-rootfs.tar.gz"), true);
        File.Copy(guestBin, Path.Combine(stageDir, "wpo-guest"), true);
        String json = JsonSerializer.Serialize(taskSpec, DeviceManifest.JsonOptions);
        File.WriteAllText(Path.Combine(stageDir, "guest-task.json"), json + "\n", new UTF8Encoding(false));
    }

    public static async Task<String> RunExtractFirmwareAsync(BuildOptions opt)
    {
        DeviceManifest manifest = DeviceManifest.Load(opt.DeviceDir);
        String outDir = opt.FirmwareDirOverride ?? Path.Combine(Path.GetFullPath(opt.DeviceDir), "artifacts", $"firmware-{opt.Tag}");
        await FirmwareExtractor.ExtractAsync(manifest, outDir, opt.FfuPath, opt.BlobsDir);
        return outDir;
    }

    public static String RunBuildBootloader(BuildOptions opt)
    {
        DeviceManifest manifest = DeviceManifest.Load(opt.DeviceDir);
        String variantId = opt.Variant ?? manifest.DefaultVariant;
        VariantManifest? variant = VariantManifest.TryLoad(opt.DeviceDir, variantId);

        String bootRepo = RepoResolver.ResolveRepo(opt.DeviceDir, manifest.Repositories["bootloader"], forceRemote: opt.ForceRemote);
        String toolsRoot = RepoResolver.FindToolsRoot(opt.DeviceDir);
        String gcc = RepoResolver.FindToolExecutable(toolsRoot, "arm-none-eabi-gcc/bin/arm-none-eabi-gcc", "arm-none-eabi-gcc");
        String readelf = RepoResolver.FindToolExecutable(toolsRoot, "arm-none-eabi-gcc/bin/arm-none-eabi-readelf", "arm-none-eabi-readelf");

        String boardHeaderRel = variant?.BoardHeader ?? manifest.Bootloader.BoardHeader;
        String boardHeaderFull = Path.Combine(Path.GetFullPath(opt.DeviceDir), boardHeaderRel.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(boardHeaderFull))
            throw new FileNotFoundException($"Missing board header: {boardHeaderFull}");

        String boardIncDir = Path.GetDirectoryName(boardHeaderFull)!;
        String boardLeaf = Path.GetFileName(boardHeaderFull);
        String srcC = Path.Combine(bootRepo, "Core", "wpo_bootloader.c");
        String ldScript = Path.Combine(bootRepo, "wpo_bootloader.ld");

        String outDir = Path.Combine(Path.GetFullPath(opt.DeviceDir), "artifacts", $"bootloader-{opt.Tag}");
        Directory.CreateDirectory(outDir);
        String elfPath = Path.Combine(outDir, $"WPO-Bootloader-{manifest.Bootloader.Version}-{variantId}.elf");
        String efiPath = Path.Combine(outDir, $"WPO-Bootloader-{manifest.Bootloader.Version}.efi");

        List<String> gccArgs =
        [
            "-mcpu=cortex-a7", "-mthumb", "-fPIE", "-fno-builtin", "-ffreestanding",
            "-fno-stack-protector", "-fno-asynchronous-unwind-tables", "-O2",
            "-Wall", "-Wextra", "-Werror",
            "-DWPO_WINDOWS_BOOT_APP=1",
            $"-I{Path.Combine(bootRepo, "Core")}",
            $"-I{boardIncDir}",
            $"-DWPO_BOARD_HEADER=\"{boardLeaf}\""
        ];
        if (!String.IsNullOrWhiteSpace(manifest.Bootloader.BoardDefine))
            gccArgs.Add($"-D{manifest.Bootloader.BoardDefine}");
        gccArgs.AddRange(["-nostdlib", "-Wl,-pie", $"-Wl,-T,{ldScript}", "-Wl,--gc-sections", "-o", elfPath, srcC, "-lgcc"]);

        Console.WriteLine($"[bootloader] Compiling {srcC} with board header {boardLeaf}...");
        RepoResolver.RunProcess(gcc, gccArgs);

        String relocs = RepoResolver.RunProcess(readelf, ["-r", elfPath], captureOutput: true);
        if (!relocs.Contains("There are no relocations in this file", StringComparison.Ordinal))
            throw new InvalidDataException($"Non-zero ELF relocations detected in {elfPath}:\n{relocs}");

        Pe32ArmEfiReport report = Pe32ArmEfiBuilder.BuildFromElf(elfPath, efiPath);
        Console.WriteLine($"[bootloader] Built {efiPath} ({report.OutputBytes} B, SHA256={report.OutputSha256})");
        return efiPath;
    }

    public static String RunBuildInitramfs(BuildOptions opt)
    {
        DeviceManifest manifest = DeviceManifest.Load(opt.DeviceDir);
        String linuxCoreRepo = RepoResolver.ResolveRepo(opt.DeviceDir, manifest.Repositories["linuxCore"], forceRemote: opt.ForceRemote);
        String toolsRoot = RepoResolver.FindToolsRoot(opt.DeviceDir);
        String builderRoot = FindBuilderRoot();
        String alpine = Path.Combine(toolsRoot, "builder-vm", "alpine-minirootfs-3.21.10-x86_64.tar.gz");
        if (!File.Exists(alpine)) throw new FileNotFoundException($"Missing Alpine minirootfs: {alpine}");

        String workDir = Path.Combine(Path.GetFullPath(opt.DeviceDir), "artifacts", $"initramfs-{opt.Tag}");
        String stageDir = Path.Combine(workDir, "stage");
        String outDir = Path.Combine(workDir, "out");
        if (Directory.Exists(stageDir)) Directory.Delete(stageDir, true);
        Directory.CreateDirectory(stageDir);
        Directory.CreateDirectory(outDir);

        StageGuestRunner(builderRoot, stageDir, alpine, "linux-musl-x64", new { task = "initramfs" });
        foreach (String f in Directory.GetFiles(Path.Combine(linuxCoreRepo, "Initramfs")))
            File.Copy(f, Path.Combine(stageDir, Path.GetFileName(f)), true);

        String inTar = Path.Combine(workDir, "in-initramfs.tar");
        String outTar = Path.Combine(workDir, "out-initramfs.tar");
        String logFile = Path.Combine(workDir, "build-initramfs.log");

        TarHelper.PackDirectory(stageDir, inTar);
        VmRunner.RunQemuBuild(toolsRoot, inTar, outTar, 32L * 1024 * 1024, logFile, 2048, 4, useExt4Initrd: false);
        TarHelper.ExtractTar(outTar, outDir);
        File.Delete(inTar);
        File.Delete(outTar);
        Directory.Delete(stageDir, true);

        String built = Path.Combine(outDir, "initramfs-wpo.cpio.gz");
        String target = Path.Combine(outDir, manifest.Kernel.InitramfsName);
        if (!String.Equals(built, target, StringComparison.OrdinalIgnoreCase))
            File.Copy(built, target, true);

        Console.WriteLine($"[initramfs] Built {target} ({new FileInfo(target).Length} B, SHA256={FirmwareExtractor.Sha256File(target)})");
        return target;
    }

    public static async Task<String> RunBuildKernelAsync(BuildOptions opt)
    {
        DeviceManifest manifest = DeviceManifest.Load(opt.DeviceDir);
        String linuxCoreRepo = RepoResolver.ResolveRepo(opt.DeviceDir, manifest.Repositories["linuxCore"], forceRemote: opt.ForceRemote);
        String toolsRoot = RepoResolver.FindToolsRoot(opt.DeviceDir);
        String builderRoot = FindBuilderRoot();
        String alpine = Path.Combine(toolsRoot, "builder-vm", "alpine-minirootfs-3.21.10-x86_64.tar.gz");

        String tarballName = Path.GetFileName(new Uri(manifest.Kernel.TarballUrl).AbsolutePath);
        String kernelTar = Path.Combine(toolsRoot, "kernel-src", tarballName);
        await RepoResolver.EnsureDownloadedFileAsync(manifest.Kernel.TarballUrl, kernelTar, manifest.Kernel.TarballSha256);

        String devRoot = Path.GetFullPath(opt.DeviceDir);
        String workDir = Path.Combine(devRoot, "artifacts", $"kernel-{opt.Tag}");
        String stageDir = Path.Combine(workDir, "stage");
        String outDir = Path.Combine(workDir, "out");
        if (Directory.Exists(stageDir)) Directory.Delete(stageDir, true);
        Directory.CreateDirectory(stageDir);
        Directory.CreateDirectory(outDir);

        StageGuestRunner(builderRoot, stageDir, alpine, "linux-musl-x64", new
        {
            task = "kernel",
            kernelTarball = tarballName,
            kernelVersion = manifest.Kernel.Version
        });

        File.Copy(kernelTar, Path.Combine(stageDir, tarballName), true);

        String buildManifestRel = manifest.Kernel.BuildManifest ?? "Kernel/Build/kernel-build.json";
        String buildManifestSrc = Path.Combine(devRoot, buildManifestRel.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(buildManifestSrc))
            throw new FileNotFoundException($"Missing declarative kernel build manifest: {buildManifestSrc}");
        File.Copy(buildManifestSrc, Path.Combine(stageDir, "kernel-build.json"), true);

        File.Copy(Path.Combine(linuxCoreRepo, "Kernel", "wpo_common.fragment"), Path.Combine(stageDir, "wpo_common.fragment"), true);
        foreach (String f in Directory.GetFiles(Path.Combine(linuxCoreRepo, "Initramfs")))
            File.Copy(f, Path.Combine(stageDir, Path.GetFileName(f)), true);

        File.Copy(Path.Combine(devRoot, manifest.Kernel.Fragment.Replace('/', Path.DirectorySeparatorChar)),
            Path.Combine(stageDir, Path.GetFileName(manifest.Kernel.Fragment)), true);

        CopyFlatIfExists(Path.Combine(devRoot, "Kernel", "DeviceTree"), "*.dts", stageDir);
        CopyFlatIfExists(Path.Combine(devRoot, "Kernel", "DeviceTree"), "*.dtsi", stageDir);
        CopyFlatIfExists(Path.Combine(devRoot, "Kernel", "Drivers"), "*.c", stageDir);
        CopyFlatIfExists(Path.Combine(devRoot, "Kernel", "Drivers"), "*.h", stageDir);
        CopyFlatIfExists(Path.Combine(devRoot, "Kernel", "Patches"), "*.patch.json", stageDir);

        String inTar = Path.Combine(workDir, "in-kernel.tar");
        String outTar = Path.Combine(workDir, "out-kernel.tar");
        String logFile = Path.Combine(workDir, "build-kernel.log");

        TarHelper.PackDirectory(stageDir, inTar);
        VmRunner.RunQemuBuild(toolsRoot, inTar, outTar, 64L * 1024 * 1024, logFile, 4096, 6, useExt4Initrd: false);
        TarHelper.ExtractTar(outTar, outDir);
        File.Delete(inTar);
        File.Delete(outTar);
        Directory.Delete(stageDir, true);

        String zImg = Path.Combine(outDir, "zImage");
        Console.WriteLine($"[kernel] Built {zImg} ({new FileInfo(zImg).Length} B, SHA256={FirmwareExtractor.Sha256File(zImg)})");
        return outDir;
    }

    public static String RunBuildOs(String osRepoDir, String tag, String toolsRoot, Boolean forceRemote = false)
    {
        String lumosRoot = Path.GetFullPath(osRepoDir);
        String builderRoot = FindBuilderRoot();
        String voidRootfs = Path.Combine(toolsRoot, "builder-vm", "void-glibc-rootfs-x86_64.tar.gz");
        String brTarget = Path.Combine(toolsRoot, "builder-vm", "wpo-br-target-v11.tar.zst");
        if (!File.Exists(brTarget))
            brTarget = Path.Combine(lumosRoot, "Build", "wpo-br-target-v11.tar.zst");
        if (!File.Exists(voidRootfs)) throw new FileNotFoundException($"Missing Void glibc x86_64 builder rootfs: {voidRootfs}");
        if (!File.Exists(brTarget)) throw new FileNotFoundException($"Missing Buildroot ARMv7 target tarball: {brTarget}");

        String workDir = Path.Combine(lumosRoot, "artifacts", $"armv7-build-{tag}");
        String stageDir = Path.Combine(workDir, "stage");
        String srcStageDir = Path.Combine(workDir, "src-stage");
        String outDir = Path.Combine(workDir, "out");
        if (Directory.Exists(stageDir)) Directory.Delete(stageDir, true);
        if (Directory.Exists(srcStageDir)) Directory.Delete(srcStageDir, true);
        Directory.CreateDirectory(stageDir);
        Directory.CreateDirectory(outDir);

        // 1. Compose LUMOS + LUMOS.Sdk + all external LUMOS-App-* repos from apps.json into a clean VM source tree
        LumosAppComposer.PrepareVmSourceDirectory(lumosRoot, srcStageDir, forceRemote);
        TarHelper.PackDirectory(srcStageDir, Path.Combine(stageDir, "wpo-os-source.tar"));
        Directory.Delete(srcStageDir, true);
        TarHelper.PackDirectory(
            Path.Combine(lumosRoot, "Assets", "lumos-assets"),
            Path.Combine(stageDir, "lumos-assets.tar"));

        StageGuestRunner(builderRoot, stageDir, voidRootfs, "linux-x64", new { task = "os" });
        File.Copy(brTarget, Path.Combine(stageDir, "wpo-br-target-v11.tar.zst"), true);

        String inTar = Path.Combine(workDir, "in-lumos.tar");
        String outTar = Path.Combine(workDir, "out-lumos.tar");
        String logFile = Path.Combine(workDir, "build-lumos.log");

        TarHelper.PackDirectory(stageDir, inTar);
        VmRunner.RunQemuBuild(toolsRoot, inTar, outTar, 671_088_640L, logFile, 4096, 4, useExt4Initrd: true, attachSwap: true);
        TarHelper.ExtractTar(outTar, outDir);
        File.Delete(inTar);
        File.Delete(outTar);
        Directory.Delete(stageDir, true);

        String sq = Path.Combine(outDir, "wpo-os.squashfs");
        Console.WriteLine($"[os] Built {sq} ({new FileInfo(sq).Length} B, SHA256={FirmwareExtractor.Sha256File(sq)})");
        return sq;
    }

    public static String RunBuildWpe(String osRepoDir, String tag, String toolsRoot)
    {
        String lumosRoot = Path.GetFullPath(osRepoDir);
        String builderRoot = FindBuilderRoot();
        String alpine = Path.Combine(toolsRoot, "builder-vm", "alpine-minirootfs-3.21.10-x86_64.tar.gz");
        String wpeDir = Path.Combine(lumosRoot, "Build", "wpe");

        String workDir = Path.Combine(lumosRoot, "artifacts", $"wpe-build-{tag}");
        String stageDir = Path.Combine(workDir, "stage");
        String outDir = Path.Combine(workDir, "out");
        if (Directory.Exists(stageDir)) Directory.Delete(stageDir, true);
        Directory.CreateDirectory(stageDir);
        Directory.CreateDirectory(outDir);

        StageGuestRunner(builderRoot, stageDir, alpine, "linux-musl-x64", new { task = "wpe" });
        File.Copy(Path.Combine(wpeDir, "wpo-wpe-bridge.c"), Path.Combine(stageDir, "wpo-wpe-bridge.c"), true);

        String inTar = Path.Combine(workDir, "in-wpe.tar");
        String outTar = Path.Combine(workDir, "out-wpe.tar");
        String logFile = Path.Combine(workDir, "build-wpe.log");

        TarHelper.PackDirectory(stageDir, inTar);
        VmRunner.RunQemuBuild(toolsRoot, inTar, outTar, 268_435_456L, logFile, 4096, 4, useExt4Initrd: true, attachSwap: true);
        TarHelper.ExtractTar(outTar, outDir);
        File.Delete(inTar);
        File.Delete(outTar);
        Directory.Delete(stageDir, true);

        String sq = Path.Combine(outDir, "wpo-wpe.squashfs");
        Console.WriteLine($"[wpe] Built {sq} ({new FileInfo(sq).Length} B, SHA256={FirmwareExtractor.Sha256File(sq)})");
        return sq;
    }

    public static String RunPackImage(
        BuildOptions opt,
        String kernelOutDir,
        String initramfsPath,
        String firmwareDir,
        String osSquashfsPath,
        String? wpeSquashfsPath,
        String? bootloaderEfiPath)
    {
        DeviceManifest manifest = DeviceManifest.Load(opt.DeviceDir);
        String variantId = opt.Variant ?? manifest.DefaultVariant;
        VariantManifest? variant = VariantManifest.TryLoad(opt.DeviceDir, variantId);
        String devRoot = Path.GetFullPath(opt.DeviceDir);
        String toolsRoot = RepoResolver.FindToolsRoot(opt.DeviceDir);
        String builderRoot = FindBuilderRoot();
        String alpine = Path.Combine(toolsRoot, "builder-vm", "alpine-minirootfs-3.21.10-x86_64.tar.gz");

        String workDir = Path.Combine(devRoot, "artifacts", $"image-{variantId}-{opt.Tag}");
        String dataRoot = Path.Combine(workDir, "data-root");
        String packStage = Path.Combine(workDir, "pack-stage");
        if (Directory.Exists(workDir)) Directory.Delete(workDir, true);
        Directory.CreateDirectory(dataRoot);
        Directory.CreateDirectory(packStage);

        // 1. Validate & stage bootlogo.bmp
        String logoSrc = Path.Combine(devRoot, manifest.Image.BootLogo.Replace('/', Path.DirectorySeparatorChar));
        FileInfo logoInfo = new(logoSrc);
        if (!logoInfo.Exists) throw new FileNotFoundException($"Missing bootlogo: {logoSrc}");
        if (manifest.Image.BootLogoExpectedBytes > 0 && logoInfo.Length != manifest.Image.BootLogoExpectedBytes)
            throw new InvalidDataException($"bootlogo.bmp must be {manifest.Image.BootLogoExpectedBytes} bytes (BI_RLE8), got {logoInfo.Length}.");
        File.Copy(logoSrc, Path.Combine(dataRoot, "bootlogo.bmp"), true);

        // 2. Stage extlinux/extlinux.conf & wpo-boot.cfg
        Directory.CreateDirectory(Path.Combine(dataRoot, "extlinux"));
        File.Copy(Path.Combine(devRoot, manifest.Image.ExtlinuxConf.Replace('/', Path.DirectorySeparatorChar)),
            Path.Combine(dataRoot, "extlinux", "extlinux.conf"), true);
        File.Copy(Path.Combine(devRoot, manifest.Image.BootCfg.Replace('/', Path.DirectorySeparatorChar)),
            Path.Combine(dataRoot, "wpo-boot.cfg"), true);

        // 3. Stage device hooks (wpo-device-init.sh, wpo-audio-hal.cfg, wpo-dsi-guard, etc.)
        if (!String.IsNullOrWhiteSpace(manifest.Image.DeviceInitHook))
            File.Copy(Path.Combine(devRoot, manifest.Image.DeviceInitHook.Replace('/', Path.DirectorySeparatorChar)),
                Path.Combine(dataRoot, "wpo-device-init.sh"), true);
        if (!String.IsNullOrWhiteSpace(manifest.Image.AudioHalConfig))
            File.Copy(Path.Combine(devRoot, manifest.Image.AudioHalConfig.Replace('/', Path.DirectorySeparatorChar)),
                Path.Combine(dataRoot, "wpo-audio-hal.cfg"), true);
        if (!String.IsNullOrWhiteSpace(manifest.Image.OemCustomization))
        {
            Directory.CreateDirectory(Path.Combine(dataRoot, "lumos"));
            File.Copy(Path.Combine(devRoot, manifest.Image.OemCustomization.Replace('/', Path.DirectorySeparatorChar)),
                Path.Combine(dataRoot, "lumos", "oem_customization.json"), true);
        }
        if (manifest.Image.ExtraRootFiles is not null)
        {
            foreach (String rel in manifest.Image.ExtraRootFiles)
            {
                String src = Path.Combine(devRoot, rel.Replace('/', Path.DirectorySeparatorChar));
                File.Copy(src, Path.Combine(dataRoot, Path.GetFileName(src)), true);
            }
        }

        // 4. Stage kernel + DTB + modules
        String dtbName = variant?.DtbName ?? manifest.Kernel.DtbName;
        File.Copy(Path.Combine(kernelOutDir, "zImage"), Path.Combine(dataRoot, "zImage"), true);
        File.Copy(Path.Combine(kernelOutDir, dtbName), Path.Combine(dataRoot, dtbName), true);
        String modsSrc = Path.Combine(kernelOutDir, "modules");
        if (Directory.Exists(modsSrc))
            CopyDirectoryRecursive(modsSrc, Path.Combine(dataRoot, "modules"));

        // 5. Stage initramfs, bootloader backup copy, firmware, OS & WPE squashfs
        File.Copy(initramfsPath, Path.Combine(dataRoot, manifest.Kernel.InitramfsName), true);
        if (!String.IsNullOrWhiteSpace(bootloaderEfiPath) && File.Exists(bootloaderEfiPath))
            File.Copy(bootloaderEfiPath, Path.Combine(dataRoot, Path.GetFileName(bootloaderEfiPath)), true);
        if (Directory.Exists(firmwareDir))
            CopyDirectoryRecursive(firmwareDir, Path.Combine(dataRoot, "firmware"));

        File.Copy(osSquashfsPath, Path.Combine(dataRoot, "wpo-os.squashfs"), true);
        if (!String.IsNullOrWhiteSpace(wpeSquashfsPath) && File.Exists(wpeSquashfsPath))
            File.Copy(wpeSquashfsPath, Path.Combine(dataRoot, "wpo-wpe.squashfs"), true);

        // 6. Pack data-root.tar and run pure C# PackExt2Task inside cross-platform builder VM
        TarHelper.PackDirectory(dataRoot, Path.Combine(packStage, "data-root.tar"));
        Int64 verifyBytes = variant?.VerifyExpandBytes ?? manifest.Image.VerifyExpandBytes;
        StageGuestRunner(builderRoot, packStage, alpine, "linux-musl-x64", new
        {
            task = "pack-ext2",
            verifyExpandBytes = verifyBytes
        });

        String inPack = Path.Combine(workDir, "in-pack.tar");
        String outExt2 = Path.Combine(workDir, $"wpo-{manifest.Id}-{variantId}-{opt.Tag}-data.ext2");
        String logFile = Path.Combine(workDir, "pack-ext2.log");
        Int64 sizeBytes = checked((Int64)manifest.Image.SizeMiB * 1024L * 1024L);

        TarHelper.PackDirectory(packStage, inPack);
        VmRunner.RunQemuBuild(toolsRoot, inPack, outExt2, sizeBytes, logFile, 2048, 4, useExt4Initrd: false);
        File.Delete(inPack);
        Directory.Delete(packStage, true);
        Directory.Delete(dataRoot, true);

        Console.WriteLine($"[image] Packed verified {manifest.Image.SizeMiB} MiB ext2: {outExt2}");
        Console.WriteLine($"[image] SHA-256 = {FirmwareExtractor.Sha256File(outExt2)}");
        return outExt2;
    }

    private static void CopyFlatIfExists(String dir, String pattern, String destDir)
    {
        if (!Directory.Exists(dir)) return;
        foreach (String f in Directory.GetFiles(dir, pattern))
            File.Copy(f, Path.Combine(destDir, Path.GetFileName(f)), true);
    }

    private static void CopyDirectoryRecursive(String src, String dst)
    {
        Directory.CreateDirectory(dst);
        foreach (String file in Directory.GetFiles(src, "*", SearchOption.AllDirectories))
        {
            String rel = Path.GetRelativePath(src, file);
            String target = Path.Combine(dst, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, true);
        }
    }
}
