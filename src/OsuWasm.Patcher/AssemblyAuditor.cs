using System.Text;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace OsuWasm.Patcher;

public sealed record AuditPInvokeEntry(string DeclaringType, string MethodSignature, string ModuleName);

public sealed record AuditCallSite(string CallerType, string CallerMethod, string TargetSignature, bool CallerIsRealmModel);

public sealed record AuditRealmModel(string FullName, string BaseType, int WovenMethodCount);

public sealed class AssemblyAuditReport
{
    public required string AssemblyPath { get; init; }
    public required string AssemblyName { get; init; }
    public int TotalTypes { get; set; }
    public int TotalMethodsWithBody { get; set; }
    public List<AuditPInvokeEntry> PInvokes { get; } = [];
    public List<AuditRealmModel> RealmModels { get; } = [];
    public Dictionary<string, List<AuditCallSite>> CategorizedCalls { get; } = new(StringComparer.Ordinal);
    public HashSet<string> ReferencedAssemblies { get; } = new(StringComparer.OrdinalIgnoreCase);

    public string FormatConsoleSummary()
    {
        var sb = new StringBuilder();
        sb.AppendLine("============================================================");
        sb.AppendLine($"OsuWasm.Patcher Audit -> {AssemblyName} ({AssemblyPath})");
        sb.AppendLine("============================================================");
        sb.AppendLine($"Total types scanned      : {TotalTypes}");
        sb.AppendLine($"Methods with IL body     : {TotalMethodsWithBody}");
        sb.AppendLine($"P/Invoke declarations    : {PInvokes.Count}");
        sb.AppendLine($"Realm model types (Fody) : {RealmModels.Count}");
        sb.AppendLine("------------------------------------------------------------");

        foreach (var (category, calls) in CategorizedCalls.OrderByDescending(kv => kv.Value.Count))
        {
            int distinctTargets = calls.Select(c => c.TargetSignature).Distinct(StringComparer.Ordinal).Count();
            sb.AppendLine($"  [{category,-24}] {calls.Count,5} call sites ({distinctTargets,3} unique targets)");
        }

        sb.AppendLine("============================================================");
        return sb.ToString();
    }

    public string FormatMarkdownReport()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# IL Audit Report: `{AssemblyName}`");
        sb.AppendLine();
        sb.AppendLine($"- **Assembly Path:** `{AssemblyPath}`");
        sb.AppendLine($"- **Total Types Scanned:** `{TotalTypes}`");
        sb.AppendLine($"- **Methods with IL Body:** `{TotalMethodsWithBody}`");
        sb.AppendLine($"- **P/Invoke Declarations:** `{PInvokes.Count}`");
        sb.AppendLine($"- **Realm Model Types (`RealmObject` / `EmbeddedObject`):** `{RealmModels.Count}`");
        sb.AppendLine();

        sb.AppendLine("## Summary by Category");
        sb.AppendLine();
        sb.AppendLine("| Category | Call Sites | Unique Target Signatures |");
        sb.AppendLine("|---|---:|---:|");
        foreach (var (category, calls) in CategorizedCalls.OrderByDescending(kv => kv.Value.Count))
        {
            int distinct = calls.Select(c => c.TargetSignature).Distinct(StringComparer.Ordinal).Count();
            sb.AppendLine($"| `{category}` | {calls.Count} | {distinct} |");
        }
        sb.AppendLine();

        sb.AppendLine("## P/Invoke Declarations");
        sb.AppendLine();
        if (PInvokes.Count == 0)
        {
            sb.AppendLine("_None found directly in this assembly._");
        }
        else
        {
            sb.AppendLine("| Native Module | Managed Method |");
            sb.AppendLine("|---|---|");
            foreach (var p in PInvokes.OrderBy(x => x.ModuleName).ThenBy(x => x.MethodSignature))
                sb.AppendLine($"| `{p.ModuleName}` | `{p.MethodSignature}` |");
        }
        sb.AppendLine();

