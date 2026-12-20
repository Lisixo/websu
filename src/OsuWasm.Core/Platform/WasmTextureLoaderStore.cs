using osu.Framework.Graphics.Textures;
using osu.Framework.IO.Stores;
using OsuWasm.Core.Interop;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace OsuWasm.Core.Platform;

/// <summary>
/// Routes supported images (PNG/JPEG/WebP) to the browser's native createImageBitmap -> GPU upload path,
/// falling back to ImageSharp when createImageBitmap is unavailable or for unsupported formats.
/// </summary>
public sealed class WasmTextureLoaderStore : TextureLoaderStore, IResourceStore<TextureUpload>
{
    private const int MinBrowserDecodeDimension = 0;

    public WasmTextureLoaderStore(IResourceStore<byte[]> store)
        : base(store)
    {
    }

    public new Task<TextureUpload> GetAsync(string name, CancellationToken cancellationToken = default)
        => Task.Run(() => Get(name), cancellationToken);

    public new TextureUpload Get(string name)
    {
        try
        {
            using var stream = GetStream(name);
            if (stream == null)
                return null!;

            if (!RenderBridge.SupportsImageBitmap)
                return new TextureUpload(Image.Load<Rgba32>(stream));

            byte[] bytes = ReadAllBytes(stream);
            if (bytes.Length == 0)
                return null!;

            if (WasmImageHeaderSniffer.TryIdentify(bytes, out int width, out int height, out var mime) &&
                (width > MinBrowserDecodeDimension || height > MinBrowserDecodeDimension))
            {
                return new WasmEncodedTextureUpload(bytes, width, height, mime);
            }

            return new TextureUpload(Image.Load<Rgba32>(bytes));
        }
        catch
        {
            return null!;
        }
    }

    private static byte[] ReadAllBytes(Stream stream)
    {
        if (stream is MemoryStream ms && ms.TryGetBuffer(out ArraySegment<byte> seg))
        {
            int remaining = (int)(ms.Length - ms.Position);
            if (remaining <= 0)
                return Array.Empty<byte>();
            return seg.AsSpan((int)ms.Position, remaining).ToArray();
        }

        if (stream.CanSeek)
        {
            long remaining = stream.Length - stream.Position;
            if (remaining > 0 && remaining <= int.MaxValue)
            {
                byte[] buf = new byte[(int)remaining];
                int offset = 0;
                while (offset < buf.Length)
                {
                    int read = stream.Read(buf, offset, buf.Length - offset);
                    if (read == 0)
                        break;
                    offset += read;
                }
                return offset == buf.Length ? buf : buf.AsSpan(0, offset).ToArray();
            }
        }

        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    protected override Image<TPixel> ImageFromStream<TPixel>(Stream stream)
        => Image.Load<TPixel>(stream);
}
