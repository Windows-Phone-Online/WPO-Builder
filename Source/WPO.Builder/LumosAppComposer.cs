using System.Text;
using System.Text.Json;

namespace WPO.Builder;

public sealed record LumosAppSpec(
    String Id,
    String Repo,
    String Url,
    String Ref,
    String Project,
    String Registrar);

public sealed record LumosAppsManifest(
    Int32 SchemaVersion,
    String SdkVersion,
    List<LumosAppSpec> Apps);

/// <summary>
/// Resolves external LUMOS-App-* repositories declared in LUMOS/apps.json (preferring sibling checkouts
/// under ../LUMOS-Apps/ or ../, or auto-cloning from GitHub) and generates MSBuild composition files
/// (apps.generated.targets + LumosAppBootstrap.Generated.cs) for both local builds and ARMv7 NativeAOT VM builds.
/// </summary>
public static class LumosAppComposer
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public static LumosAppsManifest? TryLoadManifest(String osRepoDir)
    {
        String path = Path.Combine(Path.GetFullPath(osRepoDir), "apps.json");
        if (!File.Exists(path)) return null;
        return JsonSerializer.Deserialize<LumosAppsManifest>(File.ReadAllText(path), JsonOpts);
    }

    public static String ResolveAppRepo(String osRepoDir, LumosAppSpec app, Boolean forceRemote = false)
    {
        String osFull = Path.GetFullPath(osRepoDir);
        String parentDir = Path.GetDirectoryName(osFull)!;

        if (!forceRemote)
        {
            foreach (String appsFolder in new[] { "LUMOS-Apps", "lumos-apps" })
            {
                String siblingUnderApps = Path.Combine(parentDir, appsFolder, app.Repo);
                if (Directory.Exists(siblingUnderApps))
                    return siblingUnderApps;
            }

            String siblingDirect = Path.Combine(parentDir, app.Repo);
            if (Directory.Exists(siblingDirect))
                return siblingDirect;
        }

        String cacheRoot = Path.Combine(osFull, ".wpo-cache", "apps");
        Directory.CreateDirectory(cacheRoot);
        String cached = Path.Combine(cacheRoot, app.Repo);
        if (!Directory.Exists(cached))
        {
            Console.WriteLine($"[apps] Cloning {app.Url} ({app.Ref}) -> {cached}");
            RepoResolver.RunProcess("git", ["clone", "--depth", "1", "--branch", app.Ref, app.Url, cached], cacheRoot);
        }
        return cached;
    }

    /// <summary>
    /// Generates apps.generated.targets and LumosAppBootstrap.Generated.cs inside the local LUMOS repo
    /// so `dotnet build LUMOS.slnx` compiles all external LUMOS-App-* repos cleanly.
    /// </summary>
    public static Int32 SyncLocalWorkspace(String osRepoDir, Boolean forceRemote = false)
    {
        String osFull = Path.GetFullPath(osRepoDir);
        LumosAppsManifest? manifest = TryLoadManifest(osFull);
        if (manifest is null || manifest.Apps.Count == 0)
        {
            Console.WriteLine("[apps] No apps.json entries found; skipping app composition.");
            return 0;
        }

        List<(LumosAppSpec Spec, String CsprojRelOrFull)> resolved = [];
        foreach (LumosAppSpec app in manifest.Apps)
        {
            String repoPath = ResolveAppRepo(osFull, app, forceRemote);
            String csproj = Path.Combine(repoPath, app.Project.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(csproj))
                throw new FileNotFoundException($"Missing app project for '{app.Id}': {csproj}");
            resolved.Add((app, csproj.Replace('\\', '/')));
        }

        WriteCompositionFiles(osFull, resolved);
        Console.WriteLine($"[apps] Composed {resolved.Count} standalone LUMOS-App-* repositories into {osFull}");
        return resolved.Count;
    }

    /// <summary>
    /// Stages a completely self-contained LUMOS + LUMOS.Sdk + ExternalApps source tree ready to be
    /// packed into wpo-os-source.tar and cross-compiled into a single ARMv7 NativeAOT lumos-shell binary.
    /// </summary>
    public static Int32 PrepareVmSourceDirectory(String osRepoDir, String vmSrcRoot, Boolean forceRemote = false)
    {
        String osFull = Path.GetFullPath(osRepoDir);
        if (Directory.Exists(vmSrcRoot)) Directory.Delete(vmSrcRoot, true);
        Directory.CreateDirectory(vmSrcRoot);

        // Copy core LUMOS build files & projects (excluding generated local absolute-path files)
        String[] coreFiles = ["Directory.Build.props", "global.json"];
        foreach (String f in coreFiles)
        {
            String src = Path.Combine(osFull, f);
            if (File.Exists(src)) File.Copy(src, Path.Combine(vmSrcRoot, f), true);
        }

        String[] coreDirs = ["Source/LUMOS.UI", "Source/LUMOS.Core", "Source/LUMOS.Sdk", "Source/LUMOS.Shell"];
        HashSet<String> skipDirs = new([".git", "bin", "obj", ".vs", "artifacts"], StringComparer.OrdinalIgnoreCase);
        foreach (String rel in coreDirs)
        {
            CopyFilteredDirectory(
                Path.Combine(osFull, rel.Replace('/', Path.DirectorySeparatorChar)),
                Path.Combine(vmSrcRoot, rel.Replace('/', Path.DirectorySeparatorChar)),
                skipDirs,
                skipFiles: ["LumosAppBootstrap.Generated.cs"]);
        }

        LumosAppsManifest? manifest = TryLoadManifest(osFull);
        if (manifest is null || manifest.Apps.Count == 0)
            return 0;

        // Ensure NuGet Restore & MSBuild inside the VM both resolve $(LumosSdkProject) identically
        // without AdditionalProperties graph bifurcation on LUMOS.Sdk / LUMOS.UI.
        String extDir = Path.Combine(vmSrcRoot, "ExternalApps");
        Directory.CreateDirectory(extDir);
        File.WriteAllText(
            Path.Combine(extDir, "Directory.Build.props"),
            """
            <Project>
              <PropertyGroup>
                <LumosSdkProject>$(MSBuildThisFileDirectory)../Source/LUMOS.Sdk/LUMOS.Sdk.csproj</LumosSdkProject>
              </PropertyGroup>
              <Import Project="$([MSBuild]::GetPathOfFileAbove('Directory.Build.props', '$(MSBuildThisFileDirectory)../'))" />
            </Project>
            """,
            new UTF8Encoding(false));

        List<(LumosAppSpec Spec, String CsprojRef)> vmApps = [];
        foreach (LumosAppSpec app in manifest.Apps)
        {
            String repoPath = ResolveAppRepo(osFull, app, forceRemote);
            String appSrc = Path.Combine(repoPath, "Source");
            if (!Directory.Exists(appSrc))
                throw new DirectoryNotFoundException($"Missing Source directory in {repoPath}");

            String destAppDir = Path.Combine(vmSrcRoot, "ExternalApps", app.Repo, "Source");
            CopyFilteredDirectory(appSrc, destAppDir, skipDirs, skipFiles: []);

            String csprojInVm = $"$(MSBuildThisFileDirectory)ExternalApps/{app.Repo}/{app.Project.Replace('\\', '/')}";
            vmApps.Add((app, csprojInVm));
        }

        WriteCompositionFiles(vmSrcRoot, vmApps);
        Console.WriteLine($"[apps] Staged {vmApps.Count} external LUMOS-App-* repos for ARMv7 NativeAOT build.");
        return vmApps.Count;
    }

    private static void WriteCompositionFiles(String lumosRoot, List<(LumosAppSpec Spec, String CsprojRef)> apps)
    {
        StringBuilder targets = new();
        targets.AppendLine("<Project>");
        targets.AppendLine("  <!-- Auto-generated from apps.json by WPO-Builder — do not commit -->");
        targets.AppendLine("  <ItemGroup>");
        foreach ((LumosAppSpec _, String csproj) in apps)
        {
            targets.AppendLine($"    <ProjectReference Include=\"{csproj}\" />");
        }
        targets.AppendLine("  </ItemGroup>");
        targets.AppendLine("</Project>");
        File.WriteAllText(Path.Combine(lumosRoot, "apps.generated.targets"), targets.ToString(), new UTF8Encoding(false));

        StringBuilder boot = new();
        boot.AppendLine("// Auto-generated from apps.json by WPO-Builder — do not commit");
        boot.AppendLine("namespace LUMOS.Shell;");
        boot.AppendLine();
        boot.AppendLine("internal static partial class LumosAppBootstrap");
        boot.AppendLine("{");
        boot.AppendLine("    static partial void RegisterExternalApps()");
        boot.AppendLine("    {");
        foreach ((LumosAppSpec spec, _) in apps)
        {
            boot.AppendLine($"        global::{spec.Registrar}.Register();");
        }
        boot.AppendLine("    }");
        boot.AppendLine("}");
        File.WriteAllText(
            Path.Combine(lumosRoot, "Source", "LUMOS.Shell", "LumosAppBootstrap.Generated.cs"),
            boot.ToString(),
            new UTF8Encoding(false));
    }

    private static void CopyFilteredDirectory(String src, String dst, HashSet<String> skipDirs, String[] skipFiles)
    {
        Directory.CreateDirectory(dst);
        foreach (String file in Directory.GetFiles(src))
        {
            String name = Path.GetFileName(file);
            if (skipFiles.Contains(name, StringComparer.OrdinalIgnoreCase)) continue;
            File.Copy(file, Path.Combine(dst, name), true);
        }
        foreach (String sub in Directory.GetDirectories(src))
        {
            String name = Path.GetFileName(sub);
            if (skipDirs.Contains(name)) continue;
            CopyFilteredDirectory(sub, Path.Combine(dst, name), skipDirs, skipFiles);
        }
    }
}