        sb.AppendLine("## Realm Model Types (Fody-Woven)");
        sb.AppendLine();
        if (RealmModels.Count == 0)
        {
            sb.AppendLine("_None found._");
        }
        else
        {
            sb.AppendLine("| Model Type | Base Type | Methods with Body |");
            sb.AppendLine("|---|---|---:|");
            foreach (var m in RealmModels.OrderBy(x => x.FullName))
                sb.AppendLine($"| `{m.FullName}` | `{m.BaseType}` | {m.WovenMethodCount} |");
        }
        sb.AppendLine();

        foreach (var (category, calls) in CategorizedCalls.OrderByDescending(kv => kv.Value.Count))
        {
            sb.AppendLine($"## Category: `{category}` ({calls.Count} call sites)");
            sb.AppendLine();

            var topTargets = calls
                .GroupBy(c => c.TargetSignature)
                .OrderByDescending(g => g.Count())
                .Take(25);

            sb.AppendLine("| Count | Target Signature | Sample Callers |");
            sb.AppendLine("|---:|---|---|");
            foreach (var group in topTargets)
            {
                string callers = string.Join(", ", group
                    .Select(c => $"`{ShortType(c.CallerType)}.{c.CallerMethod}`")
                    .Distinct(StringComparer.Ordinal)
                    .Take(3));
                sb.AppendLine($"| {group.Count()} | `{group.Key}` | {callers} |");
            }
            sb.AppendLine();
        }

        sb.AppendLine("## Referenced Assemblies");
        sb.AppendLine();
        foreach (var r in ReferencedAssemblies.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
            sb.AppendLine($"- `{r}`");

        return sb.ToString();
    }

    private static string ShortType(string fullName)
    {
        int dot = fullName.LastIndexOf('.');
        return dot >= 0 && dot + 1 < fullName.Length ? fullName[(dot + 1)..] : fullName;
    }
}

public sealed class ReplacementVerificationReport
{
    public required string InputAssemblyName { get; init; }
    public required string ReplacementAssemblyName { get; init; }
    public required string ReplacementAssemblyPath { get; init; }
    public int CheckedTypeRefs { get; set; }
    public int CheckedMethodRefs { get; set; }
    public int CheckedFieldRefs { get; set; }
    public List<string> MissingTypes { get; } = [];
    public List<string> MissingMethods { get; } = [];
    public List<string> MissingFields { get; } = [];
    public List<string> InvalidOverrides { get; } = [];

    public int TotalIssues => MissingTypes.Count + MissingMethods.Count + MissingFields.Count + InvalidOverrides.Count;

    public string FormatConsoleSummary()
    {
        var sb = new StringBuilder();
        sb.AppendLine("------------------------------------------------------------");
        sb.AppendLine($"Replacement API Check: {InputAssemblyName} -> {ReplacementAssemblyName} ({ReplacementAssemblyPath})");
        sb.AppendLine($"  Checked refs : {CheckedTypeRefs} types, {CheckedMethodRefs} methods, {CheckedFieldRefs} fields");
        sb.AppendLine($"  Missing      : {MissingTypes.Count} types, {MissingMethods.Count} methods, {MissingFields.Count} fields, {InvalidOverrides.Count} overrides");
        foreach (var t in MissingTypes)
            sb.AppendLine($"  [MISSING TYPE    ] {t}");
        foreach (var m in MissingMethods)
            sb.AppendLine($"  [MISSING METHOD  ] {m}");
        foreach (var f in MissingFields)
            sb.AppendLine($"  [MISSING FIELD   ] {f}");
        foreach (var o in InvalidOverrides)
            sb.AppendLine($"  [INVALID OVERRIDE] {o}");
        return sb.ToString();
    }

