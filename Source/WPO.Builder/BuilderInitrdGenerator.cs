using System.IO.Compression;
using System.Text;

namespace WPO.Builder;

/// <summary>
/// Pure .NET 11 CPIO newc + GZip initrd overlay generator for QEMU guest build tasks.
/// Appends a minimal BusyBox /wpo-run-cs bootstrapper onto builder-initrd.img that boots directly
/// into the compiled C# WPO.Builder.Guest binary (/work/src/wpo-guest) with zero build.sh scripts.
/// </summary>
public static class BuilderInitrdGenerator
{
    private const String BootstrapVersionMarker = "# WPO-RUN-CS v1";

    private static readonly String WpoRunCsScript =
        "#!/bin/busybox sh\n" +
        BootstrapVersionMarker + "\n" +
        "/bin/busybox mkdir -p /proc /sys /dev /mnt/root\n" +
        "/bin/busybox mount -t proc proc /proc\n" +
        "/bin/busybox mount -t sysfs sysfs /sys\n" +
        "/bin/busybox mount -t devtmpfs devtmpfs /dev\n" +
        "for m in virtio_pci virtio_blk virtio_net ext4; do\n" +
        "  /sbin/modprobe $m 2>/dev/null || /bin/busybox modprobe $m 2>/dev/null || true\n" +
        "done\n" +
        "/bin/busybox sleep 1\n" +
        "/bin/busybox mount -t tmpfs -o size=3072M tmpfs /mnt/root\n" +
        "/bin/busybox ip link set lo up 2>/dev/null || true\n" +
        "/bin/busybox ip link set eth0 up\n" +
        "/bin/busybox ip addr add 10.0.2.15/24 dev eth0\n" +
        "/bin/busybox ip route add default via 10.0.2.2\n" +
        "echo 'nameserver 10.0.2.3' > /etc/resolv.conf\n" +
        "cd /mnt/root\n" +
        "/bin/busybox tar -xf /dev/vda ./guest-rootfs.tar.gz\n" +
        "/bin/busybox tar -xzf guest-rootfs.tar.gz\n" +
        "/bin/busybox rm -f guest-rootfs.tar.gz\n" +
        "/bin/busybox cp /etc/resolv.conf /mnt/root/etc/resolv.conf\n" +
        "/bin/busybox mkdir -p /mnt/root/proc /mnt/root/sys /mnt/root/dev /mnt/root/tmp /mnt/root/work/src /mnt/root/out\n" +
        "/bin/busybox mount --bind /proc /mnt/root/proc\n" +
        "/bin/busybox mount --bind /sys /mnt/root/sys\n" +
        "/bin/busybox mount --bind /dev /mnt/root/dev\n" +
        "/bin/busybox tar -xf /dev/vda -C /mnt/root/work/src\n" +
        "/bin/busybox rm -f /mnt/root/work/src/guest-rootfs.tar.gz\n" +
        "/bin/busybox chmod 0755 /mnt/root/work/src/wpo-guest\n" +
        "if [ -x /mnt/root/sbin/apk ]; then\n" +
        "  /bin/busybox chroot /mnt/root /sbin/apk add --no-cache libgcc libstdc++ >/dev/null 2>&1 || true\n" +
        "fi\n" +
        "export DOTNET_BUNDLE_EXTRACT_BASE_DIR=/tmp/dotnet-bundle\n" +
        "export DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1\n" +
        "/bin/busybox chroot /mnt/root /work/src/wpo-guest\n" +
        "RC=$?\n" +
        "echo \"=== [WPO-RUN-CS] wpo-guest exited with code $RC ===\"\n" +
        "/bin/busybox sync\n" +
        "/bin/busybox poweroff -f\n";

    public static String EnsureCsInitrd(String vmDir)
    {
        String baseInitrd = Path.Combine(vmDir, "builder-initrd.img");
        if (!File.Exists(baseInitrd))
            throw new FileNotFoundException($"Missing base QEMU builder initrd: {baseInitrd}");

        String outInitrd = Path.Combine(vmDir, "builder-initrd-cs.img");
        String stampFile = Path.Combine(vmDir, "builder-initrd-cs.stamp");
        String expectedStamp = $"{BootstrapVersionMarker}|{new FileInfo(baseInitrd).Length}|{WpoRunCsScript.Length}";

        if (File.Exists(outInitrd) && File.Exists(stampFile) && File.ReadAllText(stampFile).Trim() == expectedStamp)
            return outInitrd;

        Byte[] baseBytes = File.ReadAllBytes(baseInitrd);
        Byte[] scriptBytes = new UTF8Encoding(false).GetBytes(WpoRunCsScript);

        using MemoryStream cpioMs = new();
        WriteCpioEntry(cpioMs, "wpo-run-cs", scriptBytes, 0x81ED); // 0100755
        WriteCpioEntry(cpioMs, "TRAILER!!!", [], 0);
        Byte[] cpioBytes = cpioMs.ToArray();

        using MemoryStream gzMs = new();
        using (GZipStream gz = new(gzMs, CompressionLevel.Optimal, leaveOpen: true))
            gz.Write(cpioBytes);
        Byte[] extraGz = gzMs.ToArray();

        using (FileStream outFs = File.Create(outInitrd))
        {
            outFs.Write(baseBytes);
            outFs.Write(extraGz);
        }

        File.WriteAllText(stampFile, expectedStamp + "\n", new UTF8Encoding(false));
        Console.WriteLine($"[initrd] Generated pure C# builder initrd: {outInitrd} ({baseBytes.Length + extraGz.Length} B)");
        return outInitrd;
    }

    private static void WriteCpioEntry(Stream output, String name, Byte[] data, UInt32 mode)
    {
        Byte[] nameBytes = Encoding.ASCII.GetBytes(name + "\0");
        String hdr = $"070701{1:X8}{mode:X8}{0:X8}{0:X8}{1:X8}{0:X8}{data.Length:X8}{0:X8}{0:X8}{0:X8}{0:X8}{nameBytes.Length:X8}{0:X8}";
        Byte[] hdrBytes = Encoding.ASCII.GetBytes(hdr);

        output.Write(hdrBytes);
        output.Write(nameBytes);
        Int32 headerPad = (4 - ((hdrBytes.Length + nameBytes.Length) % 4)) % 4;
        for (Int32 i = 0; i < headerPad; i++) output.WriteByte(0);

        output.Write(data);
        Int32 dataPad = (4 - (data.Length % 4)) % 4;
        for (Int32 i = 0; i < dataPad; i++) output.WriteByte(0);
    }
}
