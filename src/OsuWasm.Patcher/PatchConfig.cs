using System.Text.Json;
using System.Text.Json.Serialization;

namespace OsuWasm.Patcher;

public sealed class PatchConfig
{
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;

    [JsonPropertyName("module")]
    public string? Module { get; set; }

    [JsonPropertyName("disabledModules")]
    public List<string> DisabledModules { get; set; } = [];

    [JsonPropertyName("disabledPatches")]
    public List<string> DisabledPatches { get; set; } = [];

    [JsonPropertyName("internalsVisibleTo")]
    public List<string> InternalsVisibleTo { get; set; } = [];

    [JsonPropertyName("assemblyReferenceVersions")]
    public Dictionary<string, string> AssemblyReferenceVersions { get; set; } = new();

    [JsonPropertyName("rules")]
    public List<PatchRule> Rules { get; set; } = [];

    public static PatchConfig Load(
        string path,
        IEnumerable<string>? disabledModules = null,
        IEnumerable<string>? disabledPatches = null)
    {
        var disabledModuleSet = NormalizeSet(disabledModules);
        var disabledPatchSet = NormalizeSet(disabledPatches);

        if (Directory.Exists(path))
            return LoadDirectory(path, disabledModuleSet, disabledPatchSet);

        if (File.Exists(path))
            return LoadSingleFile(path, disabledModuleSet, disabledPatchSet);

        throw new FileNotFoundException($"Patch rules file or directory not found: {path}", path);
    }