    public string FormatMarkdownSection()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"## Replacement API Verification: `{ReplacementAssemblyName}`");
        sb.AppendLine();
        sb.AppendLine($"- **Replacement Path:** `{ReplacementAssemblyPath}`");
        sb.AppendLine($"- **Checked References:** `{CheckedTypeRefs}` types, `{CheckedMethodRefs}` methods, `{CheckedFieldRefs}` fields");
        sb.AppendLine($"- **Total Issues:** `{TotalIssues}` ({MissingTypes.Count} types, {MissingMethods.Count} methods, {MissingFields.Count} fields, {InvalidOverrides.Count} overrides)");
        sb.AppendLine();

        AppendMarkdownList(sb, "Missing Types", MissingTypes);
        AppendMarkdownList(sb, "Missing Methods", MissingMethods);
        AppendMarkdownList(sb, "Missing Fields", MissingFields);
        AppendMarkdownList(sb, "Invalid Overrides", InvalidOverrides);

        return sb.ToString();
    }

    private static void AppendMarkdownList(StringBuilder sb, string title, List<string> items)
    {
        if (items.Count == 0)
            return;

        sb.AppendLine($"### {title} ({items.Count})");
        sb.AppendLine();
        foreach (var item in items)
            sb.AppendLine($"- `{item}`");
        sb.AppendLine();
    }
}

public static class AssemblyAuditor
{
    private static readonly string[] categoriesOrder =
    [
        "Realms (App/Access)",
        "Realms (Model/Fody)",
        "ManagedBass",
        "SQLite",
        "Cryptography",
        "ThreadingBlocking",
        "NativeAndProcess",
        "NetworkingAndTelemetry"
    ];

    public static AssemblyAuditReport AuditAssembly(string inputPath, string? searchDir = null)
    {
        var resolver = IlPatcher.CreateResolver(inputPath, searchDir);
        using var assembly = AssemblyDefinition.ReadAssembly(inputPath, new ReaderParameters
        {
            AssemblyResolver = resolver,
            ReadSymbols = false
        });

        var report = new AssemblyAuditReport
        {
            AssemblyPath = inputPath,
            AssemblyName = assembly.Name.Name
        };

        foreach (var cat in categoriesOrder)
            report.CategorizedCalls[cat] = [];

        foreach (var r in assembly.MainModule.AssemblyReferences)
            report.ReferencedAssemblies.Add($"{r.Name} ({r.Version})");

        foreach (var type in EnumerateAllTypes(assembly.MainModule))
        {
            report.TotalTypes++;
            bool isRealmModel = IsRealmModelType(type, out string realmBase);
            int wovenBodyCount = 0;

            foreach (var method in type.Methods)
            {
                if (method.IsPInvokeImpl)
                {
                    string mod = method.PInvokeInfo?.Module?.Name ?? "<unknown>";
                    report.PInvokes.Add(new AuditPInvokeEntry(type.FullName, method.FullName, mod));
                }

                if (!method.HasBody)
                    continue;

                report.TotalMethodsWithBody++;
                if (isRealmModel)
                    wovenBodyCount++;

                foreach (var instr in method.Body.Instructions)
                {
                    if (instr.OpCode != OpCodes.Call && instr.OpCode != OpCodes.Callvirt && instr.OpCode != OpCodes.Newobj)
                        continue;

                    if (instr.Operand is not MethodReference targetRef)
                        continue;

                    string? category = ClassifyTarget(targetRef, isRealmModel);
                    if (category != null)
                    {
                        report.CategorizedCalls[category].Add(new AuditCallSite(
                            type.FullName,
                            method.Name,
                            targetRef.FullName,
                            isRealmModel));
                    }
                }
            }

            if (isRealmModel)
                report.RealmModels.Add(new AuditRealmModel(type.FullName, realmBase, wovenBodyCount));
        }

        return report;
    }

    private static bool IsRealmModelType(TypeDefinition type, out string realmBase)
    {
        realmBase = string.Empty;
        TypeReference? cursor = type.BaseType;
        int depth = 0;

        while (cursor != null && depth++ < 12)
        {
            string full = cursor.FullName;
            if (full == "Realms.RealmObject" ||
                full == "Realms.EmbeddedObject" ||
                full == "Realms.AsymmetricObject")
            {
                realmBase = full;
                return true;
            }

            try
            {
                cursor = cursor.Resolve()?.BaseType;
            }
            catch
            {
                break;
            }
        }

        return false;
    }

