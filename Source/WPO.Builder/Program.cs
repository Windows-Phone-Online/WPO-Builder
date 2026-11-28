namespace WPO.Builder;

public static class Program
{
    public static async Task<Int32> Main(String[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            PrintUsage();
            return 0;
        }

        String command = args[0].ToLowerInvariant();
        Dictionary<String, String> opts = ParseArgs(args[1..]);

        String deviceDir = opts.GetValueOrDefault("device", Environment.CurrentDirectory);
        String? variant = opts.GetValueOrDefault("variant");
        String tag = opts.GetValueOrDefault("tag", "local");
        String? ffu = opts.GetValueOrDefault("ffu");
        String? blobs = opts.GetValueOrDefault("blobs");
        String? osRepo = opts.GetValueOrDefault("os-repo");
        String? osSq = opts.GetValueOrDefault("os-squashfs");
        String? wpeSq = opts.GetValueOrDefault("wpe-squashfs");
        String? kernelDir = opts.GetValueOrDefault("kernel-dir");
        String? initramfs = opts.GetValueOrDefault("initramfs");
        String? bootloaderEfi = opts.GetValueOrDefault("bootloader-efi");
        String? firmwareDir = opts.GetValueOrDefault("firmware-dir");
        Boolean forceRemote = opts.ContainsKey("force-remote");
        Boolean skipKernel = opts.ContainsKey("skip-kernel");
        Boolean skipWpe = opts.ContainsKey("skip-wpe");

        BuildOptions buildOpt = new(
            deviceDir, variant, tag, ffu, blobs, osRepo, osSq, wpeSq,
            kernelDir, initramfs, bootloaderEfi, firmwareDir, forceRemote);

        try
        {
            switch (command)
            {
                case "extract-firmware":
                    await BuildPipeline.RunExtractFirmwareAsync(buildOpt);
                    return 0;

                case "bootloader":
                    BuildPipeline.RunBuildBootloader(buildOpt);
                    return 0;

                case "initramfs":
                    BuildPipeline.RunBuildInitramfs(buildOpt);
                    return 0;

                case "kernel":
                    await BuildPipeline.RunBuildKernelAsync(buildOpt);
                    return 0;

                case "sync-apps":
                {
                    String resolvedOs = osRepo ?? Path.GetFullPath(deviceDir);
                    LumosAppComposer.SyncLocalWorkspace(resolvedOs, forceRemote);
                    return 0;
                }

                case "os":
                {
                    String resolvedOs = osRepo ?? Path.GetFullPath(deviceDir);
                    String tools = RepoResolver.FindToolsRoot(resolvedOs);
                    BuildPipeline.RunBuildOs(resolvedOs, tag, tools, forceRemote);
                    return 0;
                }

                case "wpe":
                {
                    String resolvedOs = osRepo ?? Path.GetFullPath(deviceDir);
                    String tools = RepoResolver.FindToolsRoot(resolvedOs);
                    BuildPipeline.RunBuildWpe(resolvedOs, tag, tools);
                    return 0;
                }

                case "image":
                {
                    if (String.IsNullOrWhiteSpace(kernelDir) || String.IsNullOrWhiteSpace(initramfs) ||
                        String.IsNullOrWhiteSpace(firmwareDir) || String.IsNullOrWhiteSpace(osSq))
                    {
                        Console.Error.WriteLine("image requires --kernel-dir, --initramfs, --firmware-dir, and --os-squashfs.");
                        return 2;
                    }
                    BuildPipeline.RunPackImage(buildOpt, kernelDir, initramfs, firmwareDir, osSq, wpeSq, bootloaderEfi);
                    return 0;
                }

                case "all":
                {
                    DeviceManifest manifest = DeviceManifest.Load(deviceDir);
                    String toolsRoot = RepoResolver.FindToolsRoot(deviceDir);
                    String resolvedOsRepo = RepoResolver.ResolveRepo(deviceDir, manifest.Repositories["os"], osRepo, forceRemote);

                    String fwOut = await BuildPipeline.RunExtractFirmwareAsync(buildOpt);
                    String efiOut = bootloaderEfi ?? BuildPipeline.RunBuildBootloader(buildOpt);
                    String irfsOut = initramfs ?? BuildPipeline.RunBuildInitramfs(buildOpt);
                    String kernOut = !String.IsNullOrWhiteSpace(kernelDir) && skipKernel
                        ? Path.GetFullPath(kernelDir)
                        : (!String.IsNullOrWhiteSpace(kernelDir) ? Path.GetFullPath(kernelDir) : await BuildPipeline.RunBuildKernelAsync(buildOpt));
                    String osOut = !String.IsNullOrWhiteSpace(osSq)
                        ? Path.GetFullPath(osSq)
                        : BuildPipeline.RunBuildOs(resolvedOsRepo, tag, toolsRoot, forceRemote);
                    String? wpeOut = !String.IsNullOrWhiteSpace(wpeSq)
                        ? Path.GetFullPath(wpeSq)
                        : (skipWpe ? null : BuildPipeline.RunBuildWpe(resolvedOsRepo, tag, toolsRoot));

                    BuildPipeline.RunPackImage(buildOpt, kernOut, irfsOut, fwOut, osOut, wpeOut, efiOut);
                    return 0;
                }

                default:
                    Console.Error.WriteLine($"Unknown command: {command}");
                    PrintUsage();
                    return 2;
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[WPO-Build] ERROR: {ex.Message}");
            return 1;
        }
    }

    private static Dictionary<String, String> ParseArgs(String[] args)
    {
        Dictionary<String, String> map = new(StringComparer.OrdinalIgnoreCase);
        for (Int32 i = 0; i < args.Length; i++)
        {
            String arg = args[i];
            if (!arg.StartsWith("--", StringComparison.Ordinal)) continue;
            String key = arg[2..];
            if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
            {
                map[key] = args[++i];
            }
            else
            {
                map[key] = "true";
            }
        }
        return map;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""
            WPO-Builder (WPO-Build) — Cross-platform .NET 11 device firmware & OS image builder

            Commands:
              extract-firmware --device <dir> [--ffu <stock.ffu>] [--blobs <dir>] [--firmware-dir <out>]
              bootloader       --device <dir> [--variant <id>] [--tag <tag>]
              initramfs        --device <dir> [--tag <tag>]
              kernel           --device <dir> [--variant <id>] [--tag <tag>]
              sync-apps        --os-repo <lumos-dir> [--force-remote]
              os               --os-repo <lumos-dir> [--tag <tag>] [--force-remote]
              wpe              --os-repo <lumos-dir> [--tag <tag>]
              image            --device <dir> --kernel-dir <dir> --initramfs <file> --firmware-dir <dir> --os-squashfs <file> [--wpe-squashfs <file>] [--bootloader-efi <file>]
              all              --device <dir> [--variant <id>] [--ffu <stock.ffu>] [--blobs <dir>] [--tag <tag>] [--force-remote]
            """);
    }
}
