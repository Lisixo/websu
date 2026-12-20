using System.Collections.Concurrent;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Primitives;
using osu.Framework.Graphics.Rendering;
using osu.Framework.Graphics.Shaders;
using osu.Framework.Graphics.Textures;
using osu.Framework.Platform;
using osuTK;
using osuTK.Graphics;
using OsuWasm.Core.Interop;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace OsuWasm.Core.Graphics;

/// <summary>
/// Shared browser-wasm GPU renderer base handling resource IDs, UBO dirty tracking,
/// vertex batching, render command encoding, and osu.Framework state mapping.
/// </summary>
public abstract class WasmGpuRendererBase : Renderer
{
    protected readonly WasmRenderCommandBuffer CmdBuffer = new();
    private byte[] globalUboScratch = new byte[512];
    private byte[] customUboScratch = new byte[256];
    private readonly ConcurrentDictionary<string, int> uniformBlockIds = new(StringComparer.Ordinal);
    private readonly Dictionary<int, (IUniformBuffer Buffer, uint Version)> lastUploadedUbos = new();
    private readonly HashSet<int> registeredVertexLayouts = new();
    private IUniformBuffer? lastGlobalUniformBuffer;
    private uint lastGlobalUniformVersion;

    private unsafe byte* pendingVertexPtr;
    private int pendingVertexByteLength;
    private int pendingVertexCount;
    private int pendingQuadCount;
    private bool pendingIsIndexedQuad;
    private int pendingVertexLayoutId;
    private PrimitiveTopology pendingTopology;

    private int nextTextureId;
    private int nextFrameBufferId;
    private int nextShaderId;
    private int nextUniformBlockId;

    protected WasmGpuRendererBase()
    {
        uniformBlockIds["g_GlobalUniforms"] = 0;
    }

    internal int AllocateTextureId() => Interlocked.Increment(ref nextTextureId);
    internal int AllocateFrameBufferId() => Interlocked.Increment(ref nextFrameBufferId);
    internal int AllocateShaderId() => Interlocked.Increment(ref nextShaderId);

    internal int GetOrCreateUniformBlockId(string blockName)
        => uniformBlockIds.GetOrAdd(blockName, _ => Interlocked.Increment(ref nextUniformBlockId));

    internal void EnqueueResize(int width, int height) => CmdBuffer.WriteResizeSurface(width, height);
    internal void EnqueueCreateTexture(int texId, int width, int height, int filteringMode, int pixelFormat) => CmdBuffer.WriteCreateTexture(texId, width, height, filteringMode, pixelFormat);
    internal void EnqueueResizeTexture(int texId, int width, int height) => CmdBuffer.WriteResizeTexture(texId, width, height);
    internal void EnqueueUploadTexture(int texId, int x, int y, int width, int height, ReadOnlySpan<byte> rgba) => CmdBuffer.WriteUploadTexture(texId, x, y, width, height, rgba);
    internal void EnqueueUploadEncodedTexture(int texId, int x, int y, int width, int height, byte mimeId, ReadOnlySpan<byte> encodedBytes) => CmdBuffer.WriteUploadEncodedTexture(texId, x, y, width, height, mimeId, encodedBytes);
    internal void EnqueueUploadVideoTexture(int texId, int videoId) => CmdBuffer.WriteUploadVideoTexture(texId, videoId);
    internal void EnqueueBindTexture(int texId, int unit) => CmdBuffer.WriteBindTexture(texId, unit);
    internal void EnqueueDeleteTexture(int texId) => CmdBuffer.WriteDeleteTexture(texId);
    internal void EnqueueCreateFrameBuffer(int fboId, int texId, bool withDepthStencil) => CmdBuffer.WriteCreateFrameBuffer(fboId, texId, withDepthStencil);
    internal void EnqueueResizeFrameBuffer(int fboId, int texId, int width, int height, bool withDepthStencil) => CmdBuffer.WriteResizeFrameBuffer(fboId, texId, width, height, withDepthStencil);
    internal void EnqueueDeleteFrameBuffer(int fboId) => CmdBuffer.WriteDeleteFrameBuffer(fboId);

    internal void EnqueueCreateShader(
        int shaderId,
        string name,
        string vsSource,
        string fsSource,
        IReadOnlyList<(string UniformName, int Unit)> textureBindings,
        IReadOnlyList<(string BlockName, int BlockId)> customUboBindings)
        => CmdBuffer.WriteCreateShader(shaderId, name, vsSource, fsSource, textureBindings, customUboBindings);

    internal void EnqueueDeleteShader(int shaderId) => CmdBuffer.WriteDeleteShader(shaderId);

