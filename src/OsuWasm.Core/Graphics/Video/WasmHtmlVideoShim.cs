using System.Reflection;
using osu.Framework.Graphics.Animations;
using osu.Framework.Graphics.Shaders;
using osu.Framework.Graphics.Video;
using osuTK;

namespace OsuWasm.Core.Graphics.Video;

/// <summary>
/// IL-patched shims routing osu.Framework's Video and VideoSprite to WasmHtmlVideoDecoder
/// and standard RGBA TEXTURE_2 sampling without FFmpeg.
/// </summary>
public static class WasmHtmlVideoShim
{
    private static readonly FieldInfo? videoDecoderField =
        typeof(osu.Framework.Graphics.Video.Video).GetField("decoder", BindingFlags.Instance | BindingFlags.NonPublic);

    private static readonly PropertyInfo? animationDurationProperty =
        typeof(AnimationClockComposite).GetProperty(nameof(AnimationClockComposite.Duration), BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

    public static IShader LoadVideoSpriteShader(ShaderManager shaders, string vertex, string fragment)
        => shaders.Load(vertex, FragmentShaderDescriptor.TEXTURE);

    public static void SetDurationAndAttach(AnimationClockComposite composite, double duration)
    {
        SetDurationDirect(composite, duration);

        if (composite is osu.Framework.Graphics.Video.Video video
            && videoDecoderField?.GetValue(video) is WasmHtmlVideoDecoder htmlDecoder)
        {
            htmlDecoder.AttachVideo(video);
        }
    }

    internal static void SetDurationDirect(AnimationClockComposite composite, double duration)
        => animationDurationProperty?.SetValue(composite, duration);

    public static void StartDecoding(VideoDecoder decoder)
    {
        if (decoder is WasmHtmlVideoDecoder htmlDecoder)
            htmlDecoder.StartHtmlDecoding();
        else
            decoder.StartDecoding();
    }

    public static double GetDuration(VideoDecoder decoder)
        => decoder is WasmHtmlVideoDecoder htmlDecoder ? htmlDecoder.HtmlDuration : decoder.Duration;

    public static VideoDecoder.DecoderState GetState(VideoDecoder decoder)
    {
        if (decoder is WasmHtmlVideoDecoder htmlDecoder)
        {
            htmlDecoder.SyncFrame();
            return htmlDecoder.HtmlState;
        }

        return decoder.State;
    }

    public static bool GetIsRunning(VideoDecoder decoder)
        => decoder is WasmHtmlVideoDecoder htmlDecoder ? htmlDecoder.HtmlIsRunning : decoder.IsRunning;

    public static bool GetIsFaulted(VideoDecoder decoder)
        => decoder is WasmHtmlVideoDecoder htmlDecoder ? htmlDecoder.HtmlIsFaulted : decoder.IsFaulted;

    public static float GetLastDecodedFrameTime(VideoDecoder decoder)
        => decoder is WasmHtmlVideoDecoder htmlDecoder ? htmlDecoder.HtmlLastDecodedFrameTime : decoder.LastDecodedFrameTime;

    public static bool GetCanSeek(VideoDecoder decoder)
        => decoder is WasmHtmlVideoDecoder htmlDecoder ? htmlDecoder.HtmlCanSeek : decoder.CanSeek;

    public static void Seek(VideoDecoder decoder, double targetTimestamp)
    {
        if (decoder is WasmHtmlVideoDecoder htmlDecoder)
            htmlDecoder.SeekHtml(targetTimestamp);
        else
            decoder.Seek(targetTimestamp);
    }

    public static IEnumerable<DecodedFrame> GetDecodedFrames(VideoDecoder decoder)
        => decoder is WasmHtmlVideoDecoder htmlDecoder ? htmlDecoder.GetHtmlDecodedFrames() : decoder.GetDecodedFrames();

    public static void ReturnFrames(VideoDecoder decoder, IEnumerable<DecodedFrame> frames)
    {
        if (decoder is WasmHtmlVideoDecoder htmlDecoder)
            htmlDecoder.ReturnHtmlFrames(frames);
        else
            decoder.ReturnFrames(frames);
    }

    public static Matrix3 GetConversionMatrix(VideoDecoder decoder)
        => decoder is WasmHtmlVideoDecoder htmlDecoder ? htmlDecoder.GetHtmlConversionMatrix() : decoder.GetConversionMatrix();
}
