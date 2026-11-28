using System.Text.Json;
using System.Text.Json.Serialization;

namespace WPO.Builder;

public sealed record RepoPin(
    [property: JsonPropertyName("name")] String Name,
    [property: JsonPropertyName("url")] String Url,
    [property: JsonPropertyName("ref")] String Ref,
    [property: JsonPropertyName("localSibling")] String? LocalSibling = null);

public sealed record UpstreamFirmwareItem(
    [property: JsonPropertyName("url")] String Url,
    [property: JsonPropertyName("sha256")] String Sha256,
    [property: JsonPropertyName("dest")] String[] Dest);

public sealed record FfuPilRule(
    [property: JsonPropertyName("partition")] String Partition,
    [property: JsonPropertyName("fileName")] String FileName,
    [property: JsonPropertyName("pilBase")] String PilBase,
    [property: JsonPropertyName("alsoCopyRawAs")] String? AlsoCopyRawAs = null,
    [property: JsonPropertyName("optional")] Boolean Optional = false);

public sealed record FfuRawRule(
    [property: JsonPropertyName("partition")] String Partition,
    [property: JsonPropertyName("fileName")] String FileName,
    [property: JsonPropertyName("dest")] String Dest,
    [property: JsonPropertyName("optional")] Boolean Optional = false);

public sealed record FirmwareSpec(
    [property: JsonPropertyName("upstream")] UpstreamFirmwareItem[] Upstream,
    [property: JsonPropertyName("ffuPil")] FfuPilRule[] FfuPil,
    [property: JsonPropertyName("ffuRaw")] FfuRawRule[] FfuRaw);

public sealed record BootloaderSpec(
    [property: JsonPropertyName("boardHeader")] String BoardHeader,
    [property: JsonPropertyName("boardDefine")] String? BoardDefine,
    [property: JsonPropertyName("version")] String Version);

public sealed record KernelSpec(
    [property: JsonPropertyName("version")] String Version,
    [property: JsonPropertyName("tarballUrl")] String TarballUrl,
    [property: JsonPropertyName("tarballSha256")] String? TarballSha256,
    [property: JsonPropertyName("dtbName")] String DtbName,
    [property: JsonPropertyName("initramfsName")] String InitramfsName,
    [property: JsonPropertyName("fragment")] String Fragment,
    [property: JsonPropertyName("buildManifest")] String? BuildManifest = null,
    [property: JsonPropertyName("buildScript")] String? BuildScript = null);

public sealed record ImageSpec(
    [property: JsonPropertyName("sizeMiB")] Int32 SizeMiB,
    [property: JsonPropertyName("verifyExpandBytes")] Int64 VerifyExpandBytes,
    [property: JsonPropertyName("bootLogo")] String BootLogo,
    [property: JsonPropertyName("bootLogoExpectedBytes")] Int64 BootLogoExpectedBytes,
    [property: JsonPropertyName("extlinuxConf")] String ExtlinuxConf,
    [property: JsonPropertyName("bootCfg")] String BootCfg,
    [property: JsonPropertyName("deviceInitHook")] String? DeviceInitHook,
    [property: JsonPropertyName("audioHalConfig")] String? AudioHalConfig,
    [property: JsonPropertyName("oemCustomization")] String? OemCustomization,
    [property: JsonPropertyName("extraRootFiles")] String[]? ExtraRootFiles);

public sealed record DeviceManifest(
    [property: JsonPropertyName("id")] String Id,
    [property: JsonPropertyName("displayName")] String DisplayName,
    [property: JsonPropertyName("soc")] String Soc,
    [property: JsonPropertyName("arch")] String Arch,
    [property: JsonPropertyName("defaultVariant")] String DefaultVariant,
    [property: JsonPropertyName("repositories")] Dictionary<String, RepoPin> Repositories,
    [property: JsonPropertyName("bootloader")] BootloaderSpec Bootloader,
    [property: JsonPropertyName("kernel")] KernelSpec Kernel,
    [property: JsonPropertyName("firmware")] FirmwareSpec Firmware,
    [property: JsonPropertyName("image")] ImageSpec Image)
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        WriteIndented = true
    };

    public static DeviceManifest Load(String deviceDir)
    {
        String path = Path.Combine(Path.GetFullPath(deviceDir), "device.json");
        if (!File.Exists(path))
            throw new FileNotFoundException($"Missing device manifest: {path}");
        DeviceManifest? manifest = JsonSerializer.Deserialize<DeviceManifest>(File.ReadAllText(path), JsonOptions);
        return manifest ?? throw new InvalidDataException($"Failed to parse {path}");
    }
}

public sealed record VariantManifest(
    [property: JsonPropertyName("id")] String Id,
    [property: JsonPropertyName("market")] String Market,
    [property: JsonPropertyName("productCodes")] String[] ProductCodes,
    [property: JsonPropertyName("boardHeader")] String? BoardHeader,
    [property: JsonPropertyName("dtbName")] String? DtbName,
    [property: JsonPropertyName("verifyExpandBytes")] Int64? VerifyExpandBytes,
    [property: JsonPropertyName("wirelessCharging")] String? WirelessCharging)
{
    public static VariantManifest? TryLoad(String deviceDir, String variant)
    {
        String path = Path.Combine(Path.GetFullPath(deviceDir), "Variants", variant, "variant.json");
        if (!File.Exists(path)) return null;
        return JsonSerializer.Deserialize<VariantManifest>(File.ReadAllText(path), DeviceManifest.JsonOptions);
    }
}
