using System.Text.Json;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace OsuWasm.Patcher;

public sealed class PatchReport
{
    public int InternalsVisibleAdded { get; set; }
    public int TotalCallsReplaced { get; set; }
    public int RulesMatched { get; set; }
    public int RulesSkippedNoMatch { get; set; }
    public int RulesDisabled { get; set; }
    public int SignatureMismatchesSkipped { get; set; }
    public Dictionary<string, int> ReplacementsByRule { get; } = new();
    public Dictionary<string, int> ReplacementsByModule { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> DisabledRules { get; } = [];
    public List<string> Warnings { get; } = [];
    public List<string> RemainingBassCalls { get; } = [];
}

public static class IlPatcher
{
    public static void PrepareReferenceAssembly(string inputPath, string outputPath, PatchConfig config, string? searchDir = null)
    {
        var resolver = CreateResolver(inputPath, searchDir);
        using var assembly = AssemblyDefinition.ReadAssembly(inputPath, new ReaderParameters
        {
            AssemblyResolver = resolver,
            ReadSymbols = false
        });

        InjectInternalsVisibleTo(assembly, config.InternalsVisibleTo);
        RewriteAssemblyReferenceVersions(assembly.MainModule, config.AssemblyReferenceVersions);

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputPath))!);
        assembly.Write(outputPath);
    }

    public static (int Kept, int Removed, long InputBytes, long OutputBytes) TrimGameResources(
        string inputPath,
        string outputPath,
        string? searchDir = null)
    {
        var resolver = CreateResolver(inputPath, searchDir);
        long inputBytes = new FileInfo(inputPath).Length;

        using var assembly = AssemblyDefinition.ReadAssembly(inputPath, new ReaderParameters
        {
            AssemblyResolver = resolver,
            ReadSymbols = false
        });

        var resources = assembly.MainModule.Resources;
        int removed = 0;

        for (int i = resources.Count - 1; i >= 0; i--)
        {
            string name = resources[i].Name;
            if (!ShouldKeepGameResource(name))
            {
                resources.RemoveAt(i);
                removed++;
            }
        }

        int kept = resources.Count;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputPath))!);
        assembly.Write(outputPath);
        long outputBytes = new FileInfo(outputPath).Length;
        return (kept, removed, inputBytes, outputBytes);
    }

    private static bool ShouldKeepGameResource(string name)
    {
        if (name.EndsWith(".resources", StringComparison.OrdinalIgnoreCase))
            return true;

        if (name.Contains("Fonts.Torus.", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Fonts.Torus_Alternate.", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Fonts.Torus-Alternate.", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Fonts.Venera.", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Fonts.Inter.", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Fonts.Noto.", StringComparison.OrdinalIgnoreCase))
            return true;

        if (name.Contains("Samples.UI.", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Samples.Menu.", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Samples.Intro.", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Samples.SongSelect.", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Samples.Keyboard.", StringComparison.OrdinalIgnoreCase))
            return true;

        if (name.Contains("Tracks.triangles", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Tracks.circles", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Tracks.welcome", StringComparison.OrdinalIgnoreCase))
            return true;

        if (name.Contains("Shaders.", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Textures.Cursor.", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Textures.Menu.", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Textures.Intro.", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Textures.Backgrounds.", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Textures.Icons.", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Textures.Headers.", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Textures.Gameplay.", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Textures.KeyCounter.", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Textures.Drawings.", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Textures.Profile.", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Textures.MedalSplash.", StringComparison.OrdinalIgnoreCase))
            return true;

        return false;
    }

    public static PatchReport PatchAssembly(
        string inputPath,
        string outputPath,
        string shimsPath,
        PatchConfig config,
        string? searchDir)
    {
        var report = new PatchReport();
        var resolver = CreateResolver(inputPath, searchDir, Path.GetDirectoryName(Path.GetFullPath(shimsPath)));

        using var targetAssembly = AssemblyDefinition.ReadAssembly(inputPath, new ReaderParameters
        {
            AssemblyResolver = resolver,
            ReadSymbols = false
        });

        using var shimsAssembly = AssemblyDefinition.ReadAssembly(shimsPath, new ReaderParameters
        {
            AssemblyResolver = resolver,
            ReadSymbols = false
        });

        report.InternalsVisibleAdded = InjectInternalsVisibleTo(targetAssembly, config.InternalsVisibleTo);

        var mainModule = targetAssembly.MainModule;
        RewriteAssemblyReferenceVersions(mainModule, config.AssemblyReferenceVersions);
        var shimMethods = IndexShimMethods(shimsAssembly);

        // Pre-validate shim targets and build lookup by (targetType, targetMethod)
        var rulesByKey = new Dictionary<(string, string), List<PatchRule>>();
        var validReplacements = new Dictionary<string, MethodDefinition>();

        foreach (var rule in config.Rules)
        {
            if (!rule.Enabled)
            {
                report.RulesDisabled++;
                report.DisabledRules.Add($"{rule.Id} [{rule.Module ?? "default"}]: {rule.DisabledReason ?? "disabled"}");
                continue;
            }

            if (report.ReplacementsByRule.ContainsKey(rule.Id))
            {
                report.Warnings.Add($"[DUPLICATE RULE:{rule.Id}] Skipping duplicate rule definition in module '{rule.Module ?? "default"}'.");
                continue;
            }

            report.ReplacementsByRule[rule.Id] = 0;

            var shimDef = FindMatchingShim(shimMethods, rule, out string? errorReason);
            if (shimDef == null)
            {
                report.SignatureMismatchesSkipped++;
                report.Warnings.Add($"[SKIP RULE:{rule.Id}] {errorReason}");
                continue;
            }

            validReplacements[rule.Id] = shimDef;
            var key = (rule.TargetType, rule.TargetMethod);
            if (!rulesByKey.TryGetValue(key, out var list))
            {
                list = [];
                rulesByKey[key] = list;
            }
            list.Add(rule);
        }

        // Walk all types (including nested) and methods
        foreach (var type in EnumerateAllTypes(mainModule))
        {
            foreach (var method in type.Methods)
            {
                if (!method.HasBody)
                    continue;

                var il = method.Body.Instructions;
                for (int i = 0; i < il.Count; i++)
                {
                    var instr = il[i];
                    bool isNewObj = instr.OpCode == OpCodes.Newobj;
                    if (instr.OpCode != OpCodes.Call && instr.OpCode != OpCodes.Callvirt && !isNewObj)
                        continue;

                    if (instr.Operand is not MethodReference targetRef)
                        continue;

                    var key = (targetRef.DeclaringType.FullName, targetRef.Name);
                    if (!rulesByKey.TryGetValue(key, out var candidates))
                    {
                        if (targetRef.DeclaringType.FullName.StartsWith("ManagedBass", StringComparison.Ordinal))
                        {
                            report.RemainingBassCalls.Add($"{type.FullName}::{method.Name} -> {targetRef.FullName}");
                        }
                        continue;
                    }

                    PatchRule? matchedRule = null;
                    var candidateMismatches = new List<string>();

                    foreach (var candidate in candidates)
                    {
                        if (!string.IsNullOrEmpty(candidate.CallerTypePrefix) &&
                            !type.FullName.StartsWith(candidate.CallerTypePrefix, StringComparison.Ordinal))
                        {
                            continue;
                        }

                        if (!string.IsNullOrEmpty(candidate.CallerMethod) &&
                            !string.Equals(method.Name, candidate.CallerMethod, StringComparison.Ordinal))
                        {
                            continue;
                        }

                        if (!SignaturesMatch(targetRef, candidate, isNewObj, out string? mismatch))
                        {
                            candidateMismatches.Add($"[SIGNATURE MISMATCH:{candidate.Id}] in {type.FullName}::{method.Name}: {mismatch}");
                            continue;
                        }

                        matchedRule = candidate;
                        break;
                    }

                    if (matchedRule == null)
                    {
                        if (candidateMismatches.Count > 0)
                        {
                            report.SignatureMismatchesSkipped++;
                            report.Warnings.AddRange(candidateMismatches);
                        }
                        continue;
                    }

                    var replacementDef = validReplacements[matchedRule.Id];
                    var imported = mainModule.ImportReference(replacementDef);

                    instr.OpCode = OpCodes.Call;
                    instr.Operand = imported;

                    report.TotalCallsReplaced++;
                    report.ReplacementsByRule[matchedRule.Id]++;
                    string modKey = string.IsNullOrWhiteSpace(matchedRule.Module) ? "default" : matchedRule.Module;
                    report.ReplacementsByModule[modKey] = report.ReplacementsByModule.GetValueOrDefault(modKey) + 1;
                }
            }
        }

        foreach (var kv in report.ReplacementsByRule)
        {
            if (kv.Value > 0)
                report.RulesMatched++;
            else
                report.RulesSkippedNoMatch++;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputPath))!);
        targetAssembly.Write(outputPath);

        return report;
    }

    internal static IAssemblyResolver CreateResolver(string inputPath, params string?[] extraDirs)
    {
        var resolver = new DepsAssemblyResolver();
        var inputDir = Path.GetDirectoryName(Path.GetFullPath(inputPath));
        if (!string.IsNullOrEmpty(inputDir))
            resolver.AddSearchAndDeps(inputDir);

        if (extraDirs != null)
        {
            foreach (var dir in extraDirs)
            {
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                    resolver.AddSearchAndDeps(dir);
            }
        }

        var runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location);
        if (!string.IsNullOrEmpty(runtimeDir))
            resolver.AddSearchDirectory(runtimeDir);

        return resolver;
    }

    private sealed class DepsAssemblyResolver : DefaultAssemblyResolver
    {
        private readonly Dictionary<string, string> assemblyPaths = new(StringComparer.OrdinalIgnoreCase);

        public void AddSearchAndDeps(string dir)
        {
            AddSearchDirectory(dir);
            string nugetRoot = Environment.GetEnvironmentVariable("NUGET_PACKAGES")
                ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");

            foreach (var depsJson in Directory.EnumerateFiles(dir, "*.deps.json"))
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(depsJson));
                    var root = doc.RootElement;

                    var libPaths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    if (root.TryGetProperty("libraries", out var libraries))
                    {
                        foreach (var lib in libraries.EnumerateObject())
                        {
                            if (lib.Value.TryGetProperty("path", out var p) && p.GetString() is string pkgPath)
                                libPaths[lib.Name] = pkgPath;
                        }
                    }

                    if (root.TryGetProperty("targets", out var targets))
                    {
                        foreach (var tfm in targets.EnumerateObject())
                        {
                            foreach (var pkg in tfm.Value.EnumerateObject())
                            {
                                if (!libPaths.TryGetValue(pkg.Name, out var pkgPath))
                                    continue;

                                if (pkg.Value.TryGetProperty("runtime", out var runtime))
                                {
                                    foreach (var asset in runtime.EnumerateObject())
                                    {
                                        string rel = asset.Name.Replace('/', Path.DirectorySeparatorChar);
                                        string full = Path.Combine(nugetRoot, pkgPath.Replace('/', Path.DirectorySeparatorChar), rel);
                                        if (File.Exists(full))
                                        {
                                            string asmName = Path.GetFileNameWithoutExtension(full);
                                            assemblyPaths.TryAdd(asmName, full);
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
                catch
                {
                }
            }
        }

        public override AssemblyDefinition Resolve(AssemblyNameReference name, ReaderParameters parameters)
        {
            try
            {
                return base.Resolve(name, parameters);
            }
            catch (AssemblyResolutionException)
            {
                if (assemblyPaths.TryGetValue(name.Name, out var path) && File.Exists(path))
                {
                    return AssemblyDefinition.ReadAssembly(path, parameters);
                }
                throw;
            }
        }
    }

    private static void RewriteAssemblyReferenceVersions(ModuleDefinition module, Dictionary<string, string> overrides)
    {
        if (overrides.Count == 0)
            return;

        foreach (var asmRef in module.AssemblyReferences)
        {
            if (overrides.TryGetValue(asmRef.Name, out string? versionStr) && Version.TryParse(versionStr, out var ver))
                asmRef.Version = ver;
        }
    }

    private static int InjectInternalsVisibleTo(AssemblyDefinition assembly, IReadOnlyList<string> friendAssemblies)
    {
        if (friendAssemblies.Count == 0)
            return 0;

        var module = assembly.MainModule;
        var existing = new HashSet<string>(StringComparer.Ordinal);
        foreach (var attr in assembly.CustomAttributes)
        {
            if (attr.AttributeType.FullName == "System.Runtime.CompilerServices.InternalsVisibleToAttribute" &&
                attr.ConstructorArguments.Count == 1 &&
                attr.ConstructorArguments[0].Value is string friend)
            {
                existing.Add(friend);
            }
        }

        var ivtTypeRef = new TypeReference(
            "System.Runtime.CompilerServices",
            "InternalsVisibleToAttribute",
            module,
            module.TypeSystem.CoreLibrary);
        var ivtCtor = new MethodReference(".ctor", module.TypeSystem.Void, ivtTypeRef)
        {
            HasThis = true
        };
        ivtCtor.Parameters.Add(new ParameterDefinition(module.TypeSystem.String));
        var importedCtor = module.ImportReference(ivtCtor);

        int added = 0;
        foreach (var friend in friendAssemblies)
        {
            if (existing.Contains(friend))
                continue;

            var customAttr = new CustomAttribute(importedCtor);
            customAttr.ConstructorArguments.Add(new CustomAttributeArgument(module.TypeSystem.String, friend));
            assembly.CustomAttributes.Add(customAttr);
            existing.Add(friend);
            added++;
        }

        return added;
    }

    private static Dictionary<(string, string), List<MethodDefinition>> IndexShimMethods(AssemblyDefinition shims)
    {
        var map = new Dictionary<(string, string), List<MethodDefinition>>();
        foreach (var type in EnumerateAllTypes(shims.MainModule))
        {
            foreach (var m in type.Methods)
            {
                if (!m.IsStatic || !m.IsPublic)
                    continue;

                var key = (type.FullName, m.Name);
                if (!map.TryGetValue(key, out var list))
                {
                    list = [];
                    map[key] = list;
                }
                list.Add(m);
            }
        }
        return map;
    }

    private static MethodDefinition? FindMatchingShim(
        Dictionary<(string, string), List<MethodDefinition>> shimMethods,
        PatchRule rule,
        out string? errorReason)
    {
        errorReason = null;
        if (!shimMethods.TryGetValue((rule.ReplacementType, rule.ReplacementMethod), out var candidates))
        {
            errorReason = $"Replacement method {rule.ReplacementType}::{rule.ReplacementMethod} not found (or not public static).";
            return null;
        }

        int expectedParams = (rule.IsInstanceMethod ? 1 : 0) + rule.TargetParameters.Count;

        foreach (var candidate in candidates)
        {
            if (candidate.Parameters.Count != expectedParams)
                continue;

            if (candidate.ReturnType.FullName != rule.TargetReturnType)
                continue;

            int offset = 0;
            if (rule.IsInstanceMethod)
            {
                string thisParamType = candidate.Parameters[0].ParameterType.FullName;
                if (thisParamType != rule.TargetType &&
                    thisParamType != rule.TargetType + "&" &&
                    thisParamType != "System.Object")
                    continue;
                offset = 1;
            }

            bool paramsOk = true;
            for (int i = 0; i < rule.TargetParameters.Count; i++)
            {
                if (candidate.Parameters[offset + i].ParameterType.FullName != rule.TargetParameters[i])
                {
                    paramsOk = false;
                    break;
                }
            }

            if (paramsOk)
                return candidate;
        }

        errorReason = $"No overload of {rule.ReplacementType}::{rule.ReplacementMethod} matches expected signature " +
                      $"({(rule.IsInstanceMethod ? rule.TargetType + ", " : "")}{string.Join(", ", rule.TargetParameters)}) -> {rule.TargetReturnType}.";
        return null;
    }

    private static bool SignaturesMatch(MethodReference targetRef, PatchRule rule, bool isNewObj, out string? mismatch)
    {
        mismatch = null;

        if (isNewObj)
        {
            if (rule.TargetMethod != ".ctor" || rule.IsInstanceMethod)
            {
                mismatch = $"Newobj requires TargetMethod=.ctor and IsInstanceMethod=false (got {rule.TargetMethod}, IsInstanceMethod={rule.IsInstanceMethod})";
                return false;
            }

            if (targetRef.ReturnType.FullName != "System.Void" || targetRef.DeclaringType.FullName != rule.TargetReturnType)
            {
                mismatch = $"Newobj DeclaringType={targetRef.DeclaringType.FullName}, expected {rule.TargetReturnType}";
                return false;
            }
        }
        else
        {
            if (targetRef.HasThis != rule.IsInstanceMethod)
            {
                mismatch = $"HasThis={targetRef.HasThis}, expected IsInstanceMethod={rule.IsInstanceMethod}";
                return false;
            }

            if (targetRef.ReturnType.FullName != rule.TargetReturnType)
            {
                mismatch = $"ReturnType={targetRef.ReturnType.FullName}, expected {rule.TargetReturnType}";
                return false;
            }
        }

        if (targetRef.Parameters.Count != rule.TargetParameters.Count)
        {
            mismatch = $"ParamCount={targetRef.Parameters.Count}, expected {rule.TargetParameters.Count}";
            return false;
        }

        for (int i = 0; i < targetRef.Parameters.Count; i++)
        {
            string actual = ResolveTypeName(targetRef.Parameters[i].ParameterType, targetRef.DeclaringType);
            string expected = rule.TargetParameters[i];
            if (actual != expected)
            {
                mismatch = $"Param[{i}]={actual}, expected {expected}";
                return false;
            }
        }

        return true;
    }

    private static string ResolveTypeName(TypeReference typeRef, TypeReference declaringType)
    {
        if (typeRef is GenericParameter gp && gp.Type == GenericParameterType.Type &&
            declaringType is GenericInstanceType git && gp.Position < git.GenericArguments.Count)
        {
            return git.GenericArguments[gp.Position].FullName;
        }

        if (typeRef is GenericInstanceType paramGit)
        {
            string args = string.Join(",", paramGit.GenericArguments.Select(arg => ResolveTypeName(arg, declaringType)));
            return $"{paramGit.ElementType.FullName}<{args}>";
        }

        return typeRef.FullName;
    }

    private static IEnumerable<TypeDefinition> EnumerateAllTypes(ModuleDefinition module)
    {
        foreach (var type in module.Types)
        {
            yield return type;
            foreach (var nested in EnumerateNested(type))
                yield return nested;
        }
    }

    private static IEnumerable<TypeDefinition> EnumerateNested(TypeDefinition type)
    {
        foreach (var nested in type.NestedTypes)
        {
            yield return nested;
            foreach (var deeper in EnumerateNested(nested))
                yield return deeper;
        }
    }
}
