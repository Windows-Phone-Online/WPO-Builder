using System.Diagnostics;
using System.Security.Cryptography;

namespace WPO.Builder;

/// <summary>
/// Resolves pinned dependency repositories (preferring local sibling checkouts, or auto-cloning
/// pinned git URLs/refs into .wpo-cache/repos/) and locates host build toolchains cross-platform.
/// </summary>
public static class RepoResolver
{
    public static String ResolveRepo(String deviceDir, RepoPin pin, String? explicitOverride = null, Boolean forceRemote = false)
    {
        if (!String.IsNullOrWhiteSpace(explicitOverride))
        {
            String p = Path.GetFullPath(explicitOverride);
            if (!Directory.Exists(p)) throw new DirectoryNotFoundException($"Override repo not found: {p}");
            return p;
        }

        String parentDir = Path.GetDirectoryName(Path.GetFullPath(deviceDir))!;
        if (!forceRemote)
        {
            String siblingName = pin.LocalSibling ?? pin.Name;
            String sibling = Path.Combine(parentDir, siblingName);
            if (Directory.Exists(sibling))
            {
                Console.WriteLine($"[repo] Using local sibling {pin.Name} -> {sibling}");
                return sibling;
            }
        }

        String cacheRoot = Path.Combine(Path.GetFullPath(deviceDir), ".wpo-cache", "repos");
        Directory.CreateDirectory(cacheRoot);
        String target = Path.Combine(cacheRoot, pin.Name);
        if (!Directory.Exists(target))
        {
            Console.WriteLine($"[repo] Cloning {pin.Url} ({pin.Ref}) -> {target}");
            RunProcess("git", ["clone", "--depth", "1", "--branch", pin.Ref, pin.Url, target], cacheRoot);
        }
        else
        {
            Console.WriteLine($"[repo] Using cached {pin.Name} -> {target}");
        }
        return target;
    }

    public static String FindToolsRoot(String startDir)
    {
        String? env = Environment.GetEnvironmentVariable("WPO_TOOLS_DIR");
        if (!String.IsNullOrWhiteSpace(env) && Directory.Exists(env))
            return Path.GetFullPath(env);

        String? cur = Path.GetFullPath(startDir);
        for (Int32 i = 0; i < 4 && cur is not null; i++)
        {
            String candidate = Path.Combine(cur, "Tools");
            if (Directory.Exists(candidate)) return candidate;
            cur = Path.GetDirectoryName(cur);
        }
        return Path.Combine(Path.GetDirectoryName(Path.GetFullPath(startDir))!, "Tools");
    }

    public static String FindToolExecutable(String toolsRoot, String relativeUnderTools, String systemFallbackName)
    {
        String ext = OperatingSystem.IsWindows() ? ".exe" : String.Empty;
        String local = Path.Combine(toolsRoot, relativeUnderTools.Replace('/', Path.DirectorySeparatorChar) + ext);
        if (File.Exists(local)) return local;
        return systemFallbackName + ext;
    }

    public static async Task<String> EnsureDownloadedFileAsync(String url, String destPath, String? expectedSha256 = null)
    {
        String full = Path.GetFullPath(destPath);
        if (File.Exists(full))
        {
            if (String.IsNullOrWhiteSpace(expectedSha256))
                return full;
            if (String.Equals(FirmwareExtractor.Sha256File(full), expectedSha256, StringComparison.OrdinalIgnoreCase))
                return full;
            File.Delete(full);
        }

        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        Console.WriteLine($"[fetch] Downloading {url}...");
        using HttpClient http = new() { Timeout = TimeSpan.FromMinutes(15) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("WPO-Builder/1.0");
        using HttpResponseMessage resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
        resp.EnsureSuccessStatusCode();
        String part = full + ".partial";
        await using (Stream src = await resp.Content.ReadAsStreamAsync())
        await using (FileStream dst = File.Create(part))
            await src.CopyToAsync(dst);

        if (!String.IsNullOrWhiteSpace(expectedSha256))
        {
            String actual = FirmwareExtractor.Sha256File(part);
            if (!String.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(part);
                throw new InvalidDataException($"SHA-256 mismatch for {url}: expected {expectedSha256}, got {actual}");
            }
        }
        File.Move(part, full, overwrite: true);
        return full;
    }

    public static String RunProcess(String fileName, IReadOnlyList<String> args, String? workingDir = null, Boolean captureOutput = false)
    {
        ProcessStartInfo psi = new()
        {
            FileName = fileName,
            WorkingDirectory = workingDir ?? Environment.CurrentDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = captureOutput,
            RedirectStandardError = captureOutput
        };
        foreach (String a in args) psi.ArgumentList.Add(a);

        using Process proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to launch {fileName}");
        String stdout = String.Empty;
        String stderr = String.Empty;
        if (captureOutput)
        {
            stdout = proc.StandardOutput.ReadToEnd();
            stderr = proc.StandardError.ReadToEnd();
        }
        proc.WaitForExit();
        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"{fileName} exited with code {proc.ExitCode}{(String.IsNullOrWhiteSpace(stderr) ? "" : $":\n{stderr}")}");
        return stdout;
    }
}
