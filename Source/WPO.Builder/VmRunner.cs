using System.Diagnostics;

namespace WPO.Builder;

/// <summary>
/// Cross-platform Linux builder runner: automatically selects WHPX (Windows), KVM (Linux),
/// or HVF (macOS) for QEMU builder VMs.
/// </summary>
public static class VmRunner
{
    public static void RunQemuBuild(
        String toolsRoot,
        String inTarPath,
        String outRawPath,
        Int64 outSizeBytes,
        String logFilePath,
        Int32 memoryMiB,
        Int32 cpus,
        Boolean useExt4Initrd,
        Boolean attachSwap = false)
    {
        String qemu = RepoResolver.FindToolExecutable(toolsRoot, "qemu/qemu-system-x86_64", "qemu-system-x86_64");
        String vmDir = Path.Combine(toolsRoot, "builder-vm");
        String kernel = Path.Combine(vmDir, "vmlinuz-virt");
        String initrd = BuilderInitrdGenerator.EnsureCsInitrd(vmDir);
        const String rdinit = "/wpo-run-cs";

        if (!File.Exists(kernel) || !File.Exists(initrd))
            throw new FileNotFoundException($"Missing QEMU builder VM files in {vmDir} (expected vmlinuz-virt and {Path.GetFileName(initrd)}).");

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outRawPath))!);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(logFilePath))!);

        using (FileStream fs = File.Create(outRawPath))
            fs.SetLength(outSizeBytes);

        String? swapPath = null;
        if (attachSwap)
        {
            swapPath = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(outRawPath))!, $"swap-{Guid.NewGuid():N}.img");
            using FileStream sw = File.Create(swapPath);
            sw.SetLength(1024L * 1024 * 1024);
        }

        try
        {
            List<String> args = [];
            if (OperatingSystem.IsWindows())
            {
                args.AddRange(["-accel", "whpx,kernel-irqchip=off", "-cpu", "qemu64,+sse3,+ssse3,+sse4.1,+sse4.2,+popcnt"]);
            }
            else if (OperatingSystem.IsLinux())
            {
                if (File.Exists("/dev/kvm"))
                    args.AddRange(["-accel", "kvm", "-cpu", "host"]);
                else
                    args.AddRange(["-accel", "tcg", "-cpu", "qemu64,+sse3,+ssse3,+sse4.1,+sse4.2,+popcnt"]);
            }
            else if (OperatingSystem.IsMacOS())
            {
                args.AddRange(["-accel", "hvf", "-cpu", "host"]);
            }

            args.AddRange([
                "-m", memoryMiB.ToString(),
                "-smp", cpus.ToString(),
                "-nodefaults",
                "-nographic",
                "-kernel", kernel,
                "-initrd", initrd,
                "-append", $"console=ttyS0 panic=1 quiet rdinit={rdinit}",
                "-drive", $"file={Path.GetFullPath(inTarPath)},if=virtio,format=raw,readonly=on",
                "-drive", $"file={Path.GetFullPath(outRawPath)},if=virtio,format=raw"
            ]);

            if (swapPath is not null)
                args.AddRange(["-drive", $"file={swapPath},if=virtio,format=raw"]);

            args.AddRange([
                "-nic", "user,model=virtio-net-pci",
                "-serial", $"file:{Path.GetFullPath(logFilePath)}"
            ]);

            Console.WriteLine($"[vm] Launching {Path.GetFileName(qemu)} ({memoryMiB} MiB, {cpus} vCPUs, log: {logFilePath})...");
            RepoResolver.RunProcess(qemu, args);

            // Tail the last 15 lines of the build log for visibility
            if (File.Exists(logFilePath))
            {
                String[] lines = File.ReadAllLines(logFilePath);
                foreach (String line in lines.TakeLast(15))
                    Console.WriteLine($"  | {line}");
                Boolean sawSuccess = lines.Any(l => l.Contains("SUCCESS", StringComparison.Ordinal));
                if (!sawSuccess)
                    throw new InvalidOperationException($"Builder VM finished without SUCCESS marker (inspect {logFilePath}).");
            }
        }
        finally
        {
            if (swapPath is not null && File.Exists(swapPath))
                File.Delete(swapPath);
        }
    }
}
