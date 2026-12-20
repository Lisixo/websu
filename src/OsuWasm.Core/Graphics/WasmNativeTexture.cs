using System.Runtime.InteropServices;
using osu.Framework.Graphics.Rendering;
using osu.Framework.Graphics.Textures;
using osuTK.Graphics;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace OsuWasm.Core.Graphics;

internal sealed class WasmNativeTexture : INativeTexture
{
    private readonly WasmGpuRendererBase renderer;
    private readonly object uploadLock = new();
    private readonly Queue<ITextureUpload> pendingUploads = new();
    private Color4? pendingInitColour;
    private int glTextureId;
    private int disposeScheduled;
    private volatile bool available = true;

    internal int GlTextureId => Volatile.Read(ref glTextureId);

    public IRenderer Renderer => renderer;
    public TextureFilteringMode FilteringMode { get; }
    public TexturePixelFormat PixelFormat { get; }
    public string Identifier { get; }
    public int MaxSize => renderer.MaxTextureSize;
    public int Width { get; set; }
    public int Height { get; set; }
    public int? MipLevel { get; set; }
    public bool Available => available;
    public bool BypassTextureUploadQueueing { get; set; }
    public bool UploadComplete
    {
        get
        {
            lock (uploadLock)
                return pendingUploads.Count == 0;
        }
    }
    public bool IsQueuedForUpload { get; set; }
    ulong INativeTexture.TotalBindCount { get; set; }
    public ulong BindCount { get; private set; }

    public WasmNativeTexture(
        WasmGpuRendererBase renderer,
        int width,
        int height,
        TextureFilteringMode filteringMode,
        Color4? initialisationColour = null,
        TexturePixelFormat pixelFormat = TexturePixelFormat.R8G8B8A8Float)
    {
        this.renderer = renderer;
        Width = Math.Max(1, width);
        Height = Math.Max(1, height);
        FilteringMode = filteringMode;
        PixelFormat = pixelFormat;
        Identifier = $"wasm_tex_{Guid.NewGuid():N}";
        pendingInitColour = initialisationColour;

        if (Platform.WasmMainThread.IsMainThread)
            EnsureGlTexture();
    }

    internal int EnsureGlTexture()
    {
        if (!available)
            return 0;

        int id = Volatile.Read(ref glTextureId);
        if (id > 0)
            return id;

        lock (uploadLock)
        {
            if (!available)
                return 0;

            id = Volatile.Read(ref glTextureId);
            if (id > 0)
                return id;

            id = renderer.AllocateTextureId();
            Volatile.Write(ref glTextureId, id);
            renderer.EnqueueCreateTexture(id, Width, Height, (int)FilteringMode, (int)PixelFormat);

            if (pendingInitColour.HasValue && id > 0)
            {
                var c = pendingInitColour.Value;
                pendingInitColour = null;
                byte r = (byte)Math.Clamp((int)(c.R * 255f), 0, 255);
                byte g = (byte)Math.Clamp((int)(c.G * 255f), 0, 255);
                byte b = (byte)Math.Clamp((int)(c.B * 255f), 0, 255);
                byte a = (byte)Math.Clamp((int)(c.A * 255f), 0, 255);
                var pixel = new Rgba32(r, g, b, a);
                using var img = new Image<Rgba32>(Width, Height, pixel);
                if (img.DangerousTryGetSinglePixelMemory(out var mem))
                {
                    Span<byte> bytes = MemoryMarshal.AsBytes(mem.Span);
                    renderer.EnqueueUploadTexture(id, 0, 0, Width, Height, bytes);
                }
            }

            return id;
        }
    }

    internal void ResizeBacking(int width, int height)
    {
        int clampedW = Math.Clamp(width, 1, MaxSize);
        int clampedH = Math.Clamp(height, 1, MaxSize);
        Width = clampedW;
        Height = clampedH;
        int id = Volatile.Read(ref glTextureId);
        if (available && id > 0)
            renderer.EnqueueResizeTexture(id, clampedW, clampedH);
    }