    internal void EnsureVertexLayoutRegistered(WasmVertexLayoutDescriptor layout)
    {
        if (registeredVertexLayouts.Add(layout.LayoutId))
            CmdBuffer.WriteRegisterVertexLayout(layout);
    }

    protected abstract WasmRenderBackend BackendKind { get; }

    protected override void Initialise(IGraphicsSurface graphicsSurface)
    {
        var size = graphicsSurface.GetDrawableSize();
        RenderBridge.InitRenderer(BackendKind, size.Width, size.Height);
        var caps = RenderBridge.QueryCapabilities();
        if (caps.MaxTextureSize > 0)
            MaxTextureSize = Math.Clamp(caps.MaxTextureSize, 1024, 16384);
    }

    protected virtual void FlushCommands()
        => CmdBuffer.Flush(RenderBridge.ExecuteRenderCommands);

    protected internal override bool VerticalSync { get; set; } = true;
    protected internal override bool AllowTearing { get; set; }

    protected internal override void BeginFrame(Vector2 windowSize)
    {
        CmdBuffer.BeginFrame();
        lastUploadedUbos.Clear();
        lastGlobalUniformBuffer = null;
        lastGlobalUniformVersion = 0;
        base.BeginFrame(windowSize);
    }

    internal void UploadGlobalUniformBuffer(IUniformBuffer buffer)
    {
        if (buffer is not IWasmUniformBuffer wasmBuf)
            return;

        uint ver = wasmBuf.Version;
        if (ReferenceEquals(lastGlobalUniformBuffer, buffer) && lastGlobalUniformVersion == ver)
            return;

        wasmBuf.CopyBytesTo(ref globalUboScratch, out int len);
        CmdBuffer.WriteUpdateGlobalUniforms(globalUboScratch.AsSpan(0, len));
        lastGlobalUniformBuffer = buffer;
        lastGlobalUniformVersion = ver;
    }

    internal void BindCustomUniformBuffer(string blockName, IUniformBuffer buffer)
    {
        int blockId = GetOrCreateUniformBlockId(blockName);
        if (buffer is IWasmUniformBuffer wasmBuf)
        {
            uint ver = wasmBuf.Version;
            if (lastUploadedUbos.TryGetValue(blockId, out var prev) &&
                ReferenceEquals(prev.Buffer, buffer) &&
                prev.Version == ver)
            {
                BindUniformBuffer(blockName, buffer);
                return;
            }

            FlushCurrentBatch(FlushBatchSource.BindBuffer);
            UploadNamedUniformBuffer(blockId, wasmBuf);
            lastUploadedUbos[blockId] = (buffer, ver);
        }

        BindUniformBuffer(blockName, buffer);
    }

    private void UploadNamedUniformBuffer(int blockId, IWasmUniformBuffer wasmBuf)
    {
        wasmBuf.CopyBytesTo(ref customUboScratch, out int len);
        CmdBuffer.WriteUpdateNamedUniforms(blockId, customUboScratch.AsSpan(0, len));
    }

    internal unsafe void SubmitQuadSpan(int layoutId, ReadOnlySpan<byte> quadVertexBytes, int quadCount)
    {
        if (quadVertexBytes.Length == 0 || quadCount <= 0)
            return;

        fixed (byte* ptr = quadVertexBytes)
        {
            pendingVertexPtr = ptr;
            pendingVertexByteLength = quadVertexBytes.Length;
            pendingVertexCount = quadCount * 6;
            pendingQuadCount = quadCount;
            pendingIsIndexedQuad = true;
            pendingVertexLayoutId = layoutId;
            pendingTopology = PrimitiveTopology.Triangles;

            try
            {
                DrawVertices(PrimitiveTopology.Triangles, 0, pendingVertexCount);
            }
            finally
            {
                pendingVertexPtr = null;
                pendingVertexByteLength = 0;
                pendingVertexCount = 0;
                pendingQuadCount = 0;
                pendingIsIndexedQuad = false;
            }
        }
    }

    internal unsafe void SubmitVertexSpan(int layoutId, ReadOnlySpan<byte> vertexBytes, int vertexCount, PrimitiveTopology topology)
    {
        if (vertexBytes.Length == 0 || vertexCount <= 0)
            return;

        fixed (byte* ptr = vertexBytes)
        {
            pendingVertexPtr = ptr;
            pendingVertexByteLength = vertexBytes.Length;
            pendingVertexCount = vertexCount;
            pendingQuadCount = 0;
            pendingIsIndexedQuad = false;
            pendingVertexLayoutId = layoutId;
            pendingTopology = topology;

            try
            {
                DrawVertices(topology, 0, vertexCount);
            }
            finally
            {
                pendingVertexPtr = null;
                pendingVertexByteLength = 0;
                pendingVertexCount = 0;
            }
        }
    }