    private static string? ClassifyTarget(MethodReference targetRef, bool callerIsRealmModel)
    {
        string decl = targetRef.DeclaringType.FullName;
        string name = targetRef.Name;

        if (decl.StartsWith("Realms.", StringComparison.Ordinal) || decl == "Realms")
            return callerIsRealmModel ? "Realms (Model/Fody)" : "Realms (App/Access)";

        if (decl.StartsWith("ManagedBass", StringComparison.Ordinal))
            return "ManagedBass";

        if (decl.StartsWith("Microsoft.Data.Sqlite", StringComparison.Ordinal) ||
            decl.StartsWith("SQLitePCL", StringComparison.Ordinal))
            return "SQLite";

        if (decl.StartsWith("System.Security.Cryptography", StringComparison.Ordinal))
            return "Cryptography";

        if (IsBlockingOrThreadingCall(decl, name))
            return "ThreadingBlocking";

        if (decl == "System.Runtime.InteropServices.NativeLibrary" ||
            decl == "System.Diagnostics.Process" ||
            (decl == "System.Runtime.InteropServices.Marshal" && name == "GetDelegateForFunctionPointer"))
            return "NativeAndProcess";

        if (decl.StartsWith("Microsoft.AspNetCore.SignalR", StringComparison.Ordinal) ||
            decl.StartsWith("Sentry", StringComparison.Ordinal) ||
            decl.StartsWith("System.Net.Sockets", StringComparison.Ordinal))
            return "NetworkingAndTelemetry";

        return null;
    }

