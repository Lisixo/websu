using osu.Framework.Graphics.Rendering;
using osu.Framework.Graphics.Shaders;
using OsuWasm.Core.Interop;

namespace OsuWasm.Core.Graphics.WebGL;

/// <summary>
/// WebGL 2 renderer implementation with std140 UBOs, FBOs, dynamic GLSL ES 3.00 shaders, and generic vertex layouts.
/// </summary>
public sealed class WasmWebGL2Renderer : WasmGpuRendererBase
{
    // Matches OpenGL / WebGL2 conventions (see osu.Framework.Graphics.OpenGL.GLRenderer)
    public override bool IsDepthRangeZeroToOne => false;
    public override bool IsUvOriginTopLeft => false;
    public override bool IsClipSpaceYInverted => false;

    protected override WasmRenderBackend BackendKind => WasmRenderBackend.WebGL2;

    protected override IShaderPart CreateShaderPart(IShaderStore store, string name, byte[]? rawData, ShaderPartType partType)
        => new WasmShaderPart(store, name, rawData, partType);

    protected override IShader CreateShader(string name, IShaderPart[] parts, ShaderCompilationStore compilationStore)
        => new WasmShader(this, name, parts);
}
