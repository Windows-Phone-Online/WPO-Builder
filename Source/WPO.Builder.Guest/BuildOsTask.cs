using System.Text.RegularExpressions;

namespace WPO.Builder.Guest;

internal static class BuildOsTask
{
    private const String BootlinTarball = "armv7-eabihf--glibc--stable-2024.05-1.tar.xz";
    private const String BootlinUrl = $"https://toolchains.bootlin.com/downloads/releases/toolchains/armv7-eabihf/tarballs/{BootlinTarball}";
    private const String DotnetSdkVersion = "11.0.100-rc.3.26522.148";
    private const String DotnetSdkUrl = $"https://builds.dotnet.microsoft.com/dotnet/Sdk/{DotnetSdkVersion}/dotnet-sdk-{DotnetSdkVersion}-linux-x64.tar.gz";

    private static readonly Regex GlibcRegex = new(@"GLIBC_(\d+)\.(\d+)", RegexOptions.Compiled);

    public static async Task RunAsync()
    {
        Console.WriteLine("=== [LUMOS .NET 11 NativeAOT PURE C# Cross-Builder] ===");
        GuestProc.EnsureDevFdLinks();
        GuestProc.EnableSwapIfPresent();
        GuestProc.MountTmpfs("/mnt/work", "6G");

        foreach (String d in new[] { "/mnt/work/out", "/mnt/work/dotnet", "/mnt/work/src-wpo", "/mnt/work/tc", "/mnt/work/rootfs" })
            Directory.CreateDirectory(d);

        GuestProc.Run("xbps-install", ["-Syu", "xbps"], ignoreExitCode: true);
        GuestProc.Run("xbps-install", [
            "-Sy", "ca-certificates", "curl", "file", "freetype", "icu", "openssl",
            "squashfs-tools", "tar", "wget", "xz", "zlib", "zstd"
        ]);
        GuestProc.Run("update-ca-certificates", ["--fresh"], ignoreExitCode: true);

        using HttpClient http = new() { Timeout = TimeSpan.FromMinutes(5) };

        Console.WriteLine("=== [1/5] Fetching pinned Bootlin ARMv7 hard-float glibc 2.39 toolchain ===");
        String tcTar = Path.Combine("/mnt/work/tc", BootlinTarball);
        await DownloadFileAsync(http, BootlinUrl, tcTar);
        GuestProc.Run("tar", ["-xf", tcTar, "-C", "/mnt/work/tc"]);
        String tcDir = GuestProc.FindFirstDirectory("/mnt/work/tc", "*", SearchOption.TopDirectoryOnly)
            ?? throw new DirectoryNotFoundException("Extracted Bootlin toolchain directory not found.");
        String brSysroot = GuestProc.FindFirstDirectory(tcDir, "sysroot")
            ?? throw new DirectoryNotFoundException("Bootlin sysroot directory not found.");
        String armGcc = GuestProc.FindFirstFile(Path.Combine(tcDir, "bin"), "arm-*-linux-gnueabihf-gcc")
            ?? throw new FileNotFoundException("Bootlin ARMv7 gcc not found.");
        String armObjcopy = GuestProc.FindFirstFile(Path.Combine(tcDir, "bin"), "arm-*-linux-gnueabihf-objcopy")
            ?? throw new FileNotFoundException("Bootlin ARMv7 objcopy not found.");
        String armReadelf = GuestProc.FindFirstFile(Path.Combine(tcDir, "bin"), "arm-*-linux-gnueabihf-readelf")
            ?? throw new FileNotFoundException("Bootlin ARMv7 readelf not found.");

        // Zero-shell CppCompilerAndLinker wrapper: symlink /tmp/wpo-arm-cc -> wpo-guest!
        String guestExe = Environment.ProcessPath ?? "/work/src/wpo-guest";
        GuestProc.ForceSymlink(guestExe, "/tmp/wpo-arm-cc");

        Console.WriteLine($"=== [2/5] Installing .NET {DotnetSdkVersion} Linux x64 SDK (direct tarball, zero shell installer) ===");
        String sdkTar = "/tmp/dotnet-sdk.tar.gz";
        await DownloadFileAsync(http, DotnetSdkUrl, sdkTar);
        GuestProc.Run("tar", ["-xzf", sdkTar, "-C", "/mnt/work/dotnet"]);
        File.Delete(sdkTar);

        Dictionary<String, String> dotnetEnv = new()
        {
            ["DOTNET_ROOT"] = "/mnt/work/dotnet",
            ["PATH"] = $"/mnt/work/dotnet:{Environment.GetEnvironmentVariable("PATH")}",
            ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
            ["DOTNET_SYSTEM_GLOBALIZATION_INVARIANT"] = "1",
            ["WPO_ARM_GCC"] = armGcc
        };
        String dotnetExe = "/mnt/work/dotnet/dotnet";

        Console.WriteLine("=== [3/5] Verifying ARMv7 EABI ABI & Cross-Compiling Pure .NET 11 NativeAOT LUMOS.Shell ===");
        GuestProc.WriteLfFile("/tmp/check_alsa_abi.c", AbiCheckSource);
        GuestProc.Run(armGcc, [$"--sysroot={brSysroot}", "-fsyntax-only", "/tmp/check_alsa_abi.c"]);
        Console.WriteLine("ARMv7 EABI ALSA + V4L2 + MediaController ioctl ABI _Static_assert verified 100%!");

        GuestProc.Run("tar", ["-xf", "/work/src/wpo-os-source.tar", "-C", "/mnt/work/src-wpo"]);

        GuestProc.Run(dotnetExe, [
            "publish", "/mnt/work/src-wpo/Source/LUMOS.Shell/LUMOS.Shell.csproj",
            "-c", "Release",
            "-r", "linux-arm",
            "-p:PublishAot=true",
            "-p:CppCompilerAndLinker=/tmp/wpo-arm-cc",
            $"-p:ObjCopyName={armObjcopy}",
            $"-p:SysRoot={brSysroot}",
            "-p:StripSymbols=true",
            "-o", "/mnt/work/out/lumos-lite"
        ], env: dotnetEnv);

        String shellBin = "/mnt/work/out/lumos-lite/lumos-shell";
        GuestProc.Run("file", [shellBin]);
        Console.WriteLine($"  lumos-shell size: {new FileInfo(shellBin).Length} B");

        String symVer = GuestProc.Capture(armReadelf, ["-V", shellBin]);
        SortedSet<String> glibcVers = new(StringComparer.Ordinal);
        foreach (Match m in GlibcRegex.Matches(symVer))
        {
            Int32 major = Int32.Parse(m.Groups[1].Value);
            Int32 minor = Int32.Parse(m.Groups[2].Value);
            glibcVers.Add($"GLIBC_{major}.{minor}");
            if (major > 2 || (major == 2 && minor >= 40))
                throw new InvalidOperationException($"ERROR: lumos-shell requires GLIBC_{major}.{minor} which is newer than target rootfs!");
        }
        Console.WriteLine($"lumos-shell GLIBC symbol versions: {String.Join(' ', glibcVers)}");

        Console.WriteLine("=== [4/5] Staging Pure .NET 11 LUMOS RootFS + Standalone Apps + Assets ===");
        GuestProc.Run("tar", ["--zstd", "--strip-components=1", "-xf", "/work/src/wpo-br-target-v11.tar.zst", "-C", "/mnt/work/rootfs"]);

        const String rootfs = "/mnt/work/rootfs";
        Directory.CreateDirectory(Path.Combine(rootfs, "etc/ssl/certs"));
        if (!File.Exists("/etc/ssl/certs/ca-certificates.crt"))
            throw new FileNotFoundException("/etc/ssl/certs/ca-certificates.crt missing in builder VM!");
        File.Copy("/etc/ssl/certs/ca-certificates.crt", Path.Combine(rootfs, "etc/ssl/certs/ca-certificates.crt"), true);
        File.Copy("/etc/ssl/certs/ca-certificates.crt", Path.Combine(rootfs, "etc/ssl/cert.pem"), true);
        File.Copy("/etc/ssl/certs/ca-certificates.crt", Path.Combine(rootfs, "etc/ssl/certs/ca-bundle.crt"), true);

        // Clean any legacy bloat from base target tarball
        String optWpoBin = Path.Combine(rootfs, "opt/wpo/bin");
        if (Directory.Exists(optWpoBin))
        {
            foreach (String f in Directory.GetFileSystemEntries(optWpoBin))
            {
                String n = Path.GetFileName(f);
                if (n is "lumos-ui" or "WPO-OS-Shell" ||
                    n.StartsWith("libSkiaSharp.so", StringComparison.Ordinal) ||
                    n.StartsWith("libHarfBuzzSharp.so", StringComparison.Ordinal) ||
                    n.StartsWith("libAvalonia", StringComparison.Ordinal) ||
                    n.StartsWith("WPO.OS.Shell", StringComparison.Ordinal))
                {
                    if (Directory.Exists(f) && new DirectoryInfo(f).LinkTarget is null) Directory.Delete(f, true);
                    else File.Delete(f);
                }
            }
        }

        // NetSurf font path + Choices
        Directory.CreateDirectory(Path.Combine(rootfs, "usr/share/fonts/truetype"));
        GuestProc.ForceSymlink("/usr/share/fonts/dejavu", Path.Combine(rootfs, "usr/share/fonts/truetype/dejavu"));
        const String nsChoices = "fb_toolbar_size:56\nfb_furniture_size:28\nfb_osk:1\nfont_size:220\nfont_min_size:140\nhomepage_url:file:///opt/lumos/start.html\n";
        GuestProc.WriteLfFile(Path.Combine(rootfs, "root/.netsurf/Choices"), nsChoices);
        GuestProc.WriteLfFile(Path.Combine(rootfs, "etc/netsurf/Choices"), nsChoices);

        foreach (String sub in new[] { "opt/lumos/bin", "opt/lumos/images", "opt/lumos/fonts", "opt/lumos/media", "opt/lumos/apps", "opt/wpo/bin" })
            Directory.CreateDirectory(Path.Combine(rootfs, sub));

        String installedShell = Path.Combine(rootfs, "opt/lumos/bin/lumos-shell");
        File.Copy(shellBin, installedShell, true);
        GuestProc.ChmodExec(installedShell);

        GuestProc.Run("tar", ["-xf", "/work/src/lumos-assets.tar", "-C", Path.Combine(rootfs, "opt/lumos")]);

        // Stage standalone app launchers + app.cfg manifests
        String appsDir = Path.Combine(rootfs, "opt/lumos/apps");
        if (Directory.Exists(appsDir)) Directory.Delete(appsDir, true);
        Directory.CreateDirectory(appsDir);

        (String Id, String Name, String Perms)[] apps =
        [
            ("browser",    "Browser",    "hardware.network"),
            ("calendar",   "Calendar",   "hardware.network"),
            ("camera",     "Camera",     "hardware.camera,storage.media"),
            ("settings",   "Settings",   "hardware.backlight,hardware.network,system.process"),
            ("music",      "Music",      "hardware.audio,storage.media"),
            ("photos",     "Photos",     "storage.media"),
            ("radio",      "FM Radio",   "hardware.fm_radio,hardware.audio"),
            ("notes",      "Notes",      "storage.files"),
            ("people",     "People",     "storage.files"),
            ("compass",    "Compass",    ""),
            ("recorder",   "Recorder",   "hardware.audio,storage.media"),
            ("weather",    "Weather",    "hardware.network"),
            ("maps",       "Maps",       "hardware.network,storage.files"),
            ("calculator", "Calculator", ""),
            ("tasks",      "Tasks",      "storage.files"),
            ("clock",      "Clock",      "hardware.audio"),
            ("files",      "Files",      "storage.files,storage.media"),
            ("terminal",   "Terminal",   "storage.files,system.process"),
            ("battery",    "Battery",    ""),
            ("messenger",  "Messenger",  "hardware.network,storage.files"),
            ("video",      "Video",      "hardware.audio,storage.media"),
            ("mail",       "Mail",       "hardware.network,storage.files"),
            ("marketplace","Marketplace","hardware.network,storage.files")
        ];

        foreach ((String id, String name, String perms) in apps)
        {
            String appDir = Path.Combine(appsDir, id);
            Directory.CreateDirectory(appDir);
            GuestProc.WriteLfFile(
                Path.Combine(appDir, $"lumos-{id}"),
                $"#!/bin/sh\nexport DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1\nexport SSL_CERT_FILE=/etc/ssl/certs/ca-certificates.crt\nexport SSL_CERT_DIR=/etc/ssl/certs\nexport LD_LIBRARY_PATH=/opt/lumos/bin:/usr/lib:/lib\nif [ \"$#\" -gt 0 ]; then\n    exec /opt/lumos/bin/lumos-shell \"$@\"\nfi\nexec /opt/lumos/bin/lumos-shell --app \"{id}\"\n",
                executable: true);
            GuestProc.WriteLfFile(
                Path.Combine(appDir, "app.cfg"),
                $"id={id}\nname={name}\nexec=/opt/lumos/apps/{id}/lumos-{id}\npermissions={perms}\nruntime=LUMOS 1.0\n");
        }

        GuestProc.WriteLfFile(Path.Combine(rootfs, "opt/lumos/start.html"), StartHtml);
        GuestProc.WriteLfFile(Path.Combine(rootfs, "opt/lumos/weekend.html"), WeekendHtml);
        GuestProc.WriteLfFile(Path.Combine(rootfs, "opt/lumos/perm_denied.html"), PermDeniedHtml);

        // On-device runtime launchers (stored inside target rootfs image, never as build scripts in Git)
        GuestProc.WriteLfFile(Path.Combine(rootfs, "opt/wpo/bin/wpo-wpe-start"), WpeStartScript, executable: true);
        GuestProc.WriteLfFile(Path.Combine(rootfs, "opt/wpo/bin/wpo-wpe-stop"), WpeStopScript, executable: true);
        GuestProc.WriteLfFile(Path.Combine(rootfs, "opt/wpo/bin/wpo-session"), WpoSessionScript, executable: true);

        Console.WriteLine("=== [4.5/5] Rendering 1080x1920 & 1280x720 LUMOS shell verification snapshots ===");
        Directory.CreateDirectory("/mnt/work/out/snapshots");
        Directory.CreateDirectory("/data/lumos");
        Directory.CreateDirectory("/usr/share/fonts");
        Directory.CreateDirectory("/run");
        GuestProc.WriteLfFile("/run/wpo-location.cfg", "51.7147,4.2797,12,GPS,4,0,0,9\n");
        GuestProc.ForceSymlink(Path.Combine(rootfs, "opt/lumos"), "/opt/lumos");
        GuestProc.ForceSymlink(Path.Combine(rootfs, "usr/share/fonts/dejavu"), "/usr/share/fonts/dejavu");

        Int32 snapBuildRc = GuestProc.RunRaw(
            dotnetExe,
            ["build", "/mnt/work/src-wpo/Source/LUMOS.Shell/LUMOS.Shell.csproj", "-c", "Release", "-o", "/mnt/work/x64snap"],
            env: dotnetEnv);
        String snapDll = "/mnt/work/x64snap/lumos-shell.dll";
        if (snapBuildRc == 0 && File.Exists(snapDll))
        {
            (String Target, String FileName, String[] Extra)[] snaps =
            [
                // Mosaic smartphone views
                ("today:showcase",             "phone-start.png",           []),
                ("today:showcase",             "phone-start-dark.png",      ["--dark"]),
                ("today:wallpaper",            "mosaic-wallpaper.png",      ["--dark"]),
                ("shade",                      "phone-shade.png",           []),
                ("allapps",                    "phone-allapps.png",         []),
                ("settings:personalization",   "phone-personalization.png", []),
                ("settings:presentation",      "phone-presentation.png",    []),
                // Aura smartphone views
                ("aura:home",                  "aura-home.png",             ["--dark"]),
                ("aura:wallpaper",             "aura-wallpaper.png",        ["--dark"]),
                ("aura:allapps",               "aura-allapps.png",          ["--dark"]),
                ("aura:shade",                 "aura-shade.png",            ["--dark"]),
                ("aura:lock",                  "aura-lock.png",             ["--dark"]),
                ("aura:timeline",              "aura-timeline.png",         ["--dark"]),
                ("aura:app:settings",          "aura-settings.png",         ["--dark"]),
                ("aura:app:messenger",         "aura-messenger.png",        ["--dark"]),
                // Mosaic & Aura desktop views
                ("desktop:showcase",           "desk-start.png",            ["--dark"]),
                ("desktop:showcase-edit",      "desk-edit.png",             ["--dark"]),
                ("desktop:showcase-top",       "desk-top.png",              ["--dark"]),
                ("desktop:showcase-bottom",    "desk-bottom.png",           ["--dark"]),
                ("desktop:showcase-split",     "desk-split.png",            ["--dark"]),
                ("desktop:showcase-allapps",   "desk-allapps.png",          ["--dark"]),
                ("desktop:aura",               "desk-aura.png",             ["--dark"]),
                // All 21 standalone apps
                ("battery",                    "phone-battery.png",         []),
                ("browser",                    "phone-browser.png",         ["--wait", "400"]),
                ("calculator",                 "phone-calculator.png",      ["--dark"]),
                ("calendar",                   "phone-calendar.png",        []),
                ("camera",                     "phone-camera.png",          ["--dark"]),
                ("clock",                      "phone-clock.png",           ["--dark"]),
                ("compass",                    "phone-compass.png",         ["--dark"]),
                ("files",                      "phone-files.png",           []),
                ("mail",                       "phone-mail.png",            []),
                ("maps",                       "phone-maps.png",            ["--wait", "2400"]),
                ("marketplace",                "phone-marketplace.png",     []),
                ("messenger",                  "phone-messenger.png",       []),
                ("music",                      "phone-music.png",           ["--dark"]),
                ("notes",                      "phone-notes.png",           []),
                ("people",                     "phone-people.png",          []),
                ("photos",                     "phone-photos.png",          ["--dark"]),
                ("radio",                      "phone-radio.png",           ["--dark"]),
                ("recorder",                   "phone-recorder.png",        []),
                ("tasks",                      "phone-tasks.png",           []),
                ("terminal",                   "phone-terminal.png",        ["--dark"]),
                ("video",                      "phone-video.png",           ["--dark"]),
                ("weather",                    "phone-weather.png",         ["--wait", "2200"])
            ];
            foreach ((String target, String fileName, String[] extra) in snaps)
            {
                List<String> sArgs = [snapDll, "--snapshot", target, Path.Combine("/mnt/work/out/snapshots", fileName), .. extra];
                GuestProc.Run(dotnetExe, sArgs, env: dotnetEnv, ignoreExitCode: true);
            }
        }
        try { File.Delete("/run/wpo-location.cfg"); } catch { }
        try { File.Delete("/opt/lumos"); } catch { }
        try { File.Delete("/usr/share/fonts/dejavu"); } catch { }

        Console.WriteLine("=== [5/5] Packing lean Avalonia-free wpo-os.squashfs ===");
        GuestProc.Run("mksquashfs", [
            rootfs, "/mnt/work/out/wpo-os.squashfs",
            "-comp", "zstd", "-Xcompression-level", "15", "-noappend", "-all-root"
        ]);
        Console.WriteLine($"  Packed wpo-os.squashfs ({new FileInfo("/mnt/work/out/wpo-os.squashfs").Length} B)");

        GuestProc.Run("tar", ["-cf", "/dev/vdb", "-C", "/mnt/work/out", "wpo-os.squashfs", "lumos-lite", "snapshots"]);
        GuestProc.Sync();
        Console.WriteLine("=== [LUMOS .NET 11 NativeAOT] SUCCESS ===");
    }

