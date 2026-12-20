using osu.Framework.Graphics.Rendering;
using osu.Framework.Graphics.Textures;
using osuTK;

namespace OsuWasm.Core.Graphics;

internal sealed class WasmFrameBuffer : IFrameBuffer
{
    private readonly WasmGpuRendererBase renderer;
    private readonly WasmNativeTexture nativeTexture;
    private readonly bool withDepthStencil;
    private Vector2 size = Vector2.One;
    private int glFrameBufferId;
    private bool disposed;

    internal int TakeGlFrameBufferId() => Interlocked.Exchange(ref glFrameBufferId, 0);
    public Texture Texture { get; }

    public Vector2 Size
    {
        get => size;
        set
        {
            if (value == size)
                return;

            size = value;
            int w = Math.Clamp((int)Math.Ceiling(size.X), 1, renderer.MaxTextureSize);
            int h = Math.Clamp((int)Math.Ceiling(size.Y), 1, renderer.MaxTextureSize);

            Texture.Width = w;
            Texture.Height = h;
            nativeTexture.ResizeBacking(w, h);
            if (!disposed)
            {
                int fboId = EnsureGlFrameBuffer();
                if (fboId > 0)
                    renderer.EnqueueResizeFrameBuffer(fboId, nativeTexture.GlTextureId, w, h, withDepthStencil);
            }
        }
    }

    public WasmFrameBuffer(
        WasmGpuRendererBase renderer,
        TexturePixelFormat textureFormat,
        RenderBufferFormat[]? renderBufferFormats,
        TextureFilteringMode filteringMode)
    {
        this.renderer = renderer;
        withDepthStencil = renderBufferFormats != null && renderBufferFormats.Length > 0;

        nativeTexture = new WasmNativeTexture(renderer, 1, 1, filteringMode, pixelFormat: textureFormat)
        {
            BypassTextureUploadQueueing = true
        };

        Texture = renderer.CreateTexture(nativeTexture);
        if (Platform.WasmMainThread.IsMainThread)
            EnsureGlFrameBuffer();
    }

    internal int EnsureGlFrameBuffer()
    {
        if (disposed)
            return 0;

        int existing = Volatile.Read(ref glFrameBufferId);
        if (existing > 0)
            return existing;

        int texId = nativeTexture.EnsureGlTexture();
        if (texId > 0)
        {
            int allocated = renderer.AllocateFrameBufferId();
            if (Interlocked.CompareExchange(ref glFrameBufferId, allocated, 0) == 0)
            {
                renderer.EnqueueCreateFrameBuffer(allocated, texId, withDepthStencil);
                return allocated;
            }
            return Volatile.Read(ref glFrameBufferId);
        }

        return 0;
    }

    public void Bind()
    {
        renderer.BindFrameBuffer(this);
    }

    public void Unbind()
    {
        renderer.UnbindFrameBuffer(this);
    }

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;

        int id = TakeGlFrameBufferId();
        if (id > 0)
            renderer.EnqueueDeleteFrameBuffer(id);

        renderer.DeleteFrameBuffer(this);
        Texture.Dispose();
        nativeTexture.Dispose();
    }
}
