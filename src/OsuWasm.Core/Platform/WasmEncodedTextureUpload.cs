using osu.Framework.Graphics.Textures;
using OsuWasm.Core.Interop;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace OsuWasm.Core.Platform;

/// <summary>
/// Carries raw encoded image bytes (PNG/JPEG/WebP) directly to the browser GPU upload path,
/// avoiding CPU decoding in WASM unless a caller explicitly requests pixel data.
/// </summary>
public sealed class WasmEncodedTextureUpload : TextureUpload
{
    private readonly object decodeLock = new();
    private Image<Rgba32>? lazyDecodedImage;
    private Rgba32[]? lazyContiguousPixels;

    public byte[] EncodedBytes { get; private set; }
    public int EncodedWidth { get; }
    public int EncodedHeight { get; }
    internal WasmImageMime Mime { get; }

    internal WasmEncodedTextureUpload(byte[] encodedBytes, int width, int height, WasmImageMime mime)
    {
        EncodedBytes = encodedBytes;
        EncodedWidth = width;
        EncodedHeight = height;
        Mime = mime;
    }

    public ReadOnlySpan<Rgba32> GetOrDecodePixelData()
    {
        lock (decodeLock)
        {
            if (lazyContiguousPixels != null)
                return lazyContiguousPixels;

            if (lazyDecodedImage == null)
            {
                if (EncodedBytes.Length == 0)
                    return ReadOnlySpan<Rgba32>.Empty;

                lazyDecodedImage = Image.Load<Rgba32>(EncodedBytes);
            }

            if (lazyDecodedImage.DangerousTryGetSinglePixelMemory(out var mem))
                return mem.Span;

            var pixels = new Rgba32[lazyDecodedImage.Width * lazyDecodedImage.Height];
            lazyDecodedImage.CopyPixelDataTo(pixels);
            lazyContiguousPixels = pixels;
            return pixels;
        }
    }

    protected override void Dispose(bool isDisposing)
    {
        lock (decodeLock)
        {
            lazyDecodedImage?.Dispose();
            lazyDecodedImage = null;
            lazyContiguousPixels = null;
            EncodedBytes = Array.Empty<byte>();
        }

        base.Dispose(isDisposing);
    }
}

public static class WasmTextureUploadShim
{
    public static int GetWidth(TextureUpload upload)
        => upload is WasmEncodedTextureUpload encoded ? encoded.EncodedWidth : upload.Width;

    public static int GetHeight(TextureUpload upload)
        => upload is WasmEncodedTextureUpload encoded ? encoded.EncodedHeight : upload.Height;

    public static ReadOnlySpan<Rgba32> GetData(TextureUpload upload)
        => upload is WasmEncodedTextureUpload encoded ? encoded.GetOrDecodePixelData() : upload.Data;
}