    public override unsafe void DrawVerticesImplementation(PrimitiveTopology topology, int vertexStart, int verticesCount)
    {
        if (pendingVertexPtr == null || pendingVertexCount <= 0 || pendingVertexByteLength <= 0)
            return;

        var span = new ReadOnlySpan<byte>(pendingVertexPtr, pendingVertexByteLength);
        if (pendingIsIndexedQuad)
            CmdBuffer.WriteDrawIndexedQuads(pendingVertexLayoutId, pendingQuadCount, span);
        else
            CmdBuffer.WriteDrawVertices(pendingVertexLayoutId, pendingVertexCount, (int)pendingTopology, span);
    }

    protected internal override Image<Rgba32> TakeScreenshot() => new(1, 1);

    protected override IVertexBatch<TVertex> CreateLinearBatch<TVertex>(int size, int maxBuffers, PrimitiveTopology topology)
        => new WasmVertexBatch<TVertex>(this, size, topology, isQuad: false);

    protected override IVertexBatch<TVertex> CreateQuadBatch<TVertex>(int size, int maxBuffers)
        => new WasmVertexBatch<TVertex>(this, size, PrimitiveTopology.Triangles, isQuad: true);

    protected override IUniformBuffer<TData> CreateUniformBuffer<TData>()
        => new WasmUniformBuffer<TData>();

    protected override IShaderStorageBufferObject<TData> CreateShaderStorageBufferObject<TData>(int uboSize, int ssboSize)
        => new WasmShaderStorageBufferObject<TData>(ssboSize);

    protected override INativeTexture CreateNativeTexture(int width, int height, bool manualMipmaps = false, TextureFilteringMode filteringMode = TextureFilteringMode.Linear, Color4? initialisationColour = null)
        => new WasmNativeTexture(this, width, height, filteringMode, initialisationColour);

    protected override INativeTexture CreateNativeVideoTexture(int width, int height)
        => new WasmNativeTexture(this, width, height, TextureFilteringMode.Linear);

    public override IFrameBuffer CreateFrameBuffer(TexturePixelFormat textureFormat = TexturePixelFormat.R8G8B8A8Float, RenderBufferFormat[]? renderBufferFormats = null, TextureFilteringMode filteringMode = TextureFilteringMode.Linear)
        => new WasmFrameBuffer(this, textureFormat, renderBufferFormats, filteringMode);

    protected internal override void SwapBuffers() => FlushCommands();
    protected internal override void WaitUntilIdle() { }
    protected internal override void WaitUntilNextFrameReady() { }
    protected internal override void MakeCurrent() { }
    protected internal override void ClearCurrent() { }

    protected override void ClearImplementation(ClearInfo clearInfo)
    {
        CmdBuffer.WriteClear(
            clearInfo.Colour.R, clearInfo.Colour.G, clearInfo.Colour.B, clearInfo.Colour.A,
            (float)clearInfo.Depth, clearInfo.Stencil, true, true);
    }

    protected override void SetBlendImplementation(BlendingParameters blendingParameters)
    {
        CmdBuffer.WriteSetBlend(
            blendingParameters.IsDisabled,
            MapBlendFactor(blendingParameters.Source),
            MapBlendFactor(blendingParameters.Destination),
            MapBlendFactor(blendingParameters.SourceAlpha),
            MapBlendFactor(blendingParameters.DestinationAlpha),
            MapBlendEquation(blendingParameters.RGBEquation),
            MapBlendEquation(blendingParameters.AlphaEquation));
    }

    protected override void SetBlendMaskImplementation(BlendingMask blendingMask)
    {
        CmdBuffer.WriteSetBlendMask(
            (blendingMask & BlendingMask.Red) != 0,
            (blendingMask & BlendingMask.Green) != 0,
            (blendingMask & BlendingMask.Blue) != 0,
            (blendingMask & BlendingMask.Alpha) != 0);
    }

    protected override void SetViewportImplementation(RectangleI viewport)
    {
        CmdBuffer.WriteSetViewport(viewport.X, viewport.Y, viewport.Width, viewport.Height);
    }

    protected override void SetScissorImplementation(RectangleI scissor)
    {
        CmdBuffer.WriteSetScissor(scissor.X, scissor.Y, scissor.Width, scissor.Height);
    }

    protected override void SetScissorStateImplementation(bool enabled)
    {
        CmdBuffer.WriteSetScissorState(enabled);
    }

    protected override void SetDepthInfoImplementation(DepthInfo depthInfo)
    {
        CmdBuffer.WriteSetDepthInfo(depthInfo.DepthTest, depthInfo.WriteDepth, MapTestFunction(depthInfo.Function));
    }

