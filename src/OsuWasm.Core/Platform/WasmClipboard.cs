using osu.Framework.Platform;
using OsuWasm.Core.Interop;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace OsuWasm.Core.Platform;

public sealed class WasmClipboard : Clipboard
{
    private readonly object syncLock = new();
    private string? text;
    private Image? image;

    public override string? GetText()
    {
        lock (syncLock)
            return text;
    }

    public override void SetText(string text)
    {
        string value = text ?? string.Empty;
        lock (syncLock)
        {
            image?.Dispose();
            image = null;
            this.text = value;
        }

        WasmMainThread.Post(() => FeatureBridge.ClipboardWriteText(value));
    }

    /// <summary>
    /// Updates the managed clipboard mirror from a browser paste event without echoing back to JS.
    /// </summary>
    public void SyncTextFromBrowser(string? text)
    {
        lock (syncLock)
        {
            image?.Dispose();
            image = null;
            this.text = text;
        }
    }

    public override Image<TPixel>? GetImage<TPixel>()
    {
        lock (syncLock)
            return image?.CloneAs<TPixel>();
    }

    public override bool SetImage(Image image)
    {
        if (image == null)
            return false;

        Image<Rgba32> cloned = image.CloneAs<Rgba32>();
        byte[]? pngBytes = null;
        try
        {
            using var ms = new MemoryStream();
            cloned.SaveAsPng(ms);
            pngBytes = ms.ToArray();
        }
        catch
        {
            // Keep the managed clipboard copy even if PNG encoding for browser clipboard fails.
        }

        lock (syncLock)
        {
            text = null;
            this.image?.Dispose();
            this.image = cloned;
        }

        if (pngBytes is { Length: > 0 })
            WasmMainThread.Post(() => FeatureBridge.ClipboardWriteImagePng(pngBytes));

        return true;
    }
}
