using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;

namespace OsuWasm.Core.Interop;

internal static partial class AudioBridge
{
  private const string JSPATH = "bridge/audio.js";
  [SupportedOSPlatform("browser")]
  private static partial class Imports
  {
    [JSImport("initAudio", JSPATH)]
    internal static partial bool InitAudio();

    [JSImport("audioCreateBuffer", JSPATH)]
    internal static partial int AudioCreateBuffer([JSMarshalAs<JSType.MemoryView>] Span<byte> encodedBytes, [JSMarshalAs<JSType.MemoryView>] Span<byte> outInfoBytes);

    [JSImport("audioFreeBuffer", JSPATH)]
    internal static partial void AudioFreeBuffer(int bufferId);

    [JSImport("audioCreateChannelWithId", JSPATH)]
    internal static partial void AudioCreateChannelWithId(int jsChannelId, int bufferId);

    [JSImport("audioFreeChannel", JSPATH)]
    internal static partial void AudioFreeChannel(int jsChannelId);

    [JSImport("audioPlayChannel", JSPATH)]
    internal static partial void AudioPlayChannel(int jsChannelId, double offsetSec, bool loop, float volume, float pan, float rate, bool reverse);

    [JSImport("audioPauseChannel", JSPATH)]
    internal static partial double AudioPauseChannel(int jsChannelId);

    [JSImport("audioSeekChannel", JSPATH)]
    internal static partial void AudioSeekChannel(int jsChannelId, double posSec);

    [JSImport("audioSetChannelParams", JSPATH)]
    internal static partial void AudioSetChannelParams(int jsChannelId, float volume, float pan, float rate, bool loop, bool reverse);

    [JSImport("audioPollChannel", JSPATH)]
    internal static partial bool AudioPollChannel(int jsChannelId, [JSMarshalAs<JSType.MemoryView>] Span<byte> outStateBytes);

    [JSImport("audioSyncClock", JSPATH)]
    internal static partial void AudioSyncClock([JSMarshalAs<JSType.MemoryView>] Span<byte> outClockBytes);

    [JSImport("audioGetChannelLevel", JSPATH)]
    internal static partial bool AudioGetChannelLevel(int jsChannelId, [JSMarshalAs<JSType.MemoryView>] Span<byte> outStereoBytes);

    [JSImport("audioGetChannelFft", JSPATH)]
    internal static partial int AudioGetChannelFft(int jsChannelId, [JSMarshalAs<JSType.MemoryView>] Span<byte> outBinsBytes);

    [JSImport("audioReadPcm", JSPATH)]
    internal static partial int AudioReadPcm(int bufferId, int startFrame, [JSMarshalAs<JSType.MemoryView>] Span<byte> outFloatBytes);
  }

      public static bool InitAudio()
        => OperatingSystem.IsBrowser() && Imports.InitAudio();

    public static int AudioCreateBuffer(Span<byte> encodedBytes, Span<byte> outInfoBytes)
        => OperatingSystem.IsBrowser() ? Imports.AudioCreateBuffer(encodedBytes, outInfoBytes) : 0;

    public static void AudioFreeBuffer(int bufferId)
    {
        if (OperatingSystem.IsBrowser()) Imports.AudioFreeBuffer(bufferId);
    }

    public static void AudioCreateChannelWithId(int jsChannelId, int bufferId)
    {
        if (OperatingSystem.IsBrowser()) Imports.AudioCreateChannelWithId(jsChannelId, bufferId);
    }

    public static void AudioFreeChannel(int jsChannelId)
    {
        if (OperatingSystem.IsBrowser()) Imports.AudioFreeChannel(jsChannelId);
    }

    public static void AudioPlayChannel(int jsChannelId, double offsetSec, bool loop, float volume, float pan, float rate, bool reverse)
    {
        if (OperatingSystem.IsBrowser()) Imports.AudioPlayChannel(jsChannelId, offsetSec, loop, volume, pan, rate, reverse);
    }

    public static double AudioPauseChannel(int jsChannelId)
        => OperatingSystem.IsBrowser() ? Imports.AudioPauseChannel(jsChannelId) : 0.0;

    public static void AudioSeekChannel(int jsChannelId, double posSec)
    {
        if (OperatingSystem.IsBrowser()) Imports.AudioSeekChannel(jsChannelId, posSec);
    }

    public static void AudioSetChannelParams(int jsChannelId, float volume, float pan, float rate, bool loop, bool reverse)
    {
        if (OperatingSystem.IsBrowser()) Imports.AudioSetChannelParams(jsChannelId, volume, pan, rate, loop, reverse);
    }

    public static bool AudioPollChannel(int jsChannelId, Span<byte> outStateBytes)
        => OperatingSystem.IsBrowser() && Imports.AudioPollChannel(jsChannelId, outStateBytes);

    public static void AudioSyncClock(Span<byte> outClockBytes)
    {
        if (OperatingSystem.IsBrowser()) Imports.AudioSyncClock(outClockBytes);
    }

    public static bool AudioGetChannelLevel(int jsChannelId, Span<byte> outStereoBytes)
        => OperatingSystem.IsBrowser() && Imports.AudioGetChannelLevel(jsChannelId, outStereoBytes);

    public static int AudioGetChannelFft(int jsChannelId, Span<byte> outBinsBytes)
        => OperatingSystem.IsBrowser() ? Imports.AudioGetChannelFft(jsChannelId, outBinsBytes) : 0;

    public static int AudioReadPcm(int bufferId, int startFrame, Span<byte> outFloatBytes)
        => OperatingSystem.IsBrowser() ? Imports.AudioReadPcm(bufferId, startFrame, outFloatBytes) : 0;
}