    private static bool IsBlockingOrThreadingCall(string decl, string name)
    {
        if (decl == "System.Threading.Thread" && (name == "Start" || name == "Sleep" || name == "Join"))
            return true;

        if (decl == "System.Threading.Monitor" && name == "Wait")
            return true;

        if ((decl == "System.Threading.SemaphoreSlim" ||
             decl == "System.Threading.CountdownEvent" ||
             decl == "System.Threading.ManualResetEventSlim") && name == "Wait")
            return true;

        if (decl == "System.Threading.WaitHandle" &&
            (name == "WaitOne" || name == "WaitAll" || name == "WaitAny"))
            return true;

        if (decl == "System.Threading.Tasks.Task" && (name == "Wait" || name == "WaitAll" || name == "WaitAny"))
            return true;

        if (decl.StartsWith("System.Threading.Tasks.Task`1", StringComparison.Ordinal) && name == "get_Result")
            return true;

        if (decl.StartsWith("System.Runtime.CompilerServices.TaskAwaiter", StringComparison.Ordinal) && name == "GetResult")
            return true;

        if (decl.StartsWith("System.Collections.Concurrent.BlockingCollection`1", StringComparison.Ordinal) &&
            (name == "Take" || name == "Add"))
            return true;

        if (decl == "osu.Framework.Extensions.TaskExtensions" &&
            (name == "WaitSafely" || name == "GetResultSafely"))
            return true;

        return false;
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

    public static ReplacementVerificationReport VerifyReplacementAssembly(string inputPath, string replacementPath, string? searchDir = null)
    {
        using var replacementAsm = AssemblyDefinition.ReadAssembly(replacementPath, new ReaderParameters
        {
            ReadSymbols = false
        });

        var replacementTypes = new Dictionary<string, TypeDefinition>(StringComparer.Ordinal);
        foreach (var type in EnumerateAllTypes(replacementAsm.MainModule))
            replacementTypes[type.FullName] = type;

        string targetAsmName = replacementAsm.Name.Name;

        var resolver = IlPatcher.CreateResolver(inputPath, searchDir);
        using var inputAsm = AssemblyDefinition.ReadAssembly(inputPath, new ReaderParameters
        {
            AssemblyResolver = resolver,
            ReadSymbols = false
        });

        var report = new ReplacementVerificationReport
        {
            InputAssemblyName = inputAsm.Name.Name,
            ReplacementAssemblyName = targetAsmName,
            ReplacementAssemblyPath = replacementPath
        };

        var missingTypes = new HashSet<string>(StringComparer.Ordinal);
        var missingMethods = new HashSet<string>(StringComparer.Ordinal);
        var missingFields = new HashSet<string>(StringComparer.Ordinal);
        var invalidOverrides = new HashSet<string>(StringComparer.Ordinal);

        var module = inputAsm.MainModule;

        foreach (var tr in module.GetTypeReferences())
        {
            var unwrapped = UnwrapElementType(tr);
            if (!string.Equals(unwrapped.Scope?.Name, targetAsmName, StringComparison.Ordinal))
                continue;

            report.CheckedTypeRefs++;
            if (!replacementTypes.ContainsKey(unwrapped.FullName))
                missingTypes.Add(unwrapped.FullName);
        }

        foreach (var mr in module.GetMemberReferences())
        {
            var dt = UnwrapElementType(mr.DeclaringType);
            if (!string.Equals(dt.Scope?.Name, targetAsmName, StringComparison.Ordinal))
                continue;

            if (!replacementTypes.TryGetValue(dt.FullName, out var typeDef))
            {
                missingTypes.Add(dt.FullName);
                continue;
            }

            if (mr is MethodReference mRef)
            {
                report.CheckedMethodRefs++;
                if (!FindMethodOnType(typeDef, mRef, replacementTypes))
                    missingMethods.Add(mRef.FullName);
            }
            else if (mr is FieldReference fRef)
            {
                report.CheckedFieldRefs++;
                if (!FindFieldOnType(typeDef, fRef.Name, replacementTypes))
                    missingFields.Add(fRef.FullName);
            }
        }

        foreach (var type in EnumerateAllTypes(module))
        {
            if (type.BaseType == null)
                continue;

            var baseRef = UnwrapElementType(type.BaseType);
            if (!string.Equals(baseRef.Scope?.Name, targetAsmName, StringComparison.Ordinal))
                continue;

            if (!replacementTypes.TryGetValue(baseRef.FullName, out var baseDef))
                continue;

            foreach (var m in type.Methods)
            {
                if (!m.IsVirtual || m.IsNewSlot)
                    continue;
                if (m.Name is "Equals" or "GetHashCode" or "ToString" or "Finalize")
                    continue;

                if (!FindVirtualOverrideTarget(baseDef, m, replacementTypes))
                    invalidOverrides.Add($"{type.FullName}::{m.FullName} (base {baseRef.FullName})");
            }
        }

        report.MissingTypes.AddRange(missingTypes.OrderBy(x => x, StringComparer.Ordinal));
        report.MissingMethods.AddRange(missingMethods.OrderBy(x => x, StringComparer.Ordinal));
        report.MissingFields.AddRange(missingFields.OrderBy(x => x, StringComparer.Ordinal));
        report.InvalidOverrides.AddRange(invalidOverrides.OrderBy(x => x, StringComparer.Ordinal));

        return report;
    }

    private static TypeReference UnwrapElementType(TypeReference t)
    {
        while (t is GenericInstanceType git)
            t = git.ElementType;
        return t;
    }

    private static string NormalizeType(TypeReference t)
    {
        return t switch
        {
            GenericParameter gp => gp.Type == GenericParameterType.Method ? $"!!{gp.Position}" : $"!{gp.Position}",
            GenericInstanceType git => $"{git.ElementType.FullName}<{string.Join(",", git.GenericArguments.Select(NormalizeType))}>",
            ArrayType at => at.Rank == 1 ? $"{NormalizeType(at.ElementType)}[]" : $"{NormalizeType(at.ElementType)}[{new string(',', at.Rank - 1)}]",
            ByReferenceType brt => $"{NormalizeType(brt.ElementType)}&",
            PointerType pt => $"{NormalizeType(pt.ElementType)}*",
            RequiredModifierType rmt => NormalizeType(rmt.ElementType),
            OptionalModifierType omt => NormalizeType(omt.ElementType),
            _ => t.FullName
        };
    }

    private static bool FindMethodOnType(TypeDefinition typeDef, MethodReference mRef, Dictionary<string, TypeDefinition> replacementTypes)
    {
        string refRet = NormalizeType(mRef.ReturnType);
        string[] refParams = mRef.Parameters.Select(p => NormalizeType(p.ParameterType)).ToArray();

        foreach (var candidateType in EnumerateTypeHierarchy(typeDef, replacementTypes))
        {
            foreach (var cand in candidateType.Methods)
            {
                if (cand.Name != mRef.Name ||
                    cand.Parameters.Count != mRef.Parameters.Count ||
                    cand.GenericParameters.Count != mRef.GenericParameters.Count)
                {
                    continue;
                }

                if (!string.Equals(NormalizeType(cand.ReturnType), refRet, StringComparison.Ordinal))
                    continue;

                bool allMatch = true;
                for (int i = 0; i < cand.Parameters.Count; i++)
                {
                    if (!string.Equals(NormalizeType(cand.Parameters[i].ParameterType), refParams[i], StringComparison.Ordinal))
                    {
                        allMatch = false;
                        break;
                    }
                }

                if (allMatch)
                    return true;
            }
        }

        return false;
    }

    private static bool FindFieldOnType(TypeDefinition typeDef, string fieldName, Dictionary<string, TypeDefinition> replacementTypes)
    {
        foreach (var candidateType in EnumerateTypeHierarchy(typeDef, replacementTypes))
        {
            if (candidateType.Fields.Any(f => f.Name == fieldName))
                return true;
        }

        return false;
    }

    private static bool FindVirtualOverrideTarget(TypeDefinition baseDef, MethodDefinition overrideMethod, Dictionary<string, TypeDefinition> replacementTypes)
    {
        string ovRet = NormalizeType(overrideMethod.ReturnType);
        string[] ovParams = overrideMethod.Parameters.Select(p => NormalizeType(p.ParameterType)).ToArray();

        foreach (var candidateType in EnumerateTypeHierarchy(baseDef, replacementTypes))
        {
            foreach (var cand in candidateType.Methods)
            {
                if (!cand.IsVirtual ||
                    cand.Name != overrideMethod.Name ||
                    cand.Parameters.Count != overrideMethod.Parameters.Count ||
                    cand.GenericParameters.Count != overrideMethod.GenericParameters.Count)
                {
                    continue;
                }

                if (!string.Equals(NormalizeType(cand.ReturnType), ovRet, StringComparison.Ordinal))
                    continue;

                bool allMatch = true;
                for (int i = 0; i < cand.Parameters.Count; i++)
                {
                    if (!string.Equals(NormalizeType(cand.Parameters[i].ParameterType), ovParams[i], StringComparison.Ordinal))
                    {
                        allMatch = false;
                        break;
                    }
                }

                if (allMatch)
                    return true;
            }
        }

        return false;
    }

    private static IEnumerable<TypeDefinition> EnumerateTypeHierarchy(TypeDefinition root, Dictionary<string, TypeDefinition> replacementTypes)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<TypeDefinition>();
        queue.Enqueue(root);

        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            if (!visited.Add(cur.FullName))
                continue;

            yield return cur;

            if (cur.BaseType != null)
            {
                var baseUnwrapped = UnwrapElementType(cur.BaseType);
                if (replacementTypes.TryGetValue(baseUnwrapped.FullName, out var baseDef))
                    queue.Enqueue(baseDef);
            }

            if (cur.IsInterface)
            {
                foreach (var iface in cur.Interfaces)
                {
                    var ifaceUnwrapped = UnwrapElementType(iface.InterfaceType);
                    if (replacementTypes.TryGetValue(ifaceUnwrapped.FullName, out var ifaceDef))
                        queue.Enqueue(ifaceDef);
                }
            }
        }
    }
}