    private static PatchConfig LoadDirectory(
        string dirPath,
        HashSet<string> disabledModuleSet,
        HashSet<string> disabledPatchSet)
    {
        var merged = new PatchConfig();
        var ivtSet = new HashSet<string>(StringComparer.Ordinal);

        string manifestPath = Path.Combine(dirPath, "manifest.json");
        if (File.Exists(manifestPath))
        {
            var manifest = DeserializeConfig(manifestPath);
            merged.Enabled = manifest.Enabled;
            MergeMetadata(merged, manifest, ivtSet, disabledModuleSet, disabledPatchSet);

            foreach (var rule in manifest.Rules)
            {
                if (string.IsNullOrWhiteSpace(rule.Module))
                    rule.Module = "manifest";

                if (!merged.Enabled)
                {
                    rule.Enabled = false;
                    rule.DisabledReason = "manifest disabled";
                }

                merged.Rules.Add(rule);
            }
        }

        var moduleFiles = Directory.EnumerateFiles(dirPath, "*.json", SearchOption.AllDirectories)
            .Where(f => !string.Equals(Path.GetFullPath(f), Path.GetFullPath(manifestPath), StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => Path.GetRelativePath(dirPath, f), StringComparer.OrdinalIgnoreCase);

        foreach (var file in moduleFiles)
        {
            var mod = DeserializeConfig(file);
            string moduleName = !string.IsNullOrWhiteSpace(mod.Module)
                ? mod.Module
                : Path.GetFileNameWithoutExtension(file);

            MergeMetadata(merged, mod, ivtSet, disabledModuleSet, disabledPatchSet);

            foreach (var rule in mod.Rules)
            {
                if (string.IsNullOrWhiteSpace(rule.Module))
                    rule.Module = moduleName;

                if (!merged.Enabled)
                {
                    rule.Enabled = false;
                    rule.DisabledReason = "manifest disabled";
                }
                else if (!mod.Enabled)
                {
                    rule.Enabled = false;
                    rule.DisabledReason = $"module '{moduleName}' disabled";
                }

                merged.Rules.Add(rule);
            }
        }

        ApplyDisableOverrides(merged.Rules, disabledModuleSet, disabledPatchSet);
        merged.DisabledModules = [.. disabledModuleSet.OrderBy(x => x, StringComparer.OrdinalIgnoreCase)];
        merged.DisabledPatches = [.. disabledPatchSet.OrderBy(x => x, StringComparer.OrdinalIgnoreCase)];
        return merged;
    }

    private static PatchConfig LoadSingleFile(
        string filePath,
        HashSet<string> disabledModuleSet,
        HashSet<string> disabledPatchSet)
    {
        var config = DeserializeConfig(filePath);
        AddRangeNormalized(disabledModuleSet, config.DisabledModules);
        AddRangeNormalized(disabledPatchSet, config.DisabledPatches);

        foreach (var rule in config.Rules)
        {
            if (string.IsNullOrWhiteSpace(rule.Module) && !string.IsNullOrWhiteSpace(config.Module))
                rule.Module = config.Module;

            if (!config.Enabled)
            {
                rule.Enabled = false;
                rule.DisabledReason = "manifest disabled";
            }
        }

        ApplyDisableOverrides(config.Rules, disabledModuleSet, disabledPatchSet);
        config.DisabledModules = [.. disabledModuleSet.OrderBy(x => x, StringComparer.OrdinalIgnoreCase)];
        config.DisabledPatches = [.. disabledPatchSet.OrderBy(x => x, StringComparer.OrdinalIgnoreCase)];
        return config;
    }

    private static PatchConfig DeserializeConfig(string filePath)
    {
        string json = File.ReadAllText(filePath);
        return JsonSerializer.Deserialize<PatchConfig>(json)
            ?? throw new InvalidOperationException($"Failed to parse rules file: {filePath}");
    }

    private static void MergeMetadata(
        PatchConfig target,
        PatchConfig source,
        HashSet<string> ivtSet,
        HashSet<string> disabledModuleSet,
        HashSet<string> disabledPatchSet)
    {
        foreach (var ivt in source.InternalsVisibleTo)
        {
            if (ivtSet.Add(ivt))
                target.InternalsVisibleTo.Add(ivt);
        }

        foreach (var (asm, ver) in source.AssemblyReferenceVersions)
            target.AssemblyReferenceVersions[asm] = ver;

        AddRangeNormalized(disabledModuleSet, source.DisabledModules);
        AddRangeNormalized(disabledPatchSet, source.DisabledPatches);
    }

    private static void ApplyDisableOverrides(
        List<PatchRule> rules,
        HashSet<string> disabledModuleSet,
        HashSet<string> disabledPatchSet)
    {
        foreach (var rule in rules)
        {
            if (rule.Enabled && !string.IsNullOrEmpty(rule.Module) && disabledModuleSet.Contains(rule.Module))
            {
                rule.Enabled = false;
                rule.DisabledReason = $"module '{rule.Module}' disabled";
            }
            else if (rule.Enabled && disabledPatchSet.Contains(rule.Id))
            {
                rule.Enabled = false;
                rule.DisabledReason = "patch disabled via override";
            }
            else if (!rule.Enabled && rule.DisabledReason == null)
            {
                rule.DisabledReason = "patch disabled";
            }
        }
    }

    private static HashSet<string> NormalizeSet(IEnumerable<string>? items)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (items != null)
            AddRangeNormalized(set, items);
        return set;
    }

    private static void AddRangeNormalized(HashSet<string> set, IEnumerable<string> items)
    {
        foreach (var item in items)
        {
            if (string.IsNullOrWhiteSpace(item))
                continue;

            foreach (var part in item.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!string.IsNullOrEmpty(part))
                    set.Add(part);
            }
        }
    }
}

public sealed class PatchRule
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;

    [JsonPropertyName("module")]
    public string? Module { get; set; }

    [JsonIgnore]
    public string? DisabledReason { get; set; }

    [JsonPropertyName("callerTypePrefix")]
    public string? CallerTypePrefix { get; set; }

    [JsonPropertyName("callerMethod")]
    public string? CallerMethod { get; set; }

    [JsonPropertyName("targetType")]
    public string TargetType { get; set; } = "";

    [JsonPropertyName("targetMethod")]
    public string TargetMethod { get; set; } = "";

    [JsonPropertyName("targetParameters")]
    public List<string> TargetParameters { get; set; } = [];

    [JsonPropertyName("targetReturnType")]
    public string TargetReturnType { get; set; } = "System.Void";

    [JsonPropertyName("isInstanceMethod")]
    public bool IsInstanceMethod { get; set; }

    [JsonPropertyName("replacementType")]
    public string ReplacementType { get; set; } = "";

    [JsonPropertyName("replacementMethod")]
    public string ReplacementMethod { get; set; } = "";
}
