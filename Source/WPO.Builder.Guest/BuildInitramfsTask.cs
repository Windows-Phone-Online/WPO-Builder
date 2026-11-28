using System.IO.Compression;
using System.Text.RegularExpressions;

namespace WPO.Builder.Guest;

internal static class BuildInitramfsTask
{
    private static readonly Regex NeededRegex = new(@"Shared library:\s*\[([^\]]+)\]", RegexOptions.Compiled);

    public static void Run()
    {
        Console.WriteLine("=== [WPO-Linux-Core PURE C# ARMv7 INITRAMFS BUILDER] ===");
        GuestProc.Run("apk", ["update"]);
        GuestProc.Run("apk", [
            "add", "--no-cache", "alpine-keys", "clang", "lld", "llvm", "musl-dev",
            "cpio", "gzip", "e2fsprogs", "e2fsprogs-extra", "tar", "findutils"
        ]);

        Console.WriteLine("=== [1/4] Pulling Alpine ARMv7 musl sysroot + e2fsprogs + wpa_supplicant ===");
        const String sysroot = "/sysroot-armv7";
        if (Directory.Exists(sysroot)) Directory.Delete(sysroot, true);
        Directory.CreateDirectory(Path.Combine(sysroot, "etc", "apk"));
        File.Copy("/etc/apk/repositories", Path.Combine(sysroot, "etc", "apk", "repositories"), true);
        GuestProc.Run("apk", [
            "--arch", "armv7", "--root", sysroot,
            "--keys-dir", "/usr/share/apk/keys/armv7",
            "--initdb", "--no-scripts", "add",
            "musl-dev", "linux-headers", "compiler-rt",
            "e2fsprogs", "e2fsprogs-extra", "wpa_supplicant"
        ]);

        String rtA = GuestProc.FindFirstFile(sysroot, "libclang_rt.builtins*.a")
            ?? throw new FileNotFoundException("Missing ARMv7 libclang_rt.builtins*.a in sysroot.");

        Directory.CreateDirectory("/out");
        Directory.CreateDirectory("/work/irfs");

        Console.WriteLine("=== [2/4] Compiling static ARMv7 wpo-init, wpo-rmtfs, and wpo-audio ===");
        void CompileStatic(String src, String output, params String[] extraFlags)
        {
            List<String> args =
            [
                "--target=armv7a-alpine-linux-musleabihf",
                $"--sysroot={sysroot}",
                "-I/work/src",
                "-fuse-ld=lld", "-static", "-O2", "-Wall", "-Wextra"
            ];
            args.AddRange(extraFlags);
            args.AddRange([
                "-nostartfiles", "-nodefaultlibs", $"-L{sysroot}/usr/lib",
                src, "-o", output,
                $"{sysroot}/usr/lib/crt1.o", $"{sysroot}/usr/lib/crti.o",
                "-lc", "-lm", rtA, $"{sysroot}/usr/lib/crtn.o"
            ]);
            GuestProc.Run("clang", args);
            Console.WriteLine($"  Built {output} ({new FileInfo(output).Length} B)");
        }

        CompileStatic("/work/src/wpo_init.c", "/out/wpo-init");
        CompileStatic("/work/src/wpo_rmtfs.c", "/out/wpo-rmtfs");
        if (File.Exists("/work/src/wpo_audio.c") && File.Exists("/work/src/minimp3.h"))
            CompileStatic("/work/src/wpo_audio.c", "/out/wpo-audio", "-Wno-unused-function");

        Console.WriteLine("=== [3/4] Assembling clean from-scratch initramfs root ===");
        String[] dirs =
        [
            "bin", "data", "dev", "dev/pts", "etc", "lib", "lib/firmware",
            "proc", "root", "run", "sys", "tmp", "usr/bin", "usr/lib"
        ];
        foreach (String d in dirs) Directory.CreateDirectory(Path.Combine("/work/irfs", d));

        GuestProc.Run("mknod", ["-m", "0600", "/work/irfs/dev/console", "c", "5", "1"]);
        GuestProc.Run("mknod", ["-m", "0666", "/work/irfs/dev/null", "c", "1", "3"]);

        CopyExec("/out/wpo-init", "/work/irfs/init");
        CopyExec("/out/wpo-rmtfs", "/work/irfs/usr/bin/wpo-rmtfs");
        if (File.Exists("/out/wpo-audio"))
            CopyExec("/out/wpo-audio", "/work/irfs/usr/bin/wpo-audio");

        String resizeBin = GuestProc.FindFirstFile(sysroot, "resize2fs")
            ?? throw new FileNotFoundException("Missing ARMv7 resize2fs");
        String fsckBin = GuestProc.FindFirstFile(sysroot, "e2fsck")
            ?? throw new FileNotFoundException("Missing ARMv7 e2fsck");
        String wpaBin = GuestProc.FindFirstFile(sysroot, "wpa_supplicant")
            ?? throw new FileNotFoundException("Missing ARMv7 wpa_supplicant");

        CopyExec(resizeBin, "/work/irfs/usr/bin/resize2fs");
        CopyExec(fsckBin, "/work/irfs/usr/bin/e2fsck");
        CopyExec(wpaBin, "/work/irfs/usr/bin/wpa_supplicant");

        String realLd = GuestProc.ResolveRealPath(Path.Combine(sysroot, "lib", "ld-musl-armhf.so.1"));
        CopyExec(realLd, "/work/irfs/lib/ld-musl-armhf.so.1");
        CopyExec(realLd, "/work/irfs/lib/libc.musl-armhf.so.1");

        void CopyNeededRecursive(String binPath)
        {
            String elfOut = GuestProc.Capture("llvm-readelf", ["-d", binPath]);
            foreach (Match m in NeededRegex.Matches(elfOut))
            {
                String lib = m.Groups[1].Value;
                String dstLib = Path.Combine("/work/irfs/lib", lib);
                String dstUsrLib = Path.Combine("/work/irfs/usr/lib", lib);
                if (File.Exists(dstLib) || File.Exists(dstUsrLib)) continue;

                String? src = GuestProc.FindFirstFile(Path.Combine(sysroot, "lib"), lib)
                           ?? GuestProc.FindFirstFile(Path.Combine(sysroot, "usr", "lib"), lib);
                if (src is null)
                    throw new FileNotFoundException($"Missing ARMv7 shared library {lib} for {binPath}");

                String realSrc = GuestProc.ResolveRealPath(src);
                CopyExec(realSrc, dstLib);
                Console.WriteLine($"  Bundled ARMv7 lib: {lib} ({new FileInfo(dstLib).Length} B)");
                CopyNeededRecursive(realSrc);
            }
        }

        CopyNeededRecursive("/work/irfs/usr/bin/e2fsck");
        CopyNeededRecursive("/work/irfs/usr/bin/resize2fs");
        CopyNeededRecursive("/work/irfs/usr/bin/wpa_supplicant");

        // Pack sorted cpio newc + gzip -9 cleanly via pure C# pipe
        String fileList = GuestProc.Capture("find", ["."], workDir: "/work/irfs");
        String[] sortedLines = fileList.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .OrderBy(static l => l, StringComparer.Ordinal).ToArray();

        String tmpCpio = "/out/initramfs-wpo.cpio";
        using (System.Diagnostics.Process cpio = new())
        {
            cpio.StartInfo = new System.Diagnostics.ProcessStartInfo("cpio")
            {
                WorkingDirectory = "/work/irfs",
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true
            };
            cpio.StartInfo.ArgumentList.Add("-o");
            cpio.StartInfo.ArgumentList.Add("-H");
            cpio.StartInfo.ArgumentList.Add("newc");
            cpio.Start();

            Task copyOut = Task.Run(() =>
            {
                using FileStream outFs = File.Create(tmpCpio);
                cpio.StandardOutput.BaseStream.CopyTo(outFs);
            });

            using (StreamWriter sw = new(cpio.StandardInput.BaseStream, GuestProc.Utf8NoBom))
            {
                foreach (String line in sortedLines)
                    sw.WriteLine(line);
            }

            copyOut.Wait();
            cpio.WaitForExit();
            if (cpio.ExitCode != 0) throw new InvalidOperationException($"cpio exited {cpio.ExitCode}");
        }

        using (FileStream inFs = File.OpenRead(tmpCpio))
        using (FileStream gzOut = File.Create("/out/initramfs-wpo.cpio.gz"))
        using (GZipStream gz = new(gzOut, CompressionLevel.SmallestSize))
            inFs.CopyTo(gz);
        File.Delete(tmpCpio);

        Console.WriteLine($"  Packed /out/initramfs-wpo.cpio.gz ({new FileInfo("/out/initramfs-wpo.cpio.gz").Length} B)");

        Console.WriteLine("=== [4/4] Packing tar to /dev/vdb ===");
        GuestProc.Run("tar", ["-cf", "/dev/vdb", "-C", "/out", "wpo-init", "wpo-rmtfs", "initramfs-wpo.cpio.gz"]);
        GuestProc.Sync();
        Console.WriteLine("=== [WPO-Linux-Core INITRAMFS BUILD] SUCCESS ===");
    }

    private static void CopyExec(String src, String dst)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
        File.Copy(src, dst, true);
        GuestProc.ChmodExec(dst);
    }
}
