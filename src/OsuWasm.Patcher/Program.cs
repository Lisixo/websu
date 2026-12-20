using System.Text.Json;
using OsuWasm.Patcher;

static string? GetArg(string[] args, string name)
{
    for (int i = 0; i < args.Length - 1; i++)
    {
        if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
            return args[i + 1];
    }
    return null;
}

static List<string> GetMultiArgs(string[] args, string name)
{
    var results = new List<string>();
    for (int i = 0; i < args.Length - 1; i++)
    {
        if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
        {
            foreach (var part in args[i + 1].Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!string.IsNullOrEmpty(part))
                    results.Add(part);
            }
        }
    }
    return results;
}

static bool HasFlag(string[] args, string name) =>
    args.Any(a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));

string? inputPath = GetArg(args, "--input");
string? outputPath = GetArg(args, "--output");
string? rulesPath = GetArg(args, "--rules");
string? shimsPath = GetArg(args, "--shims");
string? searchDir = GetArg(args, "--search-dir");
string? reportOut = GetArg(args, "--report-out");
string? reportJsonPath = GetArg(args, "--report-json");
var disabledModules = GetMultiArgs(args, "--disable-module");
var disabledPatches = GetMultiArgs(args, "--disable-patch");
var verifyReplacements = GetMultiArgs(args, "--verify-replacement");
bool prepareRef = HasFlag(args, "--prepare-ref");
bool auditMode = HasFlag(args, "--audit");
bool trimResources = HasFlag(args, "--trim-resources");
bool failOnMismatch = HasFlag(args, "--fail-on-mismatch");

if (trimResources)
{
    if (string.IsNullOrWhiteSpace(inputPath) || string.IsNullOrWhiteSpace(outputPath))
    {
        Console.Error.WriteLine("Usage: OsuWasm.Patcher --trim-resources --input <in.dll> --output <out.dll> [--search-dir <dir>]");
        return 1;
    }

    var (kept, removed, inBytes, outBytes) = IlPatcher.TrimGameResources(inputPath, outputPath, searchDir);
    Console.WriteLine($"[OsuWasm.Patcher] Trimmed resources: kept {kept}, removed {removed} ({inBytes / (1024.0 * 1024.0):F2} MB -> {outBytes / (1024.0 * 1024.0):F2} MB) -> {outputPath}");
    return 0;
}

if (auditMode)
{
    if (string.IsNullOrWhiteSpace(inputPath))
    {
        Console.Error.WriteLine("Usage: OsuWasm.Patcher --audit --input <in.dll> [--search-dir <dir>] [--report-out <report.md>]");
        return 1;
    }

    var audit = AssemblyAuditor.AuditAssembly(inputPath, searchDir);
    Console.Write(audit.FormatConsoleSummary());

    var verificationReports = new List<ReplacementVerificationReport>();
    foreach (var replacementPath in verifyReplacements)
    {
        var vr = AssemblyAuditor.VerifyReplacementAssembly(inputPath, replacementPath, searchDir);
        verificationReports.Add(vr);
        Console.Write(vr.FormatConsoleSummary());
    }

    if (!string.IsNullOrWhiteSpace(reportOut))
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(reportOut))!);
        var md = audit.FormatMarkdownReport();
        if (verificationReports.Count > 0)
            md += string.Concat(verificationReports.Select(v => "\n" + v.FormatMarkdownSection()));
        File.WriteAllText(reportOut, md);
        Console.WriteLine($"[OsuWasm.Patcher] Audit report written: {reportOut}");
    }

    int totalAuditVerificationIssues = verificationReports.Sum(v => v.TotalIssues);
    if (failOnMismatch && totalAuditVerificationIssues > 0)
    {
        Console.Error.WriteLine($"OsuWasm.Patcher : error OSUWASM003: Aborting because --fail-on-mismatch is enabled and {totalAuditVerificationIssues} replacement API issue(s) were found.");
        return 2;
    }

    return 0;
}

if (string.IsNullOrWhiteSpace(inputPath) || string.IsNullOrWhiteSpace(outputPath) || string.IsNullOrWhiteSpace(rulesPath))
{
    Console.Error.WriteLine("Usage:");
    Console.Error.WriteLine("  OsuWasm.Patcher --audit --input <in.dll> [--search-dir <dir>] [--report-out <report.md>] [--verify-replacement <dlls>] [--fail-on-mismatch]");
    Console.Error.WriteLine("  OsuWasm.Patcher --prepare-ref --input <in.dll> --output <out.ref.dll> --rules <rules-dir-or-file> [--disable-module <names>] [--disable-patch <ids>]");
    Console.Error.WriteLine("  OsuWasm.Patcher --input <in.dll> --output <out.dll> --shims <shims.dll> --rules <rules-dir-or-file> [--search-dir <dir>] [--report-json <report.json>] [--disable-module <names>] [--disable-patch <ids>] [--verify-replacement <dlls>] [--fail-on-mismatch]");
    return 1;
}

var config = PatchConfig.Load(rulesPath, disabledModules, disabledPatches);

if (prepareRef)
{
    IlPatcher.PrepareReferenceAssembly(inputPath, outputPath, config, searchDir);
    Console.WriteLine($"[OsuWasm.Patcher] Prepared reference assembly: {outputPath}");
    return 0;
}

