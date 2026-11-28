using System.Text.RegularExpressions;

namespace WPO.Builder.Guest;

internal static class BuildWpeTask
{
    private const String DebianMirror = "http://deb.debian.org/debian";
    private const String PackagesXzUrl = $"{DebianMirror}/dists/trixie/main/binary-armhf/Packages.xz";
    private static readonly Regex NeededRegex = new(@"Shared library:\s*\[([^\]]+)\]", RegexOptions.Compiled);

    public static async Task RunAsync()
    {
        Console.WriteLine("=== [LUMOS WPE-WebKit 2.48 + Mesa 25 PURE C# Cross-Builder] ===");
        GuestProc.EnsureDevFdLinks();
        GuestProc.EnableSwapIfPresent();
        GuestProc.MountTmpfs("/mnt/work", "5G");

        Directory.CreateDirectory("/mnt/work/cache");
        Directory.CreateDirectory("/mnt/work/wpe");
        Directory.CreateDirectory("/mnt/work/sysroot");
        Directory.CreateDirectory("/mnt/work/out");

        GuestProc.WriteLfFile(
            "/etc/apk/repositories",
            "https://dl-cdn.alpinelinux.org/alpine/v3.21/main\nhttps://dl-cdn.alpinelinux.org/alpine/v3.21/community\n");

        GuestProc.Run("apk", ["update"]);
        GuestProc.Run("apk", [
            "add", "--no-cache",
            "ca-certificates", "clang", "curl", "dpkg", "glib-dev", "file",
            "lld", "llvm", "pkgconf", "squashfs-tools", "tar", "xz", "zstd"
        ]);
        GuestProc.Run("update-ca-certificates", ["--fresh"], ignoreExitCode: true);

        Console.WriteLine("=== [1/3] Downloading & extracting Debian Trixie armhf WPE WebKit 2.48 + Mesa 25 (pure C#) ===");
        await FetchAndExtractDebianAsync("/mnt/work/cache", "/mnt/work/wpe", "/mnt/work/sysroot");

        // Debian usr-merged top-level symlinks
        foreach (String root in new[] { "/mnt/work/wpe", "/mnt/work/sysroot" })
        {
            EnsureDirSymlinkIfMissing(root, "lib", "usr/lib");
            EnsureDirSymlinkIfMissing(root, "bin", "usr/bin");
            EnsureDirSymlinkIfMissing(root, "sbin", "usr/sbin");
            String dash = Path.Combine(root, "usr", "bin", "dash");
            String sh = Path.Combine(root, "usr", "bin", "sh");
            if (File.Exists(dash) && !PathExistsOrSymlink(sh))
                File.CreateSymbolicLink(sh, "dash");
        }

        // Relativize absolute symlinks inside /mnt/work/sysroot in pure C#
        RelativizeAbsoluteSymlinks("/mnt/work/sysroot");

        Console.WriteLine("=== [2/3] Cross-compiling native ARMv7 wpo-wpe-bridge via Clang + LLD ===");
        Dictionary<String, String> pkgEnv = new()
        {
            ["PKG_CONFIG_SYSROOT_DIR"] = "/mnt/work/sysroot",
            ["PKG_CONFIG_LIBDIR"] = "/mnt/work/sysroot/usr/lib/arm-linux-gnueabihf/pkgconfig:/mnt/work/sysroot/usr/share/pkgconfig"
        };
        String[] pkgNames = ["wpe-webkit-2.0", "wpebackend-fdo-1.0", "gbm", "egl", "glesv2", "wayland-server"];
        String cflagsRaw = GuestProc.Capture("pkg-config", ["--cflags", .. pkgNames], env: pkgEnv).Trim();
        String libsRaw = GuestProc.Capture("pkg-config", ["--libs", .. pkgNames], env: pkgEnv).Trim();
        String crtBegin = GuestProc.FindFirstFile("/mnt/work/sysroot/usr/lib/gcc", "crtbeginS.o")
            ?? throw new FileNotFoundException("Missing crtbeginS.o in Debian armhf sysroot.");
        String gccLibDir = Path.GetDirectoryName(crtBegin)!;

        Console.WriteLine($"GCC_LIB_DIR={gccLibDir}");
        Console.WriteLine($"CFLAGS={cflagsRaw}");
        Console.WriteLine($"LIBS={libsRaw}");

        Directory.CreateDirectory("/mnt/work/wpe/usr/local/bin");
        List<String> clangArgs =
        [
            "--target=armv7a-linux-gnueabihf",
            "-march=armv7-a", "-mfpu=neon", "-mfloat-abi=hard",
            "--sysroot=/mnt/work/sysroot",
            $"-B{gccLibDir}",
            $"-L{gccLibDir}",
            "-L/mnt/work/sysroot/usr/lib/arm-linux-gnueabihf",
            "-fuse-ld=lld",
            "-O2", "-Wall", "-Wextra",
            "-Wl,-rpath-link,/mnt/work/sysroot/usr/lib/arm-linux-gnueabihf",
            "-Wl,-rpath-link,/mnt/work/sysroot/lib/arm-linux-gnueabihf",
            "-Wl,--dynamic-linker=/lib/ld-linux-armhf.so.3",
            "/work/src/wpo-wpe-bridge.c",
            "-o", "/mnt/work/wpe/usr/local/bin/wpo-wpe-bridge"
        ];
        clangArgs.AddRange(cflagsRaw.Split((Char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        clangArgs.AddRange(libsRaw.Split((Char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        GuestProc.Run("clang", clangArgs);
        GuestProc.Run("llvm-strip", ["--strip-unneeded", "/mnt/work/wpe/usr/local/bin/wpo-wpe-bridge"]);
        GuestProc.Run("file", ["/mnt/work/wpe/usr/local/bin/wpo-wpe-bridge"]);

        Console.WriteLine("=== [3/3] Finalizing certs, fontconfig, loader paths & pure C# ELF audit ===");
        foreach (String d in new[]
        {
            "etc/ssl/certs", "etc/ld.so.conf.d", "data/lumos", "run", "tmp",
            "dev/shm", "dev/dri", "proc", "sys"
        })
        {
            Directory.CreateDirectory(Path.Combine("/mnt/work/wpe", d));
        }

        String mozillaDir = "/mnt/work/wpe/usr/share/ca-certificates/mozilla";
        String caBundleOut = "/mnt/work/wpe/etc/ssl/certs/ca-certificates.crt";
        if (Directory.Exists(mozillaDir))
        {
            using FileStream outFs = File.Create(caBundleOut);
            foreach (String crt in Directory.GetFiles(mozillaDir, "*.crt").OrderBy(static f => f, StringComparer.Ordinal))
            {
                Byte[] bytes = File.ReadAllBytes(crt);
                outFs.Write(bytes);
                if (bytes.Length > 0 && bytes[^1] != (Byte)'\n') outFs.WriteByte((Byte)'\n');
            }
        }
        if (!File.Exists(caBundleOut) || new FileInfo(caBundleOut).Length == 0)
            File.Copy("/etc/ssl/certs/ca-certificates.crt", caBundleOut, true);
        Console.WriteLine($"  CA bundle: {new FileInfo(caBundleOut).Length} B");

        GuestProc.WriteLfFile(
            "/mnt/work/wpe/etc/ld.so.conf",
            "/usr/lib/arm-linux-gnueabihf\n/usr/lib/arm-linux-gnueabihf/wpe-webkit-2.0\n/usr/lib\n");
        GuestProc.WriteLfFile("/mnt/work/wpe/etc/nsswitch.conf", "hosts: files dns\n");
        GuestProc.WriteLfFile("/mnt/work/wpe/etc/hosts", "127.0.0.1 localhost\n::1 localhost\n");
        GuestProc.ForceSymlink("/tmp/resolv.conf", "/mnt/work/wpe/etc/resolv.conf");

        Console.WriteLine("=== [3b/3] Auditing recursive ELF DT_NEEDED closure inside /mnt/work/wpe (pure C#) ===");
        AuditElfClosure("/mnt/work/wpe");

        if (Directory.Exists("/mnt/work/wpe/usr/share/glib-2.0/schemas"))
            GuestProc.Run("glib-compile-schemas", ["/mnt/work/wpe/usr/share/glib-2.0/schemas"], ignoreExitCode: true);

        foreach (String trimDir in new[]
        {
            "/mnt/work/wpe/usr/share/doc",
            "/mnt/work/wpe/usr/share/man",
            "/mnt/work/wpe/usr/share/info",
            "/mnt/work/wpe/usr/share/locale",
            "/mnt/work/wpe/usr/include"
        })
        {
            if (Directory.Exists(trimDir))
            {
                foreach (String child in Directory.GetFileSystemEntries(trimDir))
                {
                    if (Directory.Exists(child) && new DirectoryInfo(child).LinkTarget is null)
                        Directory.Delete(child, true);
                    else
                        File.Delete(child);
                }
            }
        }

        GuestProc.Run("mksquashfs", [
            "/mnt/work/wpe", "/mnt/work/out/wpo-wpe.squashfs",
            "-comp", "zstd", "-Xcompression-level", "15", "-noappend", "-all-root"
        ]);
        Console.WriteLine($"  Packed wpo-wpe.squashfs ({new FileInfo("/mnt/work/out/wpo-wpe.squashfs").Length} B)");

        GuestProc.Run("tar", ["-cf", "/dev/vdb", "-C", "/mnt/work/out", "wpo-wpe.squashfs"]);
        GuestProc.Sync();
        Console.WriteLine("=== [LUMOS WPE-WebKit 2.48 + Mesa 25 Freedreno] SUCCESS ===");
    }

    private static async Task FetchAndExtractDebianAsync(String cacheDir, String runtimeDir, String sysrootDir)
    {
        using HttpClient http = new() { Timeout = TimeSpan.FromMinutes(3) };
        String idxPath = Path.Combine(cacheDir, "Packages.xz");
        if (!File.Exists(idxPath))
        {
            Console.WriteLine($"Fetching {PackagesXzUrl}...");
            await DownloadWithRetryAsync(http, PackagesXzUrl, idxPath);
        }

        String rawPackages = GuestProc.Capture("xz", ["-dc", idxPath]);
        (Dictionary<String, Dictionary<String, String>> pkgs, Dictionary<String, String> provides) = ParsePackages(rawPackages);
        Console.WriteLine($"Parsed {pkgs.Count} Debian Trixie armhf packages.");

        HashSet<String> skipRuntime = new(StringComparer.Ordinal)
        {
            "systemd", "systemd-sysv", "udev", "dbus-user-session", "xkb-data",
            "adwaita-icon-theme", "hicolor-icon-theme",
            "gstreamer1.0-plugins-bad", "gstreamer1.0-plugins-ugly",
            "mesa-vulkan-drivers", "libllvm19"
        };
        if (pkgs.TryGetValue("mesa-libgallium", out Dictionary<String, String>? galliumMeta) &&
            galliumMeta.TryGetValue("Depends", out String? galliumDeps) &&
            galliumDeps.Contains("libllvm19", StringComparison.Ordinal))
        {
            skipRuntime.Remove("libllvm19");
        }

        String[] runtimeSeeds =
        [
            "libc6", "dash", "coreutils", "ca-certificates", "fonts-dejavu-core",
            "fontconfig", "fontconfig-config", "shared-mime-info",
            "libwpewebkit-2.0-1", "libwpebackend-fdo-1.0-1", "libwpe-1.0-1",
            "libegl-mesa0", "libgles2", "libgbm1", "libgl1-mesa-dri",
            "mesa-libgallium", "mesa-utils-bin", "kmscube"
        ];
        String[] devSeeds =
        [
            .. runtimeSeeds,
            "libc6-dev", "libgcc-14-dev", "linux-libc-dev",
            "libwpewebkit-2.0-dev", "libwpebackend-fdo-1.0-dev", "libwpe-1.0-dev",
            "libegl-dev", "libgles2-mesa-dev", "libgbm-dev", "libwayland-dev", "libglib2.0-dev"
        ];

        List<String> rtPkgs = ResolveClosure(runtimeSeeds, pkgs, provides, skipRuntime);
        Console.WriteLine($"Runtime closure: {rtPkgs.Count} packages");
        await ExtractDebsAsync(http, rtPkgs, pkgs, cacheDir, runtimeDir);

        HashSet<String> skipDev = new(StringComparer.Ordinal) { "systemd", "systemd-sysv", "udev" };
        List<String> devPkgs = ResolveClosure(devSeeds, pkgs, provides, skipDev);
        Console.WriteLine($"Dev sysroot closure: {devPkgs.Count} packages");
        await ExtractDebsAsync(http, devPkgs, pkgs, cacheDir, sysrootDir);
    }

    private static (Dictionary<String, Dictionary<String, String>> Pkgs, Dictionary<String, String> Provides) ParsePackages(String raw)
    {
        Dictionary<String, Dictionary<String, String>> pkgs = new(StringComparer.Ordinal);
        Dictionary<String, String> provides = new(StringComparer.Ordinal);
        Dictionary<String, String> cur = new(StringComparer.Ordinal);

        void Commit()
        {
            if (!cur.TryGetValue("Package", out String? name)) return;
            pkgs[name] = cur;
            if (cur.TryGetValue("Provides", out String? provRaw))
            {
                foreach (String p in provRaw.Split(','))
                {
                    String[] toks = p.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (toks.Length == 0) continue;
                    String pn = toks[0].Split(':')[0];
                    if (!String.IsNullOrEmpty(pn) && !provides.ContainsKey(pn))
                        provides[pn] = name;
                }
            }
            cur = new Dictionary<String, String>(StringComparer.Ordinal);
        }

        using StringReader sr = new(raw);
        while (sr.ReadLine() is { } line)
        {
            if (String.IsNullOrWhiteSpace(line))
            {
                Commit();
                continue;
            }
            if (line[0] is ' ' or '\t') continue;
            Int32 colon = line.IndexOf(':');
            if (colon > 0)
                cur[line[..colon].Trim()] = line[(colon + 1)..].Trim();
        }
        Commit();
        return (pkgs, provides);
    }

    private static List<String> ResolveClosure(
        IEnumerable<String> seeds,
        Dictionary<String, Dictionary<String, String>> pkgs,
        Dictionary<String, String> provides,
        HashSet<String> skipSet)
    {
        HashSet<String> selected = new(StringComparer.Ordinal);
        Queue<String> queue = new(seeds);

        while (queue.Count > 0)
        {
            String name = queue.Dequeue().Split(':')[0].Trim();
            if (String.IsNullOrEmpty(name) || selected.Contains(name) || skipSet.Contains(name))
                continue;

            if (!pkgs.ContainsKey(name))
            {
                if (provides.TryGetValue(name, out String? realName))
                    name = realName;
                else
                {
                    Console.WriteLine($"[warn] package not found: {name}");
                    continue;
                }
            }

            if (selected.Contains(name) || skipSet.Contains(name))
                continue;

            selected.Add(name);
            Dictionary<String, String> meta = pkgs[name];
            foreach (String field in new[] { "Pre-Depends", "Depends" })
            {
                if (!meta.TryGetValue(field, out String? rawDeps) || String.IsNullOrWhiteSpace(rawDeps))
                    continue;

                foreach (String group in rawDeps.Split(','))
                {
                    List<String> alts = [];
                    foreach (String alt in group.Split('|'))
                    {
                        String trimmed = alt.Trim();
                        if (trimmed.Length == 0) continue;
                        String pkgTok = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0].Split(':')[0];
                        if (pkgTok.Length > 0) alts.Add(pkgTok);
                    }

                    String? chosen = alts.FirstOrDefault(selected.Contains);
                    if (chosen is null)
                    {
                        foreach (String a in alts)
                        {
                            if (pkgs.ContainsKey(a) && !skipSet.Contains(a)) { chosen = a; break; }
                            if (provides.TryGetValue(a, out String? p) && !skipSet.Contains(p)) { chosen = p; break; }
                        }
                    }

                    if (chosen is not null && !selected.Contains(chosen))
                        queue.Enqueue(chosen);
                }
            }
        }

        return selected.OrderBy(static s => s, StringComparer.Ordinal).ToList();
    }

    private static async Task ExtractDebsAsync(
        HttpClient http,
        List<String> pkgNames,
        Dictionary<String, Dictionary<String, String>> pkgs,
        String cacheDir,
        String targetDir)
    {
        Directory.CreateDirectory(cacheDir);
        Directory.CreateDirectory(targetDir);
        Console.WriteLine($"Downloading {pkgNames.Count} .deb packages into {cacheDir}...");

        String[] debPaths = new String[pkgNames.Count];
        ParallelOptions pOpts = new() { MaxDegreeOfParallelism = 8 };
        await Parallel.ForEachAsync(Enumerable.Range(0, pkgNames.Count), pOpts, async (idx, ct) =>
        {
            String relFile = pkgs[pkgNames[idx]]["Filename"];
            String dest = Path.Combine(cacheDir, Path.GetFileName(relFile));
            if (!File.Exists(dest) || new FileInfo(dest).Length == 0)
                await DownloadWithRetryAsync(http, $"{DebianMirror}/{relFile}", dest, ct);
            debPaths[idx] = dest;
        });

        Console.WriteLine($"Extracting {debPaths.Length} .deb packages into {targetDir}...");
        foreach (String deb in debPaths)
            GuestProc.Run("dpkg-deb", ["-x", deb, targetDir]);
    }

    private static async Task DownloadWithRetryAsync(HttpClient http, String url, String destPath, CancellationToken ct = default)
    {
        String tmp = destPath + $".{Guid.NewGuid():N}.tmp";
        for (Int32 attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                using HttpResponseMessage resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
                resp.EnsureSuccessStatusCode();
                await using (FileStream fs = File.Create(tmp))
                    await resp.Content.CopyToAsync(fs, ct);
                File.Move(tmp, destPath, overwrite: true);
                return;
            }
            catch
            {
                if (File.Exists(tmp)) try { File.Delete(tmp); } catch { }
                if (attempt == 2) throw;
                await Task.Delay(500 * (attempt + 1), ct);
            }
        }
    }

    private static void RelativizeAbsoluteSymlinks(String rootDir)
    {
        Stack<String> dirs = new();
        dirs.Push(rootDir);
        while (dirs.Count > 0)
        {
            String dp = dirs.Pop();
            foreach (String entry in Directory.EnumerateFileSystemEntries(dp))
            {
                FileInfo fi = new(entry);
                String? linkTarget = fi.LinkTarget;
                if (linkTarget is not null)
                {
                    if (linkTarget.StartsWith('/'))
                    {
                        String absInRoot = Path.Combine(rootDir, linkTarget.TrimStart('/'));
                        String rel = Path.GetRelativePath(dp, absInRoot);
                        File.Delete(entry);
                        File.CreateSymbolicLink(entry, rel);
                    }
                    continue;
                }

                if (Directory.Exists(entry))
                    dirs.Push(entry);
            }
        }
    }

    private static void AuditElfClosure(String root)
    {
        String[] searchDirs =
        [
            "/usr/lib/arm-linux-gnueabihf",
            "/lib/arm-linux-gnueabihf",
            "/usr/lib/arm-linux-gnueabihf/wpe-webkit-2.0",
            "/usr/lib",
            "/lib"
        ];

        Dictionary<String, String> known = new(StringComparer.Ordinal);
        foreach (String sd in searchDirs)
        {
            String full = root + sd;
            if (!Directory.Exists(full)) continue;
            foreach (String entry in Directory.EnumerateFileSystemEntries(full))
            {
                String fn = Path.GetFileName(entry);
                if (!known.ContainsKey(fn)) known[fn] = entry;
            }
        }

        String[] seeds =
        [
            root + "/usr/local/bin/wpo-wpe-bridge",
            root + "/usr/lib/arm-linux-gnueabihf/wpe-webkit-2.0/WPEWebProcess",
            root + "/usr/lib/arm-linux-gnueabihf/wpe-webkit-2.0/WPENetworkProcess",
            root + "/usr/lib/arm-linux-gnueabihf/libWPEBackend-fdo-1.0.so.1"
        ];

        HashSet<String> visited = new(StringComparer.Ordinal);
        Dictionary<String, List<String>> missing = new(StringComparer.Ordinal);
        Queue<String> queue = new(seeds.Where(PathExistsOrSymlink));

        while (queue.Count > 0)
        {
            String path = queue.Dequeue();
            String real = ResolveInRoot(root, path);
            if (!visited.Add(real)) continue;
            if (!File.Exists(real)) continue;

            String outTxt = GuestProc.Capture("llvm-readelf", ["-d", real]);
            foreach (Match m in NeededRegex.Matches(outTxt))
            {
                String lib = m.Groups[1].Value;
                if (known.TryGetValue(lib, out String? libPath))
                    queue.Enqueue(libPath);
                else
                {
                    if (!missing.TryGetValue(lib, out List<String>? users))
                    {
                        users = [];
                        missing[lib] = users;
                    }
                    users.Add(Path.GetFileName(path));
                }
            }
        }

        if (missing.Count > 0)
        {
            foreach ((String lib, List<String> users) in missing.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
                Console.Error.WriteLine($"MISSING DT_NEEDED: {lib} (required by {String.Join(", ", users.Take(3))})");
            throw new InvalidOperationException($"ELF DT_NEEDED audit failed with {missing.Count} missing shared libraries.");
        }

        Console.WriteLine($"ELF DT_NEEDED audit PASSED: {visited.Count} binaries/libraries verified with 0 missing deps!");
    }

    private static String ResolveInRoot(String root, String path)
    {
        String cur = path;
        for (Int32 depth = 0; depth < 16; depth++)
        {
            String? target = new FileInfo(cur).LinkTarget;
            if (target is null) return Path.GetFullPath(cur);
            cur = target.StartsWith('/')
                ? Path.Combine(root, target.TrimStart('/'))
                : Path.GetFullPath(Path.Combine(Path.GetDirectoryName(cur)!, target));
        }
        return Path.GetFullPath(cur);
    }

    private static Boolean PathExistsOrSymlink(String path) =>
        File.Exists(path) || Directory.Exists(path) || new FileInfo(path).LinkTarget is not null;

    private static void EnsureDirSymlinkIfMissing(String root, String linkName, String target)
    {
        String full = Path.Combine(root, linkName);
        if (!PathExistsOrSymlink(full))
            File.CreateSymbolicLink(full, target);
    }
}
