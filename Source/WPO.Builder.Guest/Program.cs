using System.Text.Json;

namespace WPO.Builder.Guest;

public sealed record GuestTaskSpec(
    String Task,
    Int64 VerifyExpandBytes = 12949896192L,
    String? KernelTarball = null,
    String? KernelVersion = null);

public static class Program
{
    public static async Task<Int32> Main(String[] args)
    {
        // Dual-purpose: when invoked via /tmp/wpo-arm-cc symlink (CppCompilerAndLinker for NativeAOT),
        // strip --target=* flags and invoke the Bootlin ARMv7 GCC directly with zero shell wrapper!
        // Note: on Linux, Environment.ProcessPath resolves /proc/self/exe (following symlinks), so detect
        // wrapper invocation via WPO_ARM_GCC + non-empty args (or argv[0] / --cc-wrap).
        String? armGccEnv = Environment.GetEnvironmentVariable("WPO_ARM_GCC");
        String argv0 = Environment.GetCommandLineArgs().FirstOrDefault() ?? String.Empty;
        if ((!String.IsNullOrWhiteSpace(armGccEnv) && args.Length > 0) ||
            Path.GetFileName(argv0).StartsWith("wpo-arm-cc", StringComparison.OrdinalIgnoreCase) ||
            (args.Length > 0 && args[0] == "--cc-wrap"))
        {
            if (String.IsNullOrWhiteSpace(armGccEnv))
            {
                Console.Error.WriteLine("FATAL: WPO_ARM_GCC environment variable is not set.");
                return 2;
            }

            List<String> forwarded = [];
            Int32 start = (args.Length > 0 && args[0] == "--cc-wrap") ? 1 : 0;
            for (Int32 i = start; i < args.Length; i++)
            {
                if (!args[i].StartsWith("--target=", StringComparison.Ordinal))
                    forwarded.Add(args[i]);
            }

            return GuestProc.RunRaw(armGccEnv, forwarded);
        }

        try
        {
            const String taskPath = "/work/src/guest-task.json";
            if (!File.Exists(taskPath))
            {
                Console.Error.WriteLine($"FATAL: Missing {taskPath}");
                return 2;
            }

            GuestTaskSpec? spec = JsonSerializer.Deserialize<GuestTaskSpec>(
                File.ReadAllText(taskPath),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

            if (spec is null || String.IsNullOrWhiteSpace(spec.Task))
            {
                Console.Error.WriteLine($"FATAL: Invalid {taskPath}");
                return 2;
            }

            Environment.SetEnvironmentVariable("PATH", "/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin");

            switch (spec.Task.ToLowerInvariant())
            {
                case "pack-ext2":
                    PackExt2Task.Run(spec);
                    return 0;

                case "initramfs":
                    BuildInitramfsTask.Run();
                    return 0;

                case "kernel":
                    BuildKernelTask.Run(spec);
                    return 0;

                case "wpe":
                    await BuildWpeTask.RunAsync();
                    return 0;

                case "os":
                    await BuildOsTask.RunAsync();
                    return 0;

                default:
                    Console.Error.WriteLine($"FATAL: Unknown guest task '{spec.Task}'");
                    return 2;
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"FATAL [WPO.Builder.Guest]: {ex}");
            return 1;
        }
    }
}
