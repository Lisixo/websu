using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Rendering;
using osu.Framework.Graphics.Textures;
using osu.Framework.Graphics.Video;
using osuTK;
using OsuWasm.Core.Interop;
using OsuWasm.Core.Platform;

namespace OsuWasm.Core.Graphics.Video;

/// <summary>
/// Browser-wasm VideoDecoder backed by a native HTML &lt;video&gt; element and direct GPU frame upload
/// (WebGL2 texImage2D/texSubImage2D, WebGPU copyExternalImageToTexture, with 2D canvas drawImage fallback).
/// </summary>
public sealed class WasmHtmlVideoDecoder : VideoDecoder
{
    private static readonly ConcurrentDictionary<int, WasmHtmlVideoDecoder> activeDecoders = new();
    private static int nextVideoId;

    private readonly IRenderer renderer;
    private readonly int videoId;
    private readonly string mime;
    private readonly object createLock = new();
    private readonly object syncLock = new();
    private Stream? sourceStream;
    private byte[]? pendingEncodedBytes;

    private osu.Framework.Graphics.Video.Video? attachedVideo;
    private Texture? currentTexture;
    private DecodedFrame? activeFrame;
    private DecodedFrame? pendingInitialFrame;

    private int currentTexWidth;
    private int currentTexHeight;
    private bool started;
    private bool createdOnJs;
    private bool disposed;
    private bool frameQueuedInVideo;
    private ulong lastSyncedFrameIndex = ulong.MaxValue;
    private double lastObservedPlaybackPos = double.NaN;
    private int stalledFrames;

    // Cross-thread snapshot from Video.Update() for main-thread SyncOnMainThread()
    private double snapPlaybackPos;
    private double snapRate = 1.0;
    private bool snapLoop;
    private bool snapIsPlaying = true;
    private bool snapClockRunning = true;
    private double snapTimeElapsed;
    private bool hasUpdateSnapshot;
    private volatile bool needsMainThreadSync;

    // Diagnostics
    private int updateCalls;
    private int syncCalls;
    private int enqueuedUploads;
    private bool lastUpdateWasMainThread;
    private int diagTicks;
    private bool diagLogged;
    private WasmVideoSyncState lastSyncState;

    public double HtmlDuration { get; private set; }
    public float HtmlLastDecodedFrameTime { get; private set; }
    public bool HtmlCanSeek => true;
    public DecoderState HtmlState { get; private set; } = DecoderState.Ready;
    public bool HtmlIsRunning => false;
    public bool HtmlIsFaulted => HtmlState == DecoderState.Faulted;

    public WasmHtmlVideoDecoder(IRenderer renderer, string filename)
        : this(renderer, File.OpenRead(filename))
    {
    }

    public WasmHtmlVideoDecoder(IRenderer renderer, Stream videoStream)
        : base(renderer, videoStream)
    {
        this.renderer = renderer;
        sourceStream = videoStream;
        videoId = Interlocked.Increment(ref nextVideoId);

        byte[] bytes = ReadAllBytes(videoStream);
        var info = WasmVideoHeaderSniffer.Inspect(bytes);
        mime = info.Mime;
        HtmlDuration = info.DurationMs > 0 ? info.DurationMs : 600_000.0;
        pendingEncodedBytes = bytes;
    }

    protected override FFmpegFuncs CreateFuncs() => new();

