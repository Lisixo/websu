using System.Text.RegularExpressions;
using osu.Framework.Graphics.Rendering;
using osu.Framework.Graphics.Shaders;

namespace OsuWasm.Core.Graphics.WebGL;

internal sealed partial class WasmShaderPart : IShaderPart
{
    private static readonly Regex vs_out_layout_pattern = new(@"^\s*layout\s*\(\s*location\s*=\s*-?\d+\s*\)\s*out\b", RegexOptions.Multiline | RegexOptions.Compiled);
    private static readonly Regex fs_in_layout_pattern = new(@"^\s*layout\s*\(\s*location\s*=\s*-?\d+\s*\)\s*in\b", RegexOptions.Multiline | RegexOptions.Compiled);
    private static readonly Regex ubo_block_pattern = new(@"layout\s*\([^)]*\bstd140\b[^)]*\)\s*uniform\s+(\w+)", RegexOptions.Compiled);
    private static readonly Regex ubo_layout_pattern = new(@"layout\s*\([^)]*\bstd140\b[^)]*\)", RegexOptions.Compiled);
    private static readonly Regex texture2d_decl_pattern = new(@"layout\s*\([^)]*\bset\s*=\s*(-?\d+)[^)]*\)\s*uniform\s+((?:lowp|mediump|highp)\s+)?texture2D\s+(\w+)\s*;", RegexOptions.Compiled);
    private static readonly Regex sampler_decl_pattern = new(@"layout\s*\([^)]*\)\s*uniform\s+(?:(?:lowp|mediump|highp)\s+)?sampler\s+(\w+)\s*;", RegexOptions.Compiled);
    private static readonly Regex combined_sampler_pattern = new(@"sampler2D\s*\(\s*(\w+)\s*,\s*\w+\s*\)", RegexOptions.Compiled);
    private static readonly Regex param_texture2d_pattern = new(@"((?:lowp|mediump|highp)\s+)?\btexture2D\b", RegexOptions.Compiled);
    private static readonly Regex param_sampler_pattern = new(@"(?:(?:lowp|mediump|highp)\s+)?\bsampler\s+(\w+)", RegexOptions.Compiled);

    private static readonly Regex float_decimal_suffix_pattern = new(@"(\d+\.\d+)[fF]\b", RegexOptions.Compiled);
    private static readonly Regex float_int_suffix_pattern = new(@"(?<![\w.])(\d+)[fF]\b", RegexOptions.Compiled);
    private static readonly Regex int_op_float_pattern = new(@"(?<![\w.])(\d+)\s*([*/+-])\s*(\d+\.\d+)", RegexOptions.Compiled);
    private static readonly Regex float_op_int_pattern = new(@"(\d+\.\d+)\s*([*/+-])\s*(\d+)(?![\w.])", RegexOptions.Compiled);
    private static readonly Regex float_ternary_int_pattern = new(@"(\bfloat\s+\w+\s*=\s*[^;?]+?\?\s*)(-?\d+)(\s*:\s*)(-?\d+)(\s*;)", RegexOptions.Compiled);
    private static readonly Regex float_var_decl_pattern = new(@"\b(?:(?:highp|mediump|lowp)\s+)?float\s+(\w+)\s*[=;]", RegexOptions.Compiled);
    private static readonly Regex const_int_decl_pattern = new(@"\bconst\s+(?:(?:highp|mediump|lowp)\s+)?int\s+(\w+)\s*=", RegexOptions.Compiled);
    private static readonly Regex const_float_decl_pattern = new(@"(const\s+(?:(?:highp|mediump|lowp)\s+)?float\s+\w+\s*=\s*)([^;]+)(;)", RegexOptions.Compiled);
    private static readonly Regex wrap_int_args_pattern = new(@"(\bwrap\s*\([^,]+,[^,]+,\s*)(-?\d+)(\s*,\s*)(-?\d+)(\s*\))", RegexOptions.Compiled);
    private static readonly Regex clamp_int_args_pattern = new(@"(\bclamp\s*\([^,]+,\s*)(-?\d+)(\s*,\s*)(-?\d+)(\s*\))", RegexOptions.Compiled);
    private static readonly Regex vec_var_decl_pattern = new(@"\b(?:(?:highp|mediump|lowp)\s+)?vec[234]\s+(\w+)\b", RegexOptions.Compiled);
    private static readonly Regex standalone_int_pattern = new(@"(?<![\w.])(\d+)(?![\w.])", RegexOptions.Compiled);

    public string Name { get; }
    public ShaderPartType PartType { get; }
    public string GlslEs300Source { get; }
    public List<(int Set, string UniformName)> TextureBindings { get; } = [];
    public List<string> UniformBlockNames { get; } = [];

    public WasmShaderPart(IShaderStore store, string name, byte[]? rawData, ShaderPartType partType)
    {
        Name = name;
        PartType = partType;

        if (rawData == null || rawData.Length == 0)
        {
            GlslEs300Source = string.Empty;
            return;
        }

        string preprocessed = WasmShaderPreprocessor.Preprocess(store, rawData, partType);
        GlslEs300Source = TranspileToEs300(preprocessed, partType, TextureBindings, UniformBlockNames);
    }

