using System.Diagnostics;
using System.Text;

namespace WPO.Builder.Guest;

internal static class GuestProc
{
    public static readonly UTF8Encoding Utf8NoBom = new(false);

    public static Int32 RunRaw(
        String exe,
        IEnumerable<String> args,
        String? workDir = null,
        Dictionary<String, String>? env = null)
    {
        ProcessStartInfo psi = new(exe)
        {
            UseShellExecute = false,
            WorkingDirectory = workDir ?? Environment.CurrentDirectory
        };
        foreach (String a in args) psi.ArgumentList.Add(a);
        if (env is not null)
        {
            foreach ((String k, String v) in env)
                psi.Environment[k] = v;
        }

        using Process p = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start {exe}");
        p.WaitForExit();
        return p.ExitCode;
    }

    public static void Run(
        String exe,
        IEnumerable<String> args,
        String? workDir = null,
        Dictionary<String, String>? env = null,
        Boolean ignoreExitCode = false)
    {
        Int32 rc = RunRaw(exe, args, workDir, env);
        if (rc != 0 && !ignoreExitCode)
            throw new InvalidOperationException($"{exe} {String.Join(' ', args)} failed with exit code {rc}");
    }

    public static String Capture(
        String exe,
        IEnumerable<String> args,
        String? workDir = null,
        Dictionary<String, String>? env = null,
        Boolean ignoreExitCode = false)
    {
        ProcessStartInfo psi = new(exe)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = workDir ?? Environment.CurrentDirectory
        };
        foreach (String a in args) psi.ArgumentList.Add(a);
        if (env is not null)
        {
            foreach ((String k, String v) in env)
                psi.Environment[k] = v;
        }

        using Process p = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start {exe}");
        String stdout = p.StandardOutput.ReadToEnd();
        String stderr = p.StandardError.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0 && !ignoreExitCode)
            throw new InvalidOperationException($"{exe} {String.Join(' ', args)} failed (rc={p.ExitCode}):\n{stderr}");
        return stdout;
    }

    public static void EnsureDevFdLinks()
    {
        EnsureSymlink("/proc/self/fd", "/dev/fd");
        EnsureSymlink("/proc/self/fd/0", "/dev/stdin");
        EnsureSymlink("/proc/self/fd/1", "/dev/stdout");
        EnsureSymlink("/proc/self/fd/2", "/dev/stderr");
    }

    public static void EnableSwapIfPresent(String dev = "/dev/vdc")
    {
        if (!File.Exists(dev)) return;
        Run("mkswap", [dev], ignoreExitCode: true);
        Run("swapon", [dev], ignoreExitCode: true);
    }

    public static void MountTmpfs(String mountPoint, String sizeSpec)
    {
        Directory.CreateDirectory(mountPoint);
        Run("mount", ["-t", "tmpfs", "-o", $"size={sizeSpec}", "tmpfs", mountPoint]);
    }

    public static void EnsureSymlink(String target, String linkPath)
    {
        if (File.Exists(linkPath) || Directory.Exists(linkPath) || new FileInfo(linkPath).LinkTarget is not null)
        {
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(linkPath)!);
        File.CreateSymbolicLink(linkPath, target);
    }

    public static void ForceSymlink(String target, String linkPath)
    {
        try
        {
            if (new FileInfo(linkPath).LinkTarget is not null || File.Exists(linkPath))
                File.Delete(linkPath);
            else if (Directory.Exists(linkPath))
                Directory.Delete(linkPath, true);
        }
        catch { }

        Directory.CreateDirectory(Path.GetDirectoryName(linkPath)!);
        File.CreateSymbolicLink(linkPath, target);
    }

    public static void ChmodExec(String path)
    {
        if (!OperatingSystem.IsLinux() || !File.Exists(path)) return;
        File.SetUnixFileMode(
            path,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
            UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
            UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
    }

    public static void WriteLfFile(String path, String content, Boolean executable = false)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content.Replace("\r\n", "\n"), Utf8NoBom);
        if (executable) ChmodExec(path);
    }

    public static String ResolveRealPath(String path)
    {
        FileSystemInfo? target = File.ResolveLinkTarget(path, returnFinalTarget: true);
        if (target is not null) return target.FullName;
        return Path.GetFullPath(path);
    }

    public static String? FindFirstFile(String rootDir, String searchPattern)
    {
        if (!Directory.Exists(rootDir)) return null;
        return Directory.EnumerateFiles(rootDir, searchPattern, SearchOption.AllDirectories)
            .OrderBy(static p => p, StringComparer.Ordinal)
            .FirstOrDefault();
    }

    public static String? FindFirstDirectory(String rootDir, String searchPattern, SearchOption option = SearchOption.AllDirectories)
    {
        if (!Directory.Exists(rootDir)) return null;
        return Directory.EnumerateDirectories(rootDir, searchPattern, option)
            .OrderBy(static p => p, StringComparer.Ordinal)
            .FirstOrDefault();
    }

    public static void Sync() => Run("sync", [], ignoreExitCode: true);
}