    public void AttachVideo(osu.Framework.Graphics.Video.Video video)
    {
        attachedVideo = video;
        if (HtmlDuration > 0 && Math.Abs(video.Duration - HtmlDuration) > 1.0)
            WasmHtmlVideoShim.SetDurationDirect(video, HtmlDuration);

        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"[OsuWasm.Video] #{videoId} attached: dur={video.Duration:F0}ms, alpha={video.Alpha:F2}, isPresent={video.IsPresent}"));
    }

    public void StartHtmlDecoding()
    {
        if (disposed || started)
            return;

        byte[]? bytes;
        lock (createLock)
        {
            if (disposed || started)
                return;

            bytes = pendingEncodedBytes;
            if (bytes == null || bytes.Length == 0)
            {
                started = true;
                HtmlState = DecoderState.Faulted;
                Console.WriteLine($"[OsuWasm.Video] Decoder #{videoId} faulted: empty stream (mime='{mime}').");
                return;
            }

            started = true;
        }

        activeDecoders[videoId] = this;
        Console.WriteLine($"[OsuWasm.Video] Decoder #{videoId}: {bytes.Length} bytes, mime='{mime}', sniffedDuration={HtmlDuration:F0}ms");
        WasmMainThread.Post(EnsureCreatedOnJs);
    }

    public static void SyncAllFromMainThread()
    {
        if (!WasmMainThread.IsMainThread || activeDecoders.IsEmpty)
            return;

        foreach (var decoder in activeDecoders.Values)
        {
            if (decoder.disposed || !decoder.started)
                continue;

            if (decoder.needsMainThreadSync)
            {
                decoder.needsMainThreadSync = false;
                decoder.SyncOnMainThread();
            }

            if (!decoder.diagLogged && ++decoder.diagTicks == 90)
                decoder.LogDiagnosticsOnce();
        }
    }

    private void EnsureCreatedOnJs()
    {
        if (!WasmMainThread.IsMainThread)
            return;

        byte[]? bytes;
        bool loop;
        lock (createLock)
        {
            if (disposed || !started || createdOnJs)
                return;

            bytes = pendingEncodedBytes;
            pendingEncodedBytes = null;
            if (bytes == null || bytes.Length == 0)
            {
                HtmlState = DecoderState.Faulted;
                return;
            }

            createdOnJs = true;
            loop = attachedVideo?.Loop ?? Looping;
        }

        VideoBridge.Create(videoId, bytes, mime, loop);
    }

    public void SyncFrame()
    {
        if (disposed || !started)
            return;

        Interlocked.Increment(ref updateCalls);
        bool isMain = WasmMainThread.IsMainThread;
        lastUpdateWasMainThread = isMain;

        var video = attachedVideo;
        double playbackPos = video?.PlaybackPosition ?? 0;
        bool loop = video?.Loop ?? Looping;
        double rate = video?.Clock?.Rate ?? 1.0;
        bool isPlaying = video?.IsPlaying ?? true;
        bool clockRunning = video?.Clock?.IsRunning ?? true;
        double timeElapsed = video?.Time.Elapsed ?? 0;

        lock (syncLock)
        {
            snapPlaybackPos = playbackPos;
            snapRate = rate;
            snapLoop = loop;
            snapIsPlaying = isPlaying;
            snapClockRunning = clockRunning;
            snapTimeElapsed = timeElapsed;
            hasUpdateSnapshot = true;

            if (video != null && currentTexture != null && activeFrame != null && !ReferenceEquals(video.Sprite?.Texture, currentTexture))
            {
                activeFrame.Time = Math.Max(0, playbackPos);
                if (pendingInitialFrame == null && !frameQueuedInVideo)
                    pendingInitialFrame = activeFrame;
            }
        }

        if (isMain)
            SyncOnMainThread();
        else
            needsMainThreadSync = true;
    }

    private void SyncOnMainThread()
    {
        if (disposed || !started || !WasmMainThread.IsMainThread)
            return;

        EnsureCreatedOnJs();
        if (!createdOnJs)
            return;

        ulong frameIndex = renderer.FrameIndex;
        if (frameIndex == lastSyncedFrameIndex)
            return;
        lastSyncedFrameIndex = frameIndex;

        double playbackPos;
        double rate;
        bool loop;
        bool isPlaying;
        bool clockRunning;
        double timeElapsed;
        var video = attachedVideo;

        lock (syncLock)
        {
            if (hasUpdateSnapshot)
            {
                playbackPos = snapPlaybackPos;
                rate = snapRate;
                loop = snapLoop;
                isPlaying = snapIsPlaying;
                clockRunning = snapClockRunning;
                timeElapsed = snapTimeElapsed;
            }
            else
            {
                playbackPos = video?.PlaybackPosition ?? 0;
                loop = video?.Loop ?? Looping;
                rate = video?.Clock?.Rate ?? 1.0;
                isPlaying = video?.IsPlaying ?? true;
                clockRunning = video?.Clock?.IsRunning ?? true;
                timeElapsed = video?.Time.Elapsed ?? 0;
            }
        }

        if (!double.IsNaN(lastObservedPlaybackPos) && Math.Abs(playbackPos - lastObservedPlaybackPos) < 1e-4)
            stalledFrames++;
        else
            stalledFrames = 0;

        lastObservedPlaybackPos = playbackPos;
        bool shouldPlay = isPlaying && clockRunning && rate > 0 && (video == null || timeElapsed > 0 || stalledFrames <= 8);

        var state = VideoBridge.Sync(videoId, playbackPos, rate, shouldPlay, loop);
        lastSyncState = state;
        Interlocked.Increment(ref syncCalls);

        if (state.DurationMs > 0 && Math.Abs(HtmlDuration - state.DurationMs) > 1.0)
        {
            HtmlDuration = state.DurationMs;
            if (video != null)
                WasmHtmlVideoShim.SetDurationDirect(video, state.DurationMs);
        }

        HtmlLastDecodedFrameTime = state.CurrentTimeMs;

        if (state.Faulted)
        {
            HtmlState = DecoderState.Faulted;
            return;
        }

        HtmlState = state.Ended && !loop ? DecoderState.EndOfStream : DecoderState.Ready;

        if (!state.Ready || state.Width <= 0 || state.Height <= 0)
            return;

        Texture? tex;
        lock (syncLock)
        {
            if (currentTexture == null || currentTexWidth != state.Width || currentTexHeight != state.Height)
            {
                currentTexture = renderer.CreateTexture(
                    state.Width,
                    state.Height,
                    manualMipmaps: true,
                    filteringMode: TextureFilteringMode.Linear);
                currentTexWidth = state.Width;
                currentTexHeight = state.Height;
                activeFrame = new DecodedFrame
                {
                    Time = Math.Max(0, playbackPos),
                    Texture = currentTexture,
                };
                pendingInitialFrame = activeFrame;
                frameQueuedInVideo = false;
            }
            else if (video != null && activeFrame != null && !ReferenceEquals(video.Sprite?.Texture, currentTexture))
            {
                activeFrame.Time = Math.Max(0, playbackPos);
                if (pendingInitialFrame == null && !frameQueuedInVideo)
                    pendingInitialFrame = activeFrame;
            }

            tex = currentTexture;
        }

        if (state.HasNewFrame
            && tex != null
            && renderer is WasmGpuRendererBase wasmRenderer
            && tex.NativeTexture is WasmNativeTexture wasmTex)
        {
            int texId = wasmTex.EnsureGlTexture();
            if (texId > 0)
            {
                wasmRenderer.EnqueueUploadVideoTexture(texId, videoId);
                Interlocked.Increment(ref enqueuedUploads);
            }
        }
    }

    private void LogDiagnosticsOnce()
    {
        if (disposed || diagLogged)
            return;

        diagLogged = true;
        var video = attachedVideo;
        if (enqueuedUploads > 0 && video?.Sprite?.Texture != null)
            return;

        var s = lastSyncState;
        string videoSummary;
        string hiddenAncestors = "none";

        if (video == null)
        {
            videoSummary = "attachedVideo=null";
        }
        else
        {
            try
            {
                bool hasTex = video.Sprite?.Texture != null;
                var drawSize = video.DrawSize;
                videoSummary = string.Create(CultureInfo.InvariantCulture,
                    $"alive={video.IsAlive}, present={video.IsPresent}, alpha={video.Alpha:F2}, dur={video.Duration:F0}, pos={video.PlaybackPosition:F0}, time={video.Time.Current:F0}, rate={video.Clock?.Rate ?? 0:F2}, running={video.Clock?.IsRunning ?? false}, spriteTex={hasTex}, drawSize={drawSize.X:F0}x{drawSize.Y:F0}");

                var sb = new StringBuilder();
                Drawable? cur = video;
                for (int i = 0; i < 8 && cur != null; i++)
                {
                    if (!cur.IsPresent || cur.Alpha <= 0.01f)
                    {
                        if (sb.Length > 0) sb.Append(" -> ");
                        sb.Append(cur.GetType().Name);
                        sb.Append("(a=");
                        sb.Append(cur.Alpha.ToString("F2", CultureInfo.InvariantCulture));
                        sb.Append(",p=");
                        sb.Append(cur.IsPresent);
                        sb.Append(')');
                    }
                    cur = cur.Parent;
                }

                if (sb.Length > 0)
                    hiddenAncestors = sb.ToString();
            }
            catch (Exception ex)
            {
                videoSummary = $"inspectError={ex.GetType().Name}";
            }
        }

        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"[OsuWasm.Video] #{videoId} diag: updates={updateCalls}, syncs={syncCalls}, uploads={enqueuedUploads}, main={lastUpdateWasMainThread}, lastState=(ready={s.Ready}, hasNew={s.HasNewFrame}, faulted={s.Faulted}, ended={s.Ended}, {s.Width}x{s.Height}, t={s.CurrentTimeMs:F0}ms), {videoSummary}, hiddenAncestors=[{hiddenAncestors}]"));
    }

    public void SeekHtml(double targetTimestamp)
    {
        if (disposed)
            return;

        lock (syncLock)
        {
            frameQueuedInVideo = false;
            if (activeFrame != null && attachedVideo != null && !ReferenceEquals(attachedVideo.Sprite?.Texture, currentTexture))
            {
                activeFrame.Time = Math.Max(0, targetTimestamp);
                pendingInitialFrame ??= activeFrame;
            }
        }

        WasmMainThread.Post(() =>
        {
            EnsureCreatedOnJs();
            VideoBridge.Seek(videoId, targetTimestamp);
        });
    }

    public IEnumerable<DecodedFrame> GetHtmlDecodedFrames()
    {
        lock (syncLock)
        {
            var frame = pendingInitialFrame;
            if (frame == null)
                return Array.Empty<DecodedFrame>();

            pendingInitialFrame = null;
            frameQueuedInVideo = true;
            return new[] { frame };
        }
    }

    public void ReturnHtmlFrames(IEnumerable<DecodedFrame> frames)
    {
        foreach (var frame in frames)
        {
            bool disposeTex = false;
            lock (syncLock)
            {
                if (ReferenceEquals(frame, activeFrame))
                    frameQueuedInVideo = false;
                else if (frame.Texture != null && !ReferenceEquals(frame.Texture, currentTexture))
                    disposeTex = true;
            }

            if (disposeTex)
                frame.Texture!.Dispose();
        }
    }

    public Matrix3 GetHtmlConversionMatrix() => Matrix3.Identity;

    protected override void Dispose(bool disposing)
    {
        if (disposed)
            return;

        disposed = true;
        activeDecoders.TryRemove(videoId, out _);

        bool shouldDisposeJs;
        lock (createLock)
        {
            pendingEncodedBytes = null;
            shouldDisposeJs = createdOnJs;
        }

        Texture? tex;
        lock (syncLock)
        {
            pendingInitialFrame = null;
            activeFrame = null;
            frameQueuedInVideo = false;
            tex = currentTexture;
            currentTexture = null;
        }

        tex?.Dispose();

        sourceStream?.Dispose();
        sourceStream = null;

        Console.WriteLine($"[OsuWasm.Video] #{videoId} disposed (updates={updateCalls}, syncs={syncCalls}, uploads={enqueuedUploads})");

        if (shouldDisposeJs)
            WasmMainThread.Post(() => VideoBridge.Dispose(videoId));

        GC.SuppressFinalize(this);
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
}
