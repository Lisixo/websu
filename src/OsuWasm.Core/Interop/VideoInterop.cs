using System.Buffers.Binary;
using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;

namespace OsuWasm.Core.Interop;

internal readonly record struct WasmVideoSyncState(
    int Width,
    int Height,
    double DurationMs,
    bool Ready,
    bool HasNewFrame,
    bool Faulted,
    bool Ended,
    float CurrentTimeMs);

internal static partial class VideoBridge
{
    private const string JSPATH = "bridge/video.js";

    [SupportedOSPlatform("browser")]
    private static partial class Imports
    {
        [JSImport("videoCreate", JSPATH)]
        internal static partial void VideoCreate(
            int videoId,
            [JSMarshalAs<JSType.MemoryView>] Span<byte> encodedBytes,
            string mime,
            bool loop);

        [JSImport("videoSync", JSPATH)]
        internal static partial void VideoSync(
            int videoId,
            double playbackPosMs,
            double rate,
            bool shouldPlay,
            bool loop,
            [JSMarshalAs<JSType.MemoryView>] Span<byte> outStateBytes);

        [JSImport("videoSeek", JSPATH)]
        internal static partial void VideoSeek(int videoId, double targetMs);

        [JSImport("videoDispose", JSPATH)]
        internal static partial void VideoDispose(int videoId);
    }

    public static void Create(int videoId, ReadOnlySpan<byte> encodedBytes, string mime, bool loop)
    {
        if (!OperatingSystem.IsBrowser() || encodedBytes.IsEmpty)
            return;

        Imports.VideoCreate(videoId, MemoryMarshalCastWritable(encodedBytes), mime, loop);
    }

    public static WasmVideoSyncState Sync(int videoId, double playbackPosMs, double rate, bool shouldPlay, bool loop)
    {
        if (!OperatingSystem.IsBrowser())
            return default;

        Span<byte> buf = stackalloc byte[24];
        Imports.VideoSync(videoId, playbackPosMs, rate, shouldPlay, loop, buf);

        int width = BinaryPrimitives.ReadInt32LittleEndian(buf[0..4]);
        int height = BinaryPrimitives.ReadInt32LittleEndian(buf[4..8]);
        double durationMs = BinaryPrimitives.ReadDoubleLittleEndian(buf[8..16]);
        int flags = BinaryPrimitives.ReadInt32LittleEndian(buf[16..20]);
        float currentTimeMs = BinaryPrimitives.ReadSingleLittleEndian(buf[20..24]);

        return new WasmVideoSyncState(
            width,
            height,
            durationMs,
            Ready: (flags & 1) != 0,
            HasNewFrame: (flags & 2) != 0,
            Faulted: (flags & 4) != 0,
            Ended: (flags & 8) != 0,
            CurrentTimeMs: currentTimeMs);
    }

    public static void Seek(int videoId, double targetMs)
    {
        if (OperatingSystem.IsBrowser())
            Imports.VideoSeek(videoId, targetMs);
    }

    public static void Dispose(int videoId)
    {
        if (OperatingSystem.IsBrowser())
            Imports.VideoDispose(videoId);
    }

    private static Span<byte> MemoryMarshalCastWritable(ReadOnlySpan<byte> src)
        => System.Runtime.InteropServices.MemoryMarshal.CreateSpan(
            ref System.Runtime.InteropServices.MemoryMarshal.GetReference(src),
            src.Length);
}
