using System.Text;
using System.Text.RegularExpressions;
using osu.Framework.Graphics.Rendering;
using osu.Framework.Graphics.Shaders;
using osu.Framework.Threading;

namespace OsuWasm.Core.Graphics;

internal static class WasmShaderPreprocessor
{
    private static readonly Regex include_pattern = new(@"^\s*#\s*include\s+[""<](.*)["">]", RegexOptions.Compiled);
    private static readonly Regex main_pattern = new(@"void\s+main\s*\([^)]*\)", RegexOptions.Compiled);

    public static string Preprocess(IShaderStore store, byte[] rawData, ShaderPartType partType)
    {
        var sb = new StringBuilder();
        sb.AppendLine("#define OSU_GRAPHICS_NO_SSBO");
        AppendExpandedFile(sb, store, store.GetRawData("Internal/sh_GlobalUniforms.h"));
        AppendExpandedFile(sb, store, rawData);

        string output = sb.ToString();

        if (partType == ShaderPartType.Vertex)
        {
            byte[]? vertexOutputBytes = store.GetRawData("Internal/sh_Vertex_Output.h");
            if (vertexOutputBytes != null)
            {
                var outSb = new StringBuilder();
                AppendExpandedFile(outSb, store, vertexOutputBytes);
                string outputCode = outSb.ToString();
                if (!string.IsNullOrEmpty(outputCode))
                {
                    const string realMain = "osu_wasm_real_main";
                    outputCode = outputCode.Replace("{{ real_main }}", realMain, StringComparison.Ordinal);
                    output = main_pattern.Replace(output, $"void {realMain}()") + "\n" + outputCode + "\n";
                }
            }
        }

        return output;
    }

    private static void AppendExpandedFile(StringBuilder sb, IShaderStore store, byte[]? bytes)
    {
        if (bytes == null || bytes.Length == 0)
            return;

        using var ms = new MemoryStream(bytes, writable: false);
        using var sr = new StreamReader(ms, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);

        bool firstLine = true;
        while (sr.ReadLine() is { } rawLine)
        {
            string line = firstLine ? rawLine.TrimStart('\uFEFF') : rawLine;
            firstLine = false;

            if (line.StartsWith("#version", StringComparison.Ordinal) ||
                line.StartsWith("#extension", StringComparison.Ordinal))
                continue;

            var includeMatch = include_pattern.Match(line);
            if (includeMatch.Success)
            {
                string includeName = includeMatch.Groups[1].Value.Trim();
                AppendExpandedFile(sb, store, store.GetRawData(includeName));
            }
            else
            {
                sb.AppendLine(line);
            }
        }
    }
}

internal abstract class WasmShaderBase : IWasmShader
{
    private readonly WasmGpuRendererBase renderer;
    private int createdOnGpu;
    private int disposed;

    protected string vsSource = string.Empty;
    protected string fsSource = string.Empty;
    protected readonly List<(string UniformName, int Unit)> textureBindings = [];
    protected readonly List<(string BlockName, int BlockId)> customUboBindings = [];

    protected WasmGpuRendererBase Renderer => renderer;

    public string Name { get; }
    public int ShaderId { get; }
    public bool IsLoaded => Volatile.Read(ref createdOnGpu) != 0;
    public bool IsBound { get; private set; }

    protected WasmShaderBase(WasmGpuRendererBase renderer, string name)
    {
        this.renderer = renderer;
        Name = name;
        ShaderId = renderer.AllocateShaderId();
    }

    protected void ScheduleCreate()
        => renderer.ScheduleExpensiveOperation(new ScheduledDelegate(EnsureCreated));

    public void EnsureCreated()
    {
        if (Volatile.Read(ref disposed) != 0)
            return;

        if (Interlocked.CompareExchange(ref createdOnGpu, 1, 0) == 0)
            renderer.EnqueueCreateShader(ShaderId, Name, vsSource, fsSource, textureBindings, customUboBindings);
    }

    public void Bind()
    {
        if (IsBound)
            return;

        EnsureCreated();
        renderer.BindShader(this);
        IsBound = true;
    }

    public void Unbind()
    {
        if (!IsBound)
            return;

        renderer.UnbindShader(this);
        IsBound = false;
    }

    public void BindUniformBlock(string blockName, IUniformBuffer buffer)
    {
        if (blockName == "g_GlobalUniforms")
            renderer.UploadGlobalUniformBuffer(buffer);
        else
            renderer.BindCustomUniformBuffer(blockName, buffer);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;

        if (Volatile.Read(ref createdOnGpu) != 0)
            renderer.EnqueueDeleteShader(ShaderId);
    }
}
