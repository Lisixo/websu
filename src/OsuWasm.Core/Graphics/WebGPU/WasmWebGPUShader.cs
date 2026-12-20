using System.Text;
using System.Text.RegularExpressions;
using osu.Framework.Graphics.Rendering;
using osu.Framework.Graphics.Shaders;

namespace OsuWasm.Core.Graphics.WebGPU;

internal sealed partial class WasmWebGPUShaderPart : IShaderPart
{
    private static readonly Regex precision_pattern = new(@"\b(?:highp|mediump|lowp)\s+", RegexOptions.Compiled);
    private static readonly Regex float_decimal_suffix_pattern = new(@"(\d+\.\d+)[fF]\b", RegexOptions.Compiled);
    private static readonly Regex float_int_suffix_pattern = new(@"(?<![\w.])(\d+)[fF]\b", RegexOptions.Compiled);
    private static readonly Regex ubo_block_pattern = new(@"layout\s*\([^)]*\bstd140\b[^)]*\)\s*uniform\s+(\w+)", RegexOptions.Compiled);
    private static readonly Regex texture2d_decl_pattern = new(@"layout\s*\([^)]*\bset\s*=\s*(-?\d+)[^)]*\)\s*uniform\s+texture2D\s+(\w+)\s*;", RegexOptions.Compiled);
    private static readonly Regex vec_var_decl_pattern = new(@"\b[iubd]?vec[234]\s+(\w+)\b", RegexOptions.Compiled);
    private static readonly Regex float_var_decl_pattern = new(@"\bfloat\s+(\w+)\s*[=;]", RegexOptions.Compiled);
    private static readonly Regex function_prototype_pattern = new(@"^([ \t]*(?:void|bool|int|uint|float|[iubd]?vec[234]|mat[234](?:x[234])?)\s+\w+\s*\()([^()]+)(\)\s*;)", RegexOptions.Multiline | RegexOptions.Compiled);
    private static readonly Regex unnamed_param_pattern = new(@"^(?:(?:const|in|out|inout)\s+)*(?:bool|int|uint|float|[iubd]?vec[234]|mat[234](?:x[234])?|texture2D|sampler|sampler2D)$", RegexOptions.Compiled);

    public string Name { get; }
    public ShaderPartType PartType { get; }
    public string PreprocessedGlsl { get; }
    public List<(int Set, string UniformName)> TextureBindings { get; } = [];
    public List<string> UniformBlockNames { get; } = [];

    public WasmWebGPUShaderPart(IShaderStore store, string name, byte[]? rawData, ShaderPartType partType)
    {
        Name = name;
        PartType = partType;

        if (rawData == null || rawData.Length == 0)
        {
            PreprocessedGlsl = string.Empty;
            return;
        }

        string code = WasmShaderPreprocessor.Preprocess(store, rawData, partType);
        code = precision_pattern.Replace(code, string.Empty);
        code = float_decimal_suffix_pattern.Replace(code, "$1");
        code = float_int_suffix_pattern.Replace(code, "$1.0");
        code = NormalizeForNaga(code);

        foreach (Match m in ubo_block_pattern.Matches(code))
        {
            string blockName = m.Groups[1].Value;
            if (!UniformBlockNames.Contains(blockName, StringComparer.Ordinal))
                UniformBlockNames.Add(blockName);
        }

        foreach (Match m in texture2d_decl_pattern.Matches(code))
        {
            int set = int.TryParse(m.Groups[1].Value, out int parsedSet) ? parsedSet : 0;
            string uniformName = m.Groups[2].Value;
            if (!TextureBindings.Any(t => t.UniformName == uniformName))
                TextureBindings.Add((set, uniformName));
        }

        PreprocessedGlsl = code;
    }

    private static string NormalizeForNaga(string code)
    {
        // Strip scalar .x/.r/.s swizzles on local float variables (e.g. sh_Ghost.fs blendRange.x),
        // skipping names also declared as vectors in another scope so vector swizzles stay intact.
        var vecVars = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match m in vec_var_decl_pattern.Matches(code))
            vecVars.Add(m.Groups[1].Value);

        var floatVars = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match m in float_var_decl_pattern.Matches(code))
        {
            string name = m.Groups[1].Value;
            if (!vecVars.Contains(name))
                floatVars.Add(name);
        }

        foreach (string floatVar in floatVars)
        {
            code = Regex.Replace(code, $@"(?<!\.)\b{Regex.Escape(floatVar)}\.(?:x|r|s)\b", floatVar);
        }

        // Add synthetic parameter names to forward function prototypes (e.g. sh_Flashlight.h)
        // because Naga's GLSL parser fails to resolve functions declared with unnamed parameters.
        code = function_prototype_pattern.Replace(code, m =>
        {
            string[] parts = m.Groups[2].Value.Split(',');
            bool changed = false;

            for (int i = 0; i < parts.Length; i++)
            {
                string trimmed = parts[i].Trim();
                if (trimmed.Length == 0 || trimmed == "void")
                    continue;

                if (unnamed_param_pattern.IsMatch(trimmed))
                {
                    parts[i] = $"{trimmed} _p{i}";
                    changed = true;
                }
            }

            return changed
                ? m.Groups[1].Value + string.Join(", ", parts) + m.Groups[3].Value
                : m.Value;
        });

        return code;
    }

    public void Dispose()
    {
    }
}