    private static string TranspileToEs300(
        string source,
        ShaderPartType partType,
        List<(int Set, string UniformName)> textureBindings,
        List<string> uniformBlockNames)
    {
        string code = source;

        // 1. Strip layout(location = N) from stage-to-stage varyings so WebGL2 matches by name.
        code = partType == ShaderPartType.Vertex
            ? vs_out_layout_pattern.Replace(code, "out")
            : fs_in_layout_pattern.Replace(code, "in");

        // 2. Record all std140 UBO names and normalize layout(std140, set = ..., binding = ...) -> layout(std140).
        foreach (Match m in ubo_block_pattern.Matches(code))
        {
            string blockName = m.Groups[1].Value;
            if (!uniformBlockNames.Contains(blockName, StringComparer.Ordinal))
                uniformBlockNames.Add(blockName);
        }
        code = ubo_layout_pattern.Replace(code, "layout(std140)");

        // 3. Convert Vulkan separate texture2D + sampler into combined WebGL2 sampler2D.
        code = texture2d_decl_pattern.Replace(code, m =>
        {
            int set = int.TryParse(m.Groups[1].Value, out int parsedSet) ? parsedSet : 0;
            string precision = m.Groups[2].Value;
            string uniformName = m.Groups[3].Value;
            if (!textureBindings.Any(t => t.UniformName == uniformName))
                textureBindings.Add((set, uniformName));
            return $"uniform {precision}sampler2D {uniformName};";
        });

        code = sampler_decl_pattern.Replace(code, m => $"const int {m.Groups[1].Value} = 0;");
        code = combined_sampler_pattern.Replace(code, "$1");
        code = param_texture2d_pattern.Replace(code, "$1sampler2D");
        code = param_sampler_pattern.Replace(code, "int $1");

        // 4. GLSL ES 3.00 strictness fixups.
        code = float_decimal_suffix_pattern.Replace(code, "$1");
        code = float_int_suffix_pattern.Replace(code, "$1.0");

        // Handle chained int/float binary operations such as 1/255.0.
        code = int_op_float_pattern.Replace(code, "$1.0 $2 $3");
        code = float_op_int_pattern.Replace(code, "$1 $2 $3.0");

        // Ternaries assigning to float with integer literals (e.g. sh_Blur, sh_LogoAnimation, sh_Flashlight).
        code = float_ternary_int_pattern.Replace(code, "$1$2.0$3$4.0$5");

        // Scalar .x swizzles on local float variables (e.g. sh_Ghost.fs blendRange.x).
        var floatVars = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match m in float_var_decl_pattern.Matches(code))
            floatVars.Add(m.Groups[1].Value);

        foreach (string floatVar in floatVars)
            code = Regex.Replace(code, $@"\b{Regex.Escape(floatVar)}\.x\b", floatVar);

        // const float expressions mixing const int or integer literals (e.g. sh_Ghost.fs).
        var constIntNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match m in const_int_decl_pattern.Matches(code))
            constIntNames.Add(m.Groups[1].Value);

        code = const_float_decl_pattern.Replace(code, m =>
        {
            string expr = standalone_int_pattern.Replace(m.Groups[2].Value, "$1.0");
            foreach (string constInt in constIntNames)
                expr = Regex.Replace(expr, $@"\b{Regex.Escape(constInt)}\b", $"float({constInt})");
            return m.Groups[1].Value + expr + m.Groups[3].Value;
        });

        // Integer literal arguments to float functions and vector arithmetic (e.g. sh_LegacyComboFire.fs).
        code = wrap_int_args_pattern.Replace(code, "$1$2.0$3$4.0$5");
        code = clamp_int_args_pattern.Replace(code, "$1$2.0$3$4.0$5");

        var vecVars = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match m in vec_var_decl_pattern.Matches(code))
            vecVars.Add(m.Groups[1].Value);

        foreach (string vecVar in vecVars)
            code = Regex.Replace(code, $@"(\b{Regex.Escape(vecVar)}\s*\*\s*)(\d+)(\s*-\s*)(\d+)(?![\w.])", "$1$2.0$3$4.0");

        return "#version 300 es\nprecision highp float;\nprecision highp int;\n" + code.TrimStart('\r', '\n');
    }

    public void Dispose()
    {
    }
}

internal sealed class WasmShader : WasmShaderBase
{
    public WasmShader(WasmGpuRendererBase renderer, string name, IShaderPart[] parts)
        : base(renderer, name)
    {
        WasmShaderPart? vsPart = null;
        WasmShaderPart? fsPart = null;
        foreach (var part in parts)
        {
            if (part is WasmShaderPart wasmPart)
            {
                if (wasmPart.PartType == ShaderPartType.Vertex)
                    vsPart = wasmPart;
                else if (wasmPart.PartType == ShaderPartType.Fragment)
                    fsPart = wasmPart;
            }
        }

        vsSource = vsPart?.GlslEs300Source ?? string.Empty;
        fsSource = fsPart?.GlslEs300Source ?? string.Empty;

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
        for (int i = 0; i < allTextures.Count; i++)
            textureBindings.Add((allTextures[i].UniformName, i));

        var seenBlocks = new HashSet<string>(StringComparer.Ordinal) { "g_GlobalUniforms" };
        foreach (var part in new[] { vsPart, fsPart })
        {
            if (part == null) continue;
            foreach (string blockName in part.UniformBlockNames)
            {
                if (seenBlocks.Add(blockName))
                    customUboBindings.Add((blockName, renderer.GetOrCreateUniformBlockId(blockName)));
            }
        }

        ScheduleCreate();
    }
}