    public void SetData(ITextureUpload upload)
    {
        if (!available)
        {
            upload.Dispose();
            return;
        }

        if (BypassTextureUploadQueueing && Platform.WasmMainThread.IsMainThread)
        {
            UploadSingle(upload);
            upload.Dispose();
            return;
        }

        lock (uploadLock)
        {
            if (!available)
            {
                upload.Dispose();
                return;
            }
            pendingUploads.Enqueue(upload);
        }

        renderer.EnqueueTextureUpload(this);
    }

    public void FlushUploads()
    {
        while (Upload())
        {
        }
    }

    public bool Upload()
    {
        if (!available)
            return false;

        ITextureUpload? upload;
        bool hasMore;
        lock (uploadLock)
        {
            if (pendingUploads.Count == 0)
                return false;
            upload = pendingUploads.Dequeue();
            hasMore = pendingUploads.Count > 0;
        }

        using (upload)
            UploadSingle(upload);

        return hasMore;
    }

    private void UploadSingle(ITextureUpload upload)
    {
        if (upload.Level > 0)
            return;

        if (upload is Platform.WasmEncodedTextureUpload encoded)
        {
            byte[] bytes = encoded.EncodedBytes;
            if (bytes.Length == 0)
                return;

            int encodedId = EnsureGlTexture();
            if (encodedId <= 0)
                return;

            var encodedBounds = upload.Bounds;
            int ex = encodedBounds.Width > 0 ? encodedBounds.X : 0;
            int ey = encodedBounds.Height > 0 ? encodedBounds.Y : 0;
            int ew = encodedBounds.Width > 0 ? encodedBounds.Width : Width;
            int eh = encodedBounds.Height > 0 ? encodedBounds.Height : Height;
            renderer.EnqueueUploadEncodedTexture(encodedId, ex, ey, ew, eh, (byte)encoded.Mime, bytes);
            return;
        }

        if (upload.Data.Length == 0)
            return;

        int id = EnsureGlTexture();
        if (id <= 0)
            return;

        var bounds = upload.Bounds;
        int x = bounds.Width > 0 ? bounds.X : 0;
        int y = bounds.Height > 0 ? bounds.Y : 0;
        int w = bounds.Width > 0 ? bounds.Width : Width;
        int h = bounds.Height > 0 ? bounds.Height : Height;
        int pixelCount = w * h;

        if (pixelCount > 0 && upload.Data.Length >= pixelCount)
        {
            ReadOnlySpan<byte> pixels = MemoryMarshal.AsBytes(upload.Data.Slice(0, pixelCount));
            renderer.EnqueueUploadTexture(id, x, y, w, h, pixels);
        }
    }

    public bool Bind(int unit)
    {
        if (!available)
            return false;
        int id = EnsureGlTexture();
        FlushUploads();
        if (id <= 0)
            return false;
        BindCount++;
        renderer.EnqueueBindTexture(id, unit);
        return true;
    }

    public int GetByteSize() => Width * Height * (PixelFormat == TexturePixelFormat.R8G8B8A8Float ? 4 : (PixelFormat == TexturePixelFormat.R16Float ? 2 : 1));

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposeScheduled, 1) != 0)
            return;

        renderer.ScheduleDisposal(static texture => texture.disposeOnDrawThread(), this);
        GC.SuppressFinalize(this);
    }

    ~WasmNativeTexture()
    {
        if (Interlocked.Exchange(ref disposeScheduled, 1) != 0)
            return;

        renderer.ScheduleDisposal(static texture => texture.disposeOnDrawThread(), this);
    }

    private void disposeOnDrawThread()
    {
        lock (uploadLock)
        {
            if (!available)
                return;

            available = false;

            while (pendingUploads.Count > 0)
                pendingUploads.Dequeue().Dispose();
        }

        int id = Interlocked.Exchange(ref glTextureId, 0);
        if (id > 0)
            renderer.EnqueueDeleteTexture(id);
    }
}
