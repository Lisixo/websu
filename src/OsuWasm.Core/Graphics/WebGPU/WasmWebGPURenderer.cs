using osu.Framework.Graphics.Rendering;
using osu.Framework.Graphics.Shaders;
using OsuWasm.Core.Interop;

namespace OsuWasm.Core.Graphics.WebGPU;

/// <summary>
/// WebGPU renderer implementation using Vulkan GLSL 450 shaders translated to WGSL on the client.
/// </summary>
public sealed class WasmWebGPURenderer : WasmGpuRendererBase
{
    public override bool IsDepthRangeZeroToOne => true;
    public override bool IsUvOriginTopLeft => true;
    public override bool IsClipSpaceYInverted => false;

    protected override WasmRenderBackend BackendKind => WasmRenderBackend.WebGPU;

    protected override IShaderPart CreateShaderPart(IShaderStore store, string name, byte[]? rawData, ShaderPartType partType)
        => new WasmWebGPUShaderPart(store, name, rawData, partType);

    protected override IShader CreateShader(string name, IShaderPart[] parts, ShaderCompilationStore compilationStore)
        => new WasmWebGPUShader(this, name, parts);
}