if (string.IsNullOrWhiteSpace(shimsPath))
{
    Console.Error.WriteLine("--shims <shims.dll> is required in full patch mode.");
    return 1;
}

var report = IlPatcher.PatchAssembly(inputPath, outputPath, shimsPath, config, searchDir);

Console.WriteLine("============================================================");
Console.WriteLine($"OsuWasm.Patcher Report -> {outputPath}");
Console.WriteLine("============================================================");
Console.WriteLine($"InternalsVisibleTo added : {report.InternalsVisibleAdded}");
Console.WriteLine($"Total IL calls replaced  : {report.TotalCallsReplaced}");
Console.WriteLine($"Rules matched            : {report.RulesMatched}");
Console.WriteLine($"Rules with 0 matches     : {report.RulesSkippedNoMatch}");
Console.WriteLine($"Rules disabled           : {report.RulesDisabled}");
Console.WriteLine($"Signature mismatches     : {report.SignatureMismatchesSkipped}");
if (report.ReplacementsByModule.Count > 0)
{
    Console.WriteLine("------------------------------------------------------------");
    Console.WriteLine("Replacements by module:");
    foreach (var (modName, count) in report.ReplacementsByModule.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
        Console.WriteLine($"  [{modName,-12}] {count,3}x");
}
Console.WriteLine("------------------------------------------------------------");

foreach (var (ruleId, count) in report.ReplacementsByRule.Where(kv => kv.Value > 0))
    Console.WriteLine($"  [REPLACED {count,3}x] {ruleId}");

foreach (var (ruleId, count) in report.ReplacementsByRule.Where(kv => kv.Value == 0))
    Console.WriteLine($"  [NO MATCH   ] {ruleId}");

foreach (var entry in report.DisabledRules)
    Console.WriteLine($"  [DISABLED   ] {entry}");

if (report.Warnings.Count > 0)
{
    Console.WriteLine("------------------------------------------------------------");
    Console.WriteLine("Warnings:");
    foreach (var w in report.Warnings)
        Console.WriteLine($"OsuWasm.Patcher : warning OSUWASM001: {w}");
}

if (report.RemainingBassCalls.Count > 0)
{
    Console.WriteLine("------------------------------------------------------------");
    Console.WriteLine($"Remaining unpatched ManagedBass calls ({report.RemainingBassCalls.Count}):");
    foreach (var r in report.RemainingBassCalls.Distinct().Take(30))
        Console.WriteLine($"  {r}");
}

Console.WriteLine("============================================================");

int totalVerificationIssues = 0;
foreach (var replacementPath in verifyReplacements)
{
    var vr = AssemblyAuditor.VerifyReplacementAssembly(outputPath, replacementPath, searchDir);
    Console.Write(vr.FormatConsoleSummary());
    totalVerificationIssues += vr.TotalIssues;

    foreach (var t in vr.MissingTypes)
        Console.WriteLine($"OsuWasm.Patcher : warning OSUWASM003: Missing type in {vr.ReplacementAssemblyName}: {t}");
    foreach (var m in vr.MissingMethods)
        Console.WriteLine($"OsuWasm.Patcher : warning OSUWASM003: Missing method in {vr.ReplacementAssemblyName}: {m}");
    foreach (var f in vr.MissingFields)
        Console.WriteLine($"OsuWasm.Patcher : warning OSUWASM003: Missing field in {vr.ReplacementAssemblyName}: {f}");
    foreach (var o in vr.InvalidOverrides)
        Console.WriteLine($"OsuWasm.Patcher : warning OSUWASM003: Invalid virtual override against {vr.ReplacementAssemblyName}: {o}");
}

if (!string.IsNullOrWhiteSpace(reportJsonPath))
{
    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(reportJsonPath))!);
    var jsonPayload = new
    {
        outputPath,
        internalsVisibleAdded = report.InternalsVisibleAdded,
        totalCallsReplaced = report.TotalCallsReplaced,
        rulesMatched = report.RulesMatched,
        rulesSkippedNoMatch = report.RulesSkippedNoMatch,
        rulesDisabled = report.RulesDisabled,
        signatureMismatchesSkipped = report.SignatureMismatchesSkipped,
        replacementVerificationIssues = totalVerificationIssues,
        replacementsByModule = report.ReplacementsByModule,
        replacementsByRule = report.ReplacementsByRule,
        disabledRules = report.DisabledRules,
        warnings = report.Warnings,
        remainingBassCallCount = report.RemainingBassCalls.Count
    };
    File.WriteAllText(reportJsonPath, JsonSerializer.Serialize(jsonPayload, new JsonSerializerOptions { WriteIndented = true }));
}

if (failOnMismatch && (report.SignatureMismatchesSkipped > 0 || totalVerificationIssues > 0))
{
    Console.Error.WriteLine($"OsuWasm.Patcher : error OSUWASM002: Aborting because --fail-on-mismatch is enabled ({report.SignatureMismatchesSkipped} signature mismatch(es), {totalVerificationIssues} replacement API issue(s)).");
    return 2;
}

return 0;