internal sealed class WasmWebGPUShader : WasmShaderBase
{
    private static readonly Regex ubo_block_decl_pattern = new(
        @"layout\s*\([^)]*\bstd140\b[^)]*\)\s*uniform\s+(\w+)",
        RegexOptions.Compiled);
    private static readonly Regex texture2d_decl_pattern = new(
        @"layout\s*\([^)]*\bset\s*=\s*(-?\d+)[^)]*\)\s*uniform\s+texture2D\s+(\w+)\s*;",
        RegexOptions.Compiled);
    private static readonly Regex sampler_decl_pattern = new(
        @"layout\s*\([^)]*\bset\s*=\s*(-?\d+)[^)]*\)\s*uniform\s+sampler\s+(\w+)\s*;",
        RegexOptions.Compiled);
    private static readonly Regex ubo_full_block_pattern = new(
        @"(layout\s*\([^)]*\bstd140\b[^)]*\)\s*uniform\s+\w+\s*\{)([\s\S]*?)(\}\s*;)",
        RegexOptions.Compiled);
    private static readonly Regex ubo_bool_field_pattern = new(
        @"\bbool\s+(\w+)\s*;",
        RegexOptions.Compiled);

    public WasmWebGPUShader(WasmGpuRendererBase renderer, string name, IShaderPart[] parts)
        : base(renderer, name)
    {
        WasmWebGPUShaderPart? vsPart = null;
        WasmWebGPUShaderPart? fsPart = null;
        foreach (var part in parts)
        {
            if (part is WasmWebGPUShaderPart wasmPart)
            {
                if (wasmPart.PartType == ShaderPartType.Vertex)
                    vsPart = wasmPart;
                else if (wasmPart.PartType == ShaderPartType.Fragment)
                    fsPart = wasmPart;
            }
        }

        var allTextures = new List<(int Set, string UniformName)>();
        var seenTextures = new HashSet<string>(StringComparer.Ordinal);
        foreach (var part in new[] { vsPart, fsPart })
        {
            if (part == null) continue;
            foreach (var tex in part.TextureBindings)
            {
                if (seenTextures.Add(tex.UniformName))
                    allTextures.Add(tex);
            }
        }

        allTextures.Sort((a, b) => a.Set.CompareTo(b.Set));
        var setToUnit = new Dictionary<int, int>();
        var texNameToUnit = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < allTextures.Count; i++)
        {
            textureBindings.Add((allTextures[i].UniformName, i));
            setToUnit.TryAdd(allTextures[i].Set, i);
            texNameToUnit[allTextures[i].UniformName] = i;
        }

        var seenBlocks = new HashSet<string>(StringComparer.Ordinal) { "g_GlobalUniforms" };
        var customUboIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var part in new[] { vsPart, fsPart })
        {
            if (part == null) continue;
            foreach (string blockName in part.UniformBlockNames)
            {
                if (seenBlocks.Add(blockName))
                {
                    int idx = customUboBindings.Count;
                    customUboIndex[blockName] = idx;
                    customUboBindings.Add((blockName, renderer.GetOrCreateUniformBlockId(blockName)));
                }
            }
        }

        vsSource = RewriteToGlsl450(vsPart?.PreprocessedGlsl ?? string.Empty, customUboIndex, setToUnit, texNameToUnit);
        fsSource = RewriteToGlsl450(fsPart?.PreprocessedGlsl ?? string.Empty, customUboIndex, setToUnit, texNameToUnit);

        ScheduleCreate();
    }

    private static string RewriteToGlsl450(
        string source,
        Dictionary<string, int> customUboIndex,
        Dictionary<int, int> setToUnit,
        Dictionary<string, int> texNameToUnit)
    {
        if (string.IsNullOrWhiteSpace(source))
            return string.Empty;

        string code = ubo_block_decl_pattern.Replace(source, m =>
        {
            string blockName = m.Groups[1].Value;
            if (blockName == "g_GlobalUniforms")
                return "layout(std140, set = 0, binding = 0) uniform g_GlobalUniforms";

            int binding = customUboIndex.TryGetValue(blockName, out int idx) ? idx : 0;
            return $"layout(std140, set = 1, binding = {binding}) uniform {blockName}";
        });

        code = texture2d_decl_pattern.Replace(code, m =>
        {
            int set = int.TryParse(m.Groups[1].Value, out int s) ? s : 0;
            string uniformName = m.Groups[2].Value;
            int unit = texNameToUnit.TryGetValue(uniformName, out int u) ? u : (setToUnit.TryGetValue(set, out int su) ? su : 0);
            return $"layout(set = 2, binding = {unit * 2}) uniform texture2D {uniformName};";
        });

        int fallbackSamplerIdx = 0;
        code = sampler_decl_pattern.Replace(code, m =>
        {
            int set = int.TryParse(m.Groups[1].Value, out int s) ? s : 0;
            string uniformName = m.Groups[2].Value;
            int unit = setToUnit.TryGetValue(set, out int su) ? su : fallbackSamplerIdx++;
            return $"layout(set = 2, binding = {unit * 2 + 1}) uniform sampler {uniformName};";
        });

        // Replace std140 UBO bool fields with uint + post-block #define so WGSL uniform validation passes.
        code = ubo_full_block_pattern.Replace(code, m =>
        {
            var boolFields = new List<string>();
            string body = ubo_bool_field_pattern.Replace(m.Groups[2].Value, fm =>
            {
                string fieldName = fm.Groups[1].Value;
                boolFields.Add(fieldName);
                return $"uint {fieldName}_u32;";
            });

            if (boolFields.Count == 0)
                return m.Value;

            var sb = new StringBuilder();
            sb.Append(m.Groups[1].Value);
            sb.Append(body);
            sb.Append(m.Groups[3].Value);
            foreach (string fieldName in boolFields)
            {
                sb.Append('\n').Append("#define ").Append(fieldName).Append(" (").Append(fieldName).Append("_u32 != 0u)");
            }
            return sb.ToString();
        });

        return "#version 450\n" + code.TrimStart('\r', '\n');
    }
}