    private static async Task DownloadFileAsync(HttpClient http, String url, String destPath)
    {
        for (Int32 attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                using HttpResponseMessage resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
                resp.EnsureSuccessStatusCode();
                await using FileStream fs = File.Create(destPath);
                await resp.Content.CopyToAsync(fs);
                return;
            }
            catch
            {
                if (attempt == 2) throw;
                await Task.Delay(1000 * (attempt + 1));
            }
        }
    }

    private const String AbiCheckSource = """
#include <stddef.h>
#include <sys/ioctl.h>
#include <sound/asound.h>
#include <linux/videodev2.h>
#include <linux/v4l2-subdev.h>
#include <linux/media.h>
_Static_assert(sizeof(struct snd_ctl_elem_id) == 64, "snd_ctl_elem_id");
_Static_assert(sizeof(struct snd_ctl_elem_info) == 272, "snd_ctl_elem_info");
_Static_assert(sizeof(struct snd_ctl_elem_value) == 712, "snd_ctl_elem_value");
_Static_assert(offsetof(struct snd_ctl_elem_value, value) == 72, "snd_ctl_elem_value.value");
_Static_assert(sizeof(struct snd_pcm_hw_params) == 604, "snd_pcm_hw_params");
_Static_assert(sizeof(struct snd_pcm_sw_params) == 104, "snd_pcm_sw_params");
_Static_assert(sizeof(struct snd_xferi) == 12, "snd_xferi");
_Static_assert(SNDRV_CTL_IOCTL_ELEM_INFO == 0xC1105511U, "ELEM_INFO");
_Static_assert(SNDRV_CTL_IOCTL_ELEM_WRITE == 0xC2C85513U, "ELEM_WRITE");
_Static_assert(SNDRV_PCM_IOCTL_HW_PARAMS == 0xC25C4111U, "HW_PARAMS");
_Static_assert(SNDRV_PCM_IOCTL_SW_PARAMS == 0xC0684113U, "SW_PARAMS");
_Static_assert(SNDRV_PCM_IOCTL_PREPARE == 0x00004140U, "PREPARE");
_Static_assert(SNDRV_PCM_IOCTL_DROP == 0x00004143U, "DROP");
_Static_assert(SNDRV_PCM_IOCTL_DRAIN == 0x00004144U, "DRAIN");
_Static_assert(SNDRV_PCM_IOCTL_WRITEI_FRAMES == 0x400C4150U, "WRITEI_FRAMES");
_Static_assert(SNDRV_PCM_IOCTL_READI_FRAMES == 0x800C4151U, "READI_FRAMES");
_Static_assert(sizeof(struct media_entity_desc) == 256, "media_entity_desc");
_Static_assert(offsetof(struct media_entity_desc, dev.major) == 72, "media_entity_desc.dev.major");
_Static_assert(sizeof(struct media_pad_desc) == 20, "media_pad_desc");
_Static_assert(sizeof(struct media_link_desc) == 52, "media_link_desc");
_Static_assert(sizeof(struct media_links_enum) == 28, "media_links_enum");
_Static_assert(sizeof(struct v4l2_mbus_framefmt) == 48, "v4l2_mbus_framefmt");
_Static_assert(sizeof(struct v4l2_subdev_format) == 88, "v4l2_subdev_format");
_Static_assert(sizeof(struct v4l2_subdev_selection) == 64, "v4l2_subdev_selection");
_Static_assert(sizeof(struct v4l2_capability) == 104, "v4l2_capability");
_Static_assert(sizeof(struct v4l2_plane_pix_format) == 20, "v4l2_plane_pix_format");
_Static_assert(sizeof(struct v4l2_pix_format_mplane) == 192, "v4l2_pix_format_mplane");
_Static_assert(sizeof(struct v4l2_format) == 204, "v4l2_format");
_Static_assert(offsetof(struct v4l2_format, fmt.pix_mp) == 4, "v4l2_format.fmt.pix_mp");
_Static_assert(sizeof(struct v4l2_requestbuffers) == 20, "v4l2_requestbuffers");
_Static_assert(sizeof(struct v4l2_plane) == 60, "v4l2_plane");
_Static_assert(sizeof(struct v4l2_buffer) == 68, "v4l2_buffer");
_Static_assert(offsetof(struct v4l2_buffer, m.planes) == 52, "v4l2_buffer.m.planes");
_Static_assert(offsetof(struct v4l2_buffer, length) == 56, "v4l2_buffer.length");
_Static_assert(sizeof(struct v4l2_control) == 8, "v4l2_control");
_Static_assert(sizeof(struct v4l2_queryctrl) == 68, "v4l2_queryctrl");
_Static_assert(V4L2_PIX_FMT_SBGGR10P == 0x41414270U, "SBGGR10P");
_Static_assert(V4L2_PIX_FMT_SGBRG10P == 0x41414770U, "SGBRG10P");
_Static_assert(V4L2_PIX_FMT_SGRBG10P == 0x41416770U, "SGRBG10P");
_Static_assert(V4L2_PIX_FMT_SRGGB10P == 0x41415270U, "SRGGB10P");
_Static_assert(V4L2_PIX_FMT_SBGGR12P == 0x43434270U, "SBGGR12P");
_Static_assert(V4L2_PIX_FMT_SGBRG12P == 0x43434770U, "SGBRG12P");
_Static_assert(V4L2_PIX_FMT_SGRBG12P == 0x43436770U, "SGRBG12P");
_Static_assert(V4L2_PIX_FMT_SRGGB12P == 0x43435270U, "SRGGB12P");
int main(void) { return 0; }
""";

    private const String StartHtml = """
<!DOCTYPE html>
<html>
<head>
<meta charset="utf-8">
<title>LUMOS Web</title>
<style>
  body { background: #F4F2EC; color: #14171F; font-family: sans-serif; margin: 48px; }
  h1 { font-family: serif; font-size: 56px; margin: 0 0 18px 0; border-left: 8px solid #9B1650; padding-left: 20px; }
  .card { background: #ECE9E0; border-left: 6px solid #1A6B8A; padding: 26px; margin: 24px 0; }
  a { color: #1A6B8A; font-weight: bold; font-size: 28px; text-decoration: none; display: block; margin: 18px 0; }
</style>
</head>
<body>
  <h1>LUMOS</h1>
  <form action="https://lite.duckduckgo.com/lite/" method="get">
    <input type="search" name="q" placeholder="Search" />
  </form>
  <div class="card">
    <a href="https://lite.duckduckgo.com/lite/">DuckDuckGo</a>
    <a href="https://en.m.wikipedia.org/">Wikipedia</a>
    <a href="https://news.ycombinator.com/">Hacker News</a>
    <a href="file:///opt/lumos/weekend.html">Weekend Escapes</a>
  </div>
</body>
</html>
""";

    private const String WeekendHtml = """
<!DOCTYPE html>
<html>
<head>
<meta charset="utf-8">
<title>Weekend Escapes</title>
<style>
  body { background: #F4F2EC; color: #14171F; font-family: sans-serif; margin: 48px; }
  .kicker { color: #9B1650; font-weight: bold; font-size: 18px; letter-spacing: 2px; }
  h1 { font-family: serif; font-size: 58px; margin: 8px 0 14px 0; }
  .lead { font-size: 24px; color: #525765; margin-bottom: 32px; }
  .spot { background: #ECE9E0; border-left: 6px solid #9B1650; padding: 22px 26px; margin: 20px 0; }
  .spot h2 { font-family: serif; font-size: 32px; margin: 0 0 8px 0; }
  .spot p { font-size: 20px; color: #4A505D; margin: 0; line-height: 1.45; }
  a.back { display: inline-block; margin-top: 24px; color: #1A6B8A; font-weight: bold; font-size: 24px; text-decoration: none; }
</style>
</head>
<body>
  <div class="kicker">THE WEEKEND EDITION</div>
  <h1>Weekend Escapes</h1>
  <p class="lead">Five quiet mountain ridges, coastal fjords, and timber cabins within a short train ride.</p>
  <div class="spot"><h2>1. High Alpine Overlook</h2><p>Crisp cedar air, panoramic granite peaks, and twilight trails above the cloud line.</p></div>
  <div class="spot"><h2>2. Golden Valley Vineyards</h2><p>Late-afternoon sun across terraced hillsides with stone-oven bakeries along the ridge.</p></div>
  <div class="spot"><h2>3. North Fjord Lighthouse</h2><p>Salt spray, basalt sea stacks, and quiet morning ferries across deep cobalt water.</p></div>
  <div class="spot"><h2>4. Pine Ridge Observatory</h2><p>Dark-sky meadows with zero city glow and clear views across the winter constellations.</p></div>
  <div class="spot"><h2>5. Old Harbor Bookshop</h2><p>Warm coffee, timber boardwalks, and second-hand coastal maps by the pier.</p></div>
  <a class="back" href="file:///opt/lumos/start.html">&lsaquo; Back to Bookmarks</a>
</body>
</html>
""";

    private const String PermDeniedHtml = """
<!DOCTYPE html>
<html>
<head>
<meta charset="utf-8">
<title>Permission Required</title>
<style>
  body { background: #F4F2EC; color: #14171F; font-family: sans-serif; margin: 48px; }
  .card { background: #ECE9E0; border-left: 8px solid #C93B3B; padding: 28px; margin-top: 80px; }
  h1 { font-family: serif; font-size: 44px; margin-top: 0; }
  p { font-size: 22px; color: #525765; }
</style>
</head>
<body>
  <div class="card">
    <h1>Permission required</h1>
    <p>Network access is disabled for Browser. Enable it in Settings &rarr; Permissions.</p>
  </div>
</body>
</html>
""";

    private const String WpeStartScript = """
#!/bin/sh
set -eu
START_URL="${1:-https://www.google.nl}"
VIEW_W="${2:-400}"
VIEW_H="${3:-640}"
SCALE="${4:-2.0}"
WPE_IMG="/data/wpo-wpe.squashfs"
WPE_ROOT="/opt/wpe"

[ -f "$WPE_IMG" ] || { echo "Missing $WPE_IMG" >&2; exit 1; }
mkdir -p "$WPE_ROOT" /dev/shm /tmp/wpe-xdg /data/lumos/wpe-data /data/lumos/wpe-cache /data/lumos/Downloads
chmod 1777 /tmp 2>/dev/null || true
chmod 0700 /tmp/wpe-xdg 2>/dev/null || true

grep -q " /dev/shm " /proc/mounts || mount -t tmpfs tmpfs /dev/shm 2>/dev/null || true

if [ ! -x "$WPE_ROOT/usr/local/bin/wpo-wpe-bridge" ]; then
    mount -t squashfs -o loop,ro "$WPE_IMG" "$WPE_ROOT" 2>/dev/null || {
        losetup /dev/loop2 "$WPE_IMG" 2>/dev/null || true
        mount -t squashfs -o ro /dev/loop2 "$WPE_ROOT"
    }
fi

bind_once() {
    SRC="$1"
    DST="$WPE_ROOT$2"
    [ -e "$SRC" ] || return 0
    grep -q " $DST " /proc/mounts || mount --bind "$SRC" "$DST"
}

grep -q " $WPE_ROOT/proc " /proc/mounts || mount -t proc proc "$WPE_ROOT/proc"
grep -q " $WPE_ROOT/sys " /proc/mounts || mount -t sysfs sysfs "$WPE_ROOT/sys"
bind_once /dev /dev
[ -d /dev/pts ] && bind_once /dev/pts /dev/pts || true
bind_once /dev/shm /dev/shm
bind_once /tmp /tmp
bind_once /run /run
bind_once /data/lumos /data/lumos

if [ -s /etc/resolv.conf ] && grep -q '^nameserver ' /etc/resolv.conf 2>/dev/null; then
    if [ ! /etc/resolv.conf -ef /tmp/resolv.conf ]; then
        cat /etc/resolv.conf > /tmp/resolv.conf
    fi
    if ! grep -q '^options ' /tmp/resolv.conf 2>/dev/null; then
        TMP_R=$(cat /tmp/resolv.conf)
        printf 'options timeout:1 attempts:2\n%s\n' "$TMP_R" > /tmp/resolv.conf
    fi
else
    printf 'options timeout:1 attempts:2\nnameserver 1.1.1.1\nnameserver 8.8.8.8\n' > /tmp/resolv.conf
fi

WPE_PID=$(cat /tmp/lumos-wpe.pid 2>/dev/null || echo 0)
if [ "$WPE_PID" -gt 1 ] 2>/dev/null && kill -0 "$WPE_PID" 2>/dev/null && [ -S /tmp/lumos-wpe.sock ]; then
    exit 0
fi

rm -f /tmp/lumos-wpe.sock /tmp/lumos-wpe.pid 2>/dev/null || true

MEM_KB=$(awk '/^MemTotal:/ {print $2; exit}' /proc/meminfo 2>/dev/null || echo 1048576)
MEM_MB=$((MEM_KB / 1024))
MALLOC_ARENAS=2
[ "$MEM_MB" -le 768 ] 2>/dev/null && MALLOC_ARENAS=1

FORCE_SHM="${WPO_WPE_FORCE_SHM:-0}"
case "${LUMOS_RENDER_BACKEND:-auto}" in
    software|cpu|sw) FORCE_SHM="1" ;;
esac

chroot "$WPE_ROOT" /usr/bin/env -i \
    PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin \
    HOME=/data/lumos/wpe-data \
    XDG_RUNTIME_DIR=/tmp/wpe-xdg \
    XDG_DATA_HOME=/data/lumos/wpe-data \
    XDG_CACHE_HOME=/data/lumos/wpe-cache \
    LC_ALL=C.UTF-8 \
    LANG=C.UTF-8 \
    SSL_CERT_FILE=/etc/ssl/certs/ca-certificates.crt \
    LD_LIBRARY_PATH=/usr/lib/arm-linux-gnueabihf:/usr/lib/arm-linux-gnueabihf/wpe-webkit-2.0:/usr/lib \
    WPE_BACKEND_LIBRARY=libWPEBackend-fdo-1.0.so.1 \
    WEBKIT_DISABLE_SANDBOX_THIS_IS_DANGEROUS=1 \
    WEBKIT_DISABLE_DMABUF_RENDERER=1 \
    GIO_USE_PROXY_RESOLVER=dummy \
    WEBKIT_NICOSIA_PAINTING_THREADS=2 \
    MALLOC_ARENA_MAX="$MALLOC_ARENAS" \
    LUMOS_RENDER_BACKEND="${LUMOS_RENDER_BACKEND:-auto}" \
    LUMOS_DRM_NODE="${LUMOS_DRM_NODE:-}" \
    WPO_WPE_FORCE_SHM="$FORCE_SHM" \
    WPO_WPE_FB=/dev/shm/lumos-wpe.fb \
    WPO_WPE_SOCK=/tmp/lumos-wpe.sock \
    WPO_WPE_DATA=/data/lumos/wpe-data \
    WPO_WPE_CACHE=/data/lumos/wpe-cache \
    /usr/local/bin/wpo-wpe-bridge "$START_URL" "$VIEW_W" "$VIEW_H" "$SCALE" \
    </dev/null >/tmp/lumos-wpe.log 2>&1 &
echo $! > /tmp/lumos-wpe.pid
exit 0
""";

    private const String WpeStopScript = """
#!/bin/sh
if [ -f /tmp/lumos-wpe.pid ]; then
    kill "$(cat /tmp/lumos-wpe.pid)" 2>/dev/null || true
    rm -f /tmp/lumos-wpe.pid
fi
killall wpo-wpe-bridge WPEWebProcess WPENetworkProcess 2>/dev/null || true
rm -f /tmp/lumos-wpe.sock /dev/shm/lumos-wpe.fb 2>/dev/null || true
exit 0
""";

    private const String WpoSessionScript = """
#!/bin/sh
set -eu
export PATH=/opt/lumos/bin:/opt/wpo/bin:/usr/local/bin:/usr/bin:/bin:/usr/sbin:/sbin
export HOME=/root
export XDG_RUNTIME_DIR=/run/wpo-xdg
export DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1
export SSL_CERT_FILE=/etc/ssl/certs/ca-certificates.crt
export SSL_CERT_DIR=/etc/ssl/certs
export LD_LIBRARY_PATH=/opt/lumos/bin:/opt/wpo/bin:/usr/lib:/lib

mkdir -p "$XDG_RUNTIME_DIR" /tmp /data/lumos /run/udev
chmod 0700 "$XDG_RUNTIME_DIR"
ip link set lo up 2>/dev/null || ifconfig lo 127.0.0.1 up 2>/dev/null || true

if [ -x /sbin/udevd ] && ! pidof udevd >/dev/null 2>&1; then
    /sbin/udevd --daemon 2>/dev/null || true
    /sbin/udevadm trigger --type=subsystems --action=add 2>/dev/null || true
    /sbin/udevadm trigger --type=devices --action=add 2>/dev/null || true
    /sbin/udevadm settle --timeout=3 2>/dev/null || true
fi

if [ -x /opt/wpo/bin/wpo-fm-daemon ] && ! pidof wpo-fm-daemon >/dev/null 2>&1; then
    /opt/wpo/bin/wpo-fm-daemon >/tmp/wpo-fm-daemon.log 2>&1 &
fi

if [ -x /data/wpo-device-init.sh ] && [ ! -f /run/wpo-device-init.done ]; then
    touch /run/wpo-device-init.done
    /data/wpo-device-init.sh >/tmp/wpo-device-init.log 2>&1 || true
fi

if [ -x /opt/lumos/bin/lumos-shell ] && [ -f "/opt/lumos/media/Horizon.wav" ] && [ ! -f /run/lumos-boot-chime.done ]; then
    touch /run/lumos-boot-chime.done
    /opt/lumos/bin/lumos-shell --boot-chime "/opt/lumos/media/Horizon.wav" 28 >/tmp/lumos-boot-chime.log 2>&1 &
fi

if [ -x /opt/lumos/bin/lumos-shell ]; then
    exec /opt/lumos/bin/lumos-shell
fi

echo "LUMOS shell binary missing!" >&2
exit 1
""";
}