    protected override void SetStencilInfoImplementation(StencilInfo stencilInfo)
    {
        CmdBuffer.WriteSetStencilInfo(
            stencilInfo.StencilTest,
            MapTestFunction(stencilInfo.TestFunction),
            stencilInfo.TestValue,
            stencilInfo.Mask,
            MapStencilOp(stencilInfo.StencilTestFailOperation),
            MapStencilOp(stencilInfo.DepthTestFailOperation),
            MapStencilOp(stencilInfo.TestPassedOperation));
    }

    protected override bool SetTextureImplementation(INativeTexture? texture, int unit)
    {
        if (texture is WasmNativeTexture wasmTex)
            return wasmTex.Bind(unit);

        CmdBuffer.WriteBindTexture(0, unit);
        return true;
    }

    protected override void SetFrameBufferImplementation(IFrameBuffer? frameBuffer)
    {
        int fboId = frameBuffer is WasmFrameBuffer wasmFbo ? wasmFbo.EnsureGlFrameBuffer() : 0;
        CmdBuffer.WriteBindFrameBuffer(fboId);
    }

    protected override void DeleteFrameBufferImplementation(IFrameBuffer frameBuffer)
    {
        if (frameBuffer is WasmFrameBuffer wasmFbo)
        {
            int id = wasmFbo.TakeGlFrameBufferId();
            if (id > 0)
                EnqueueDeleteFrameBuffer(id);
        }
    }

    protected override void SetShaderImplementation(IShader shader)
    {
        if (shader is IWasmShader wasmShader)
        {
            wasmShader.EnsureCreated();
            CmdBuffer.WriteUseShader(wasmShader.ShaderId);
        }
    }

    protected override void SetUniformImplementation<T>(IUniformWithValue<T> uniform) { }

    protected override void SetUniformBufferImplementation(string blockName, IUniformBuffer buffer)
    {
        if (blockName == "g_GlobalUniforms")
        {
            UploadGlobalUniformBuffer(buffer);
            return;
        }

        if (buffer is IWasmUniformBuffer wasmBuf)
        {
            int blockId = GetOrCreateUniformBlockId(blockName);
            uint ver = wasmBuf.Version;
            if (!lastUploadedUbos.TryGetValue(blockId, out var prev) ||
                !ReferenceEquals(prev.Buffer, buffer) ||
                prev.Version != ver)
            {
                UploadNamedUniformBuffer(blockId, wasmBuf);
                lastUploadedUbos[blockId] = (buffer, ver);
            }
        }
    }

    private static int MapTestFunction(BufferTestFunction fn) => fn switch
    {
        BufferTestFunction.Never => 0x0200,
        BufferTestFunction.LessThan => 0x0201,
        BufferTestFunction.Equal => 0x0202,
        BufferTestFunction.LessThanOrEqual => 0x0203,
        BufferTestFunction.GreaterThan => 0x0204,
        BufferTestFunction.NotEqual => 0x0205,
        BufferTestFunction.GreaterThanOrEqual => 0x0206,
        BufferTestFunction.Always => 0x0207,
        _ => 0x0201
    };

    private static int MapStencilOp(StencilOperation op) => op switch
    {
        StencilOperation.Zero => 0,
        StencilOperation.Invert => 0x150A,
        StencilOperation.Keep => 0x1E00,
        StencilOperation.Replace => 0x1E01,
        StencilOperation.Increase => 0x1E02,
        StencilOperation.Decrease => 0x1E03,
        StencilOperation.IncreaseWrap => 0x8507,
        StencilOperation.DecreaseWrap => 0x8508,
        _ => 0x1E00
    };

    private static int MapBlendFactor(BlendingType type) => type switch
    {
        BlendingType.Zero => 0,
        BlendingType.One => 1,
        BlendingType.SrcColor => 0x0300,
        BlendingType.OneMinusSrcColor => 0x0301,
        BlendingType.SrcAlpha => 0x0302,
        BlendingType.OneMinusSrcAlpha => 0x0303,
        BlendingType.DstAlpha => 0x0304,
        BlendingType.OneMinusDstAlpha => 0x0305,
        BlendingType.DstColor => 0x0306,
        BlendingType.OneMinusDstColor => 0x0307,
        BlendingType.SrcAlphaSaturate => 0x0308,
        BlendingType.ConstantColor => 0x8001,
        BlendingType.OneMinusConstantColor => 0x8002,
        BlendingType.ConstantAlpha => 0x8003,
        BlendingType.OneMinusConstantAlpha => 0x8004,
        _ => 1
    };

    private static int MapBlendEquation(BlendingEquation eq) => eq switch
    {
        BlendingEquation.Subtract => 0x800A,
        BlendingEquation.ReverseSubtract => 0x800B,
        BlendingEquation.Min => 0x8007,
        BlendingEquation.Max => 0x8008,
        _ => 0x8006 // FUNC_ADD
    };
}
