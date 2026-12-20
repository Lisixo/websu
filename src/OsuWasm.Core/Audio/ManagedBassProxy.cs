using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using ManagedBass;
using OsuWasm.Core.Interop;
using OsuWasm.Core.Platform;

namespace OsuWasm.Core.Audio;

/// <summary>
/// Web Audio API-backed shim replacing ManagedBass / BassMix / BassFx calls in osu.Framework.
/// </summary>
public static class ManagedBassProxy
{
    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceInfoLayout
    {
        public IntPtr Name;
        public IntPtr Driver;
        public int Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ChannelInfoLayout
    {
        public int Frequency;
        public int Channels;
        public BassFlags Flags;
        public ChannelType ChannelType;
        public int OriginalResolution;
        public int Plugin;
        public int Sample;
        public IntPtr FileName;
    }

    private sealed class BufferState
    {
        public int JsBufferId;
        public double DurationSec;
        public int Frequency = 44100;
        public int Channels = 2;
        public double BitrateKbps = 128;
        public int RefCount;
    }

    private sealed class SampleState
    {
        public int Handle;
        public required BufferState Buffer;
        public int MaxConcurrency = 2;
        public BassFlags Flags;
        public readonly List<int> ActiveChannelHandles = [];
    }

    private sealed class SyncEntry
    {
        public int SyncHandle;
        public SyncFlags Type;
        public required SyncProcedure Procedure;
        public IntPtr User;
    }

    private sealed class ChannelState
    {
        public readonly object StateLock = new();
        public int Handle;
        public bool IsMixer;
        public int MixerHandle;
        public BassFlags Flags;
        public BufferState? Buffer;
        public int JsChannelId;
        public SampleState? OwnerSample;

        public int BaseFrequency = 44100;
        public int Channels = 2;
        public int DecodedSampleRate = 44100;
        public int DecodedChannels = 2;
        public double DurationSec;
        public double BitrateKbps = 128;

        public double PositionSec;
        public double AnchorPosSec;
        public long AnchorTicks;
        public int AnchorLoopBase;
        public int SyncedLoopCount;
        public int PendingMutations;
        public int MutationGen;

        public bool IsPlaying;
        public bool HasReachedEnd;
        public bool JsHasEnded;
        public bool JsDecodedSynced;
        public bool EndSyncFired;
        public int LastLoopCount;
        public int DecodeFrameCursor;

        public volatile bool WantsLevel;
        public volatile bool WantsFft;
        public float CachedLevelL;
        public float CachedLevelR;
        public readonly float[] CachedFft = new float[512];
        public int CachedFftBytes;
        public readonly byte[] FftScratchBytes = new byte[512 * sizeof(float)];

        public float Volume = 1f;
        public float Pan;
        public float FrequencyRatio = 1f;
        public float TempoRatio = 1f;
        public bool Reverse;

        private float pushedVolume = 1f;
        private float pushedPan;
        private float pushedRate = 1f;
        private bool pushedLoop;
        private bool pushedReverse;

        public readonly HashSet<int> AliasHandles = [];
        public readonly List<SyncEntry> Syncs = [];
        public readonly Dictionary<ChannelAttribute, float> Attributes = new();

        public int BytesPerFrame => Math.Max(1, Channels) * ((Flags & BassFlags.Float) != 0 ? 4 : 2);
        public float EffectiveRate => Math.Clamp(FrequencyRatio * TempoRatio, 0.05f, 8.0f);
        public bool IsLooping => (Flags & BassFlags.Loop) != 0;

        public void SyncParamsToJs(bool force = false)
        {
            if (JsChannelId <= 0)
                return;

            float rate = EffectiveRate;
            bool loop = IsLooping;

            if (!force &&
                MathF.Abs(pushedVolume - Volume) < 1e-5f &&
                MathF.Abs(pushedPan - Pan) < 1e-5f &&
                MathF.Abs(pushedRate - rate) < 1e-4f &&
                pushedLoop == loop &&
                pushedReverse == Reverse)
            {
                return;
            }

            pushedVolume = Volume;
            pushedPan = Pan;
            pushedRate = rate;
            pushedLoop = loop;
            pushedReverse = Reverse;

            int jsId = JsChannelId;
            float vol = Volume;
            float pan = Pan;
            bool rev = Reverse;
            Interlocked.Increment(ref PendingMutations);
            Interlocked.Increment(ref MutationGen);
            WasmMainThread.Post(() =>
            {
                try
                {
                    AudioBridge.AudioSetChannelParams(jsId, vol, pan, rate, loop, rev);
                }
                finally
                {
                    Interlocked.Decrement(ref PendingMutations);
                }
            });
        }

        public void SnapshotPushedParams()
        {
            pushedVolume = Volume;
            pushedPan = Pan;
            pushedRate = EffectiveRate;
            pushedLoop = IsLooping;
            pushedReverse = Reverse;
        }
    }

    private static readonly IntPtr noSoundNamePtr = Marshal.StringToHGlobalAnsi("No sound");
    private static readonly IntPtr noSoundDriverPtr = Marshal.StringToHGlobalAnsi("nosound");
    private static readonly IntPtr webAudioNamePtr = Marshal.StringToHGlobalAnsi("Web Audio (Browser)");
    private static readonly IntPtr webAudioDriverPtr = Marshal.StringToHGlobalAnsi("webaudio");

    private static readonly ConcurrentDictionary<int, ChannelState> channels = new();
    private static readonly ConcurrentDictionary<int, SampleState> samples = new();
    private static readonly ConcurrentDictionary<int, int> fxHandles = new();

    private static int nextHandle = 1000;
    private static int nextJsChannelId;
    private static int nextSyncHandle = 1;
    private static int currentDevice = -1;
    private static bool webAudioInitialized;
    private static volatile bool audioCtxRunning;
    private static Errors lastError = Errors.OK;

    private static int deviceBufferLength = 10;
    private static int updatePeriod = 5;
    private static int playbackBufferLength = 100;
    private static bool deviceNonStop = true;

    private static DeviceInfo MakeDeviceInfo(int index)
    {
        DeviceInfoLayout layout = index switch
        {
            0 => new DeviceInfoLayout
            {
                Name = noSoundNamePtr,
                Driver = noSoundDriverPtr,
                Flags = 1
            },
            1 => new DeviceInfoLayout
            {
                Name = webAudioNamePtr,
                Driver = webAudioDriverPtr,
                Flags = 1 | 2 | (currentDevice == 1 ? 4 : 0)
            },
            _ => new DeviceInfoLayout()
        };

        return Unsafe.As<DeviceInfoLayout, DeviceInfo>(ref layout);
    }

    private static BufferState? CreateJsBuffer(Span<byte> encodedBytes)
    {
        if (encodedBytes.IsEmpty)
            return null;

        double durationSec;
        int frequency;
        int channelCount;
        double bitrateKbps;
        int jsBufferId;

        if (WasmMainThread.IsMainThread)
        {
            Span<double> infoDoubles = stackalloc double[4];
            Span<byte> infoBytes = MemoryMarshal.AsBytes(infoDoubles);
            jsBufferId = AudioBridge.AudioCreateBuffer(encodedBytes, infoBytes);
            if (jsBufferId <= 0)
                return null;

            durationSec = infoDoubles[0];
            frequency = (int)Math.Round(infoDoubles[1]);
            channelCount = (int)Math.Round(infoDoubles[2]);
            bitrateKbps = infoDoubles[3];
        }
        else
        {
            byte[] encodedCopy = encodedBytes.ToArray();
            double[] infoDoubles = new double[4];
            jsBufferId = WasmMainThread.Invoke(() =>
                AudioBridge.AudioCreateBuffer(encodedCopy, MemoryMarshal.AsBytes(infoDoubles.AsSpan())));
            if (jsBufferId <= 0)
                return null;

            durationSec = infoDoubles[0];
            frequency = (int)Math.Round(infoDoubles[1]);
            channelCount = (int)Math.Round(infoDoubles[2]);
            bitrateKbps = infoDoubles[3];
        }

        return new BufferState
        {
            JsBufferId = jsBufferId,
            DurationSec = durationSec > 0 ? durationSec : 0.05,
            Frequency = frequency > 0 ? frequency : 44100,
            Channels = channelCount > 0 ? Math.Max(1, channelCount) : 2,
            BitrateKbps = bitrateKbps > 0 ? bitrateKbps : 128,
            RefCount = 1
        };
    }

    private static void SyncClockInternal()
    {
        Span<double> clockDoubles = stackalloc double[4];
        AudioBridge.AudioSyncClock(MemoryMarshal.AsBytes(clockDoubles));
        int stateCode = (int)clockDoubles[1];
        audioCtxRunning = stateCode == 2;
    }

    private static void ReanchorLocal(ChannelState ch, double newPosSec)
    {
        lock (ch.StateLock)
        {
            ch.AnchorPosSec = newPosSec;
            ch.PositionSec = newPosSec;
            ch.AnchorTicks = Stopwatch.GetTimestamp();
        }
    }

    private static double ComputeLocalPositionLocked(ChannelState ch, out int newLoops, out bool reachedEnd)
    {
        newLoops = ch.LastLoopCount;
        reachedEnd = ch.HasReachedEnd;

        double duration = ch.DurationSec;
        if (!ch.IsPlaying)
        {
            double clamped = duration > 0 ? Math.Clamp(ch.AnchorPosSec, 0.0, duration) : Math.Max(0.0, ch.AnchorPosSec);
            ch.PositionSec = clamped;
            return clamped;
        }

        double elapsed = audioCtxRunning
            ? Math.Max(0.0, (Stopwatch.GetTimestamp() - ch.AnchorTicks) / (double)Stopwatch.Frequency)
            : 0.0;
        double dir = ch.Reverse ? -1.0 : 1.0;
        double rawPos = ch.AnchorPosSec + dir * elapsed * ch.EffectiveRate;

        if (duration > 0)
        {
            if (ch.IsLooping)
            {
                int wraps = 0;
                if (!ch.Reverse)
                    wraps = Math.Max(0, (int)Math.Floor(rawPos / duration));
                else if (rawPos <= 0 && elapsed > 0)
                    wraps = (int)Math.Floor(-rawPos / duration) + (ch.AnchorPosSec > 0 ? 1 : 0);

                newLoops = Math.Max(ch.LastLoopCount, Math.Max(ch.AnchorLoopBase + wraps, ch.SyncedLoopCount));
                double looped = ((rawPos % duration) + duration) % duration;
                ch.PositionSec = looped;
                return looped;
            }

            if (ch.JsHasEnded || (!ch.Reverse && rawPos >= duration) || (ch.Reverse && rawPos <= 0 && elapsed > 0))
            {
                reachedEnd = true;
                ch.IsPlaying = false;
                ch.HasReachedEnd = true;
                double endPos = ch.Reverse ? 0.0 : duration;
                ch.AnchorPosSec = endPos;
                ch.AnchorTicks = Stopwatch.GetTimestamp();
                ch.PositionSec = endPos;
                return endPos;
            }

            double bounded = Math.Clamp(rawPos, 0.0, duration);
            ch.PositionSec = bounded;
            return bounded;
        }

        double nonNeg = Math.Max(0.0, rawPos);
        ch.PositionSec = nonNeg;
        return nonNeg;
    }

    private static void EvaluatePositionAndSync(ChannelState ch)
    {
        if (ch.JsChannelId <= 0 || ch.IsMixer)
            return;

        bool fireEndSync = false;
        lock (ch.StateLock)
        {
            ComputeLocalPositionLocked(ch, out int newLoops, out bool reachedEnd);

            if (!ch.IsLooping && reachedEnd && !ch.EndSyncFired)
            {
                ch.HasReachedEnd = true;
                ch.EndSyncFired = true;
                fireEndSync = true;
            }
            else if (ch.IsLooping && newLoops > ch.LastLoopCount)
            {
                ch.LastLoopCount = newLoops;
                fireEndSync = true;
            }
        }

        if (fireEndSync)
            FireSyncs(ch, SyncFlags.End);
    }

    public static void SyncFromMainThread()
    {
        if (!WasmMainThread.IsMainThread || !OperatingSystem.IsBrowser())
            return;

        if (webAudioInitialized || currentDevice == 1)
            SyncClockInternal();

        if (channels.IsEmpty)
            return;

        Span<double> stateDoubles = stackalloc double[6];
        Span<byte> stateBytes = MemoryMarshal.AsBytes(stateDoubles);
        Span<float> stereo = stackalloc float[2];
        Span<byte> stereoBytes = MemoryMarshal.AsBytes(stereo);

        foreach (var kvp in channels)
        {
            var ch = kvp.Value;
            if (ch.Handle != kvp.Key || ch.IsMixer || ch.JsChannelId <= 0)
                continue;

            bool isPlaying;
            bool needsDecodeSync;
            lock (ch.StateLock)
            {
                isPlaying = ch.IsPlaying;
                needsDecodeSync = !ch.JsDecodedSynced;
            }

            if (isPlaying || needsDecodeSync)
            {
                int genBefore = Volatile.Read(ref ch.MutationGen);
                if (AudioBridge.AudioPollChannel(ch.JsChannelId, stateBytes))
                {
                    long pollTicks = Stopwatch.GetTimestamp();
                    double posSec = stateDoubles[0];
                    double durSec = stateDoubles[1];
                    double baseFreq = stateDoubles[2];
                    double chans = stateDoubles[3];
                    int bitmask = (int)stateDoubles[4];
                    int loopCount = (int)stateDoubles[5];

                    bool jsEnded = (bitmask & 2) != 0;
                    bool jsDecoded = (bitmask & 4) != 0;

                    lock (ch.StateLock)
                    {
                        if (durSec > 0)
                        {
                            ch.DurationSec = durSec;
                            if (ch.Buffer != null)
                                ch.Buffer.DurationSec = durSec;
                        }

                        if (baseFreq > 0)
                            ch.DecodedSampleRate = (int)Math.Round(baseFreq);
                        if (chans > 0)
                            ch.DecodedChannels = Math.Max(1, (int)Math.Round(chans));
                        if (jsDecoded)
                            ch.JsDecodedSynced = true;

                        if (Volatile.Read(ref ch.PendingMutations) == 0 && Volatile.Read(ref ch.MutationGen) == genBefore)
                        {
                            ch.AnchorPosSec = posSec;
                            ch.AnchorTicks = pollTicks;
                            ch.PositionSec = posSec;
                            ch.AnchorLoopBase = loopCount;
                            if (loopCount > ch.SyncedLoopCount)
                                ch.SyncedLoopCount = loopCount;

                            if (!ch.IsLooping && jsEnded)
                            {
                                ch.JsHasEnded = true;
                                ch.HasReachedEnd = true;
                                ch.IsPlaying = false;
                            }
                        }
                    }
                }
            }

            if (isPlaying && ch.WantsLevel)
            {
                if (AudioBridge.AudioGetChannelLevel(ch.JsChannelId, stereoBytes))
                {
                    Volatile.Write(ref ch.CachedLevelL, stereo[0]);
                    Volatile.Write(ref ch.CachedLevelR, stereo[1]);
                }
                else
                {
                    Volatile.Write(ref ch.CachedLevelL, 0f);
                    Volatile.Write(ref ch.CachedLevelR, 0f);
                }
            }

            if (isPlaying && ch.WantsFft)
            {
                int written = AudioBridge.AudioGetChannelFft(ch.JsChannelId, ch.FftScratchBytes);
                if (written > 0)
                {
                    int floatsToCopy = Math.Min(written / sizeof(float), ch.CachedFft.Length);
                    lock (ch.StateLock)
                    {
                        MemoryMarshal.Cast<byte, float>(ch.FftScratchBytes.AsSpan(0, floatsToCopy * sizeof(float)))
                            .CopyTo(ch.CachedFft);
                        ch.CachedFftBytes = floatsToCopy * sizeof(float);
                    }
                }
            }
        }
    }

    private static void FireSyncs(ChannelState ch, SyncFlags type)
    {
        if (ch.Syncs.Count == 0)
            return;

        var snapshot = ch.Syncs.Where(s => s.Type == type).ToArray();
        foreach (var sync in snapshot)
        {
            try
            {
                sync.Procedure(sync.SyncHandle, ch.Handle, 0, sync.User);
            }
            catch
            {
            }
        }
    }

    private static double BytesToSeconds(ChannelState ch, long pos)
    {
        int denom = Math.Max(1, ch.BaseFrequency) * ch.BytesPerFrame;
        return pos / (double)denom;
    }

    private static long SecondsToBytes(ChannelState ch, double seconds)
    {
        int factor = Math.Max(1, ch.BaseFrequency) * ch.BytesPerFrame;
        return (long)Math.Round(seconds * factor);
    }

    private static void ReleaseBufferRef(BufferState? buf)
    {
        if (buf == null)
            return;

        if (Interlocked.Decrement(ref buf.RefCount) <= 0 && buf.JsBufferId > 0)
        {
            int jsBufId = buf.JsBufferId;
            WasmMainThread.Post(() => AudioBridge.AudioFreeBuffer(jsBufId));
        }
    }

    private static void DisposeChannelInternal(ChannelState ch)
    {
        if (ch.JsChannelId > 0)
        {
            int jsChId = ch.JsChannelId;
            ch.JsChannelId = 0;
            WasmMainThread.Post(() => AudioBridge.AudioFreeChannel(jsChId));
        }

        ch.IsPlaying = false;
        ch.Syncs.Clear();

        foreach (int alias in ch.AliasHandles)
            channels.TryRemove(alias, out _);
        ch.AliasHandles.Clear();
        channels.TryRemove(ch.Handle, out _);

        ReleaseBufferRef(ch.Buffer);
        ch.Buffer = null;
    }

    public static bool BassInit(int device, int frequency, DeviceInitFlags flags, IntPtr win, IntPtr clsId)
    {
        int resolved = device == -1 ? 1 : device;
        if (resolved < 0 || resolved > 1)
        {
            lastError = Errors.Device;
            return false;
        }

        currentDevice = resolved;
        if (resolved == 1)
        {
            webAudioInitialized = WasmMainThread.Invoke(() =>
            {
                bool ok = AudioBridge.InitAudio();
                SyncClockInternal();
                return ok;
            }) || OperatingSystem.IsBrowser();
        }

        lastError = Errors.OK;
        return true;
    }

    public static bool BassFree()
    {
        currentDevice = -1;
        lastError = Errors.OK;
        return true;
    }

    public static bool BassConfigureInt(ManagedBass.Configuration option, int newValue)
    {
        lastError = Errors.OK;
        return true;
    }

    public static bool BassConfigureBool(ManagedBass.Configuration option, bool newValue)
    {
        lastError = Errors.OK;
        return true;
    }

    public static int BassGetCurrentDevice() => currentDevice;
    public static void BassSetCurrentDevice(int device) => currentDevice = device;
    public static int BassGetDeviceCount() => 2;

    public static bool BassGetDeviceInfoOut(int device, out DeviceInfo info)
    {
        if (device < 0 || device > 1)
        {
            info = default;
            lastError = Errors.Device;
            return false;
        }

        info = MakeDeviceInfo(device);
        lastError = Errors.OK;
        return true;
    }

    public static DeviceInfo BassGetDeviceInfo(int device)
    {
        BassGetDeviceInfoOut(device, out var info);
        return info;
    }

    public static string DeviceInfoGetName(ref DeviceInfo info)
    {
        ref var layout = ref Unsafe.As<DeviceInfo, DeviceInfoLayout>(ref info);
        return layout.Name != IntPtr.Zero ? (Marshal.PtrToStringAnsi(layout.Name) ?? string.Empty) : string.Empty;
    }

    public static string DeviceInfoGetDriver(ref DeviceInfo info)
    {
        ref var layout = ref Unsafe.As<DeviceInfo, DeviceInfoLayout>(ref info);
        return layout.Driver != IntPtr.Zero ? (Marshal.PtrToStringAnsi(layout.Driver) ?? string.Empty) : string.Empty;
    }

    public static Errors BassGetLastError() => lastError;
    public static Version BassGetVersion() => new(2, 4, 17, 0);

    public static int BassGetDeviceBufferLength() => deviceBufferLength;
    public static void BassSetDeviceBufferLength(int value) => deviceBufferLength = value;

    public static int BassGetUpdatePeriod() => updatePeriod;
    public static void BassSetUpdatePeriod(int value) => updatePeriod = value;

    public static int BassGetPlaybackBufferLength() => playbackBufferLength;
    public static void BassSetPlaybackBufferLength(int value) => playbackBufferLength = value;

    public static void BassSetDeviceNonStop(bool value) => deviceNonStop = value;
    public static double BassGetCpuUsage() => 0.1;

    public static unsafe int BassCreateStream(StreamSystem system, BassFlags flags, FileProcedures procedures, IntPtr user)
    {
        try
        {
            long declaredLength = procedures.Length != null ? procedures.Length(user) : 0;
            procedures.Seek?.Invoke(0, user);

            using var ms = declaredLength > 0 && declaredLength < int.MaxValue
                ? new MemoryStream((int)declaredLength)
                : new MemoryStream();

            byte[] chunk = new byte[65536];
            if (procedures.Read != null)
            {
                fixed (byte* ptr = chunk)
                {
                    while (true)
                    {
                        int read = procedures.Read((IntPtr)ptr, chunk.Length, user);
                        if (read <= 0)
                            break;
                        ms.Write(chunk, 0, read);
                    }
                }
            }

            procedures.Close?.Invoke(user);

            if (!ms.TryGetBuffer(out ArraySegment<byte> seg))
            {
                byte[] bytes = ms.ToArray();
                seg = new ArraySegment<byte>(bytes);
            }

            if (seg.Count == 0)
            {
                lastError = Errors.FileFormat;
                return 0;
            }

            var buf = CreateJsBuffer(seg.AsSpan());
            if (buf == null)
            {
                lastError = Errors.FileFormat;
                return 0;
            }

            int jsBufId = buf.JsBufferId;
            int jsChannelId = Interlocked.Increment(ref nextJsChannelId);
            WasmMainThread.Post(() => AudioBridge.AudioCreateChannelWithId(jsChannelId, jsBufId));
            int handle = Interlocked.Increment(ref nextHandle);

            var state = new ChannelState
            {
                Handle = handle,
                Flags = flags,
                Buffer = buf,
                JsChannelId = jsChannelId,
                BaseFrequency = buf.Frequency,
                Channels = buf.Channels,
                DecodedSampleRate = buf.Frequency,
                DecodedChannels = buf.Channels,
                DurationSec = buf.DurationSec,
                BitrateKbps = buf.BitrateKbps
            };
            state.AliasHandles.Add(handle);
            channels[handle] = state;

            lastError = Errors.OK;
            return handle;
        }
        catch
        {
            lastError = Errors.Unknown;
            return 0;
        }
    }

    public static int BassFxTempoCreate(int channel, BassFlags flags)
    {
        if (!channels.TryGetValue(channel, out var ch))
        {
            lastError = Errors.Handle;
            return 0;
        }

        int handle = Interlocked.Increment(ref nextHandle);
        ch.AliasHandles.Add(handle);
        channels[handle] = ch;
        lastError = Errors.OK;
        return handle;
    }

    public static int BassFxReverseCreate(int channel, float decodeLength, BassFlags flags)
    {
        if (!channels.TryGetValue(channel, out var ch))
        {
            lastError = Errors.Handle;
            return 0;
        }

        int handle = Interlocked.Increment(ref nextHandle);
        ch.AliasHandles.Add(handle);
        channels[handle] = ch;
        lastError = Errors.OK;
        return handle;
    }

    public static bool BassChannelGetInfo(int handle, out ChannelInfo info)
    {
        if (channels.TryGetValue(handle, out var ch))
        {
            if (ch.IsPlaying)
                EvaluatePositionAndSync(ch);

            var layout = new ChannelInfoLayout
            {
                Frequency = ch.BaseFrequency,
                Channels = ch.Channels,
                Flags = ch.Flags,
                ChannelType = ChannelType.Stream,
                OriginalResolution = (ch.Flags & BassFlags.Float) != 0 ? 32 : 16
            };
            info = Unsafe.As<ChannelInfoLayout, ChannelInfo>(ref layout);
            lastError = Errors.OK;
            return true;
        }

        if (samples.TryGetValue(handle, out var sample))
        {
            var layout = new ChannelInfoLayout
            {
                Frequency = sample.Buffer.Frequency,
                Channels = sample.Buffer.Channels,
                Flags = sample.Flags,
                ChannelType = ChannelType.Sample,
                OriginalResolution = 16
            };
            info = Unsafe.As<ChannelInfoLayout, ChannelInfo>(ref layout);
            lastError = Errors.OK;
            return true;
        }

        info = default;
        lastError = Errors.Handle;
        return false;
    }

    public static ChannelInfo BassChannelGetInfoRet(int handle)
    {
        BassChannelGetInfo(handle, out var info);
        return info;
    }

    public static unsafe int BassSampleLoad(IntPtr memory, long offset, int length, int maxNoOfPlaybacks, BassFlags flags)
    {
        if (currentDevice < 0)
        {
            lastError = Errors.Init;
            return 0;
        }

        if (memory == IntPtr.Zero || length <= 0)
        {
            lastError = Errors.FileFormat;
            return 0;
        }

        var span = new Span<byte>((void*)(memory + (nint)offset), length);
        var buf = CreateJsBuffer(span);
        if (buf == null)
        {
            lastError = Errors.FileFormat;
            return 0;
        }

        int sampleHandle = Interlocked.Increment(ref nextHandle);
        samples[sampleHandle] = new SampleState
        {
            Handle = sampleHandle,
            Buffer = buf,
            MaxConcurrency = Math.Max(1, maxNoOfPlaybacks),
            Flags = flags
        };

        lastError = Errors.OK;
        return sampleHandle;
    }

    public static int BassSampleGetChannel(int sampleId, BassFlags flags)
    {
        if (!samples.TryGetValue(sampleId, out var sample))
        {
            lastError = Errors.Handle;
            return 0;
        }

        lock (sample.ActiveChannelHandles)
        {
            for (int i = sample.ActiveChannelHandles.Count - 1; i >= 0; i--)
            {
                int chHandle = sample.ActiveChannelHandles[i];
                if (!channels.TryGetValue(chHandle, out var existing))
                {
                    sample.ActiveChannelHandles.RemoveAt(i);
                    continue;
                }

                if (existing.IsPlaying)
                    EvaluatePositionAndSync(existing);

                if (existing.HasReachedEnd)
                {
                    sample.ActiveChannelHandles.RemoveAt(i);
                    DisposeChannelInternal(existing);
                }
            }

            if (sample.ActiveChannelHandles.Count >= sample.MaxConcurrency)
            {
                if ((sample.Flags & BassFlags.SampleOverrideLongestPlaying) == 0)
                {
                    lastError = Errors.NoChannel;
                    return 0;
                }

                int oldestHandle = sample.ActiveChannelHandles[0];
                sample.ActiveChannelHandles.RemoveAt(0);
                if (channels.TryGetValue(oldestHandle, out var oldest))
                    DisposeChannelInternal(oldest);
            }

            Interlocked.Increment(ref sample.Buffer.RefCount);
            int sampleJsBufId = sample.Buffer.JsBufferId;
            int jsChannelId = Interlocked.Increment(ref nextJsChannelId);
            WasmMainThread.Post(() => AudioBridge.AudioCreateChannelWithId(jsChannelId, sampleJsBufId));
            int handle = Interlocked.Increment(ref nextHandle);

            var state = new ChannelState
            {
                Handle = handle,
                Flags = flags,
                Buffer = sample.Buffer,
                JsChannelId = jsChannelId,
                OwnerSample = sample,
                BaseFrequency = sample.Buffer.Frequency,
                Channels = sample.Buffer.Channels,
                DecodedSampleRate = sample.Buffer.Frequency,
                DecodedChannels = sample.Buffer.Channels,
                DurationSec = sample.Buffer.DurationSec,
                BitrateKbps = sample.Buffer.BitrateKbps
            };
            state.AliasHandles.Add(handle);
            channels[handle] = state;
            sample.ActiveChannelHandles.Add(handle);

            lastError = Errors.OK;
            return handle;
        }
    }

    public static BassFlags BassChannelFlags(int handle, BassFlags flags, BassFlags mask)
    {
        if (!channels.TryGetValue(handle, out var ch))
        {
            lastError = Errors.Handle;
            return BassFlags.Default;
        }

        if ((mask & BassFlags.Loop) != 0)
            ReanchorBeforeRateChange(ch);
        ch.Flags = (ch.Flags & ~mask) | (flags & mask);
        if ((mask & BassFlags.Loop) != 0)
            ch.SyncParamsToJs();

        lastError = Errors.OK;
        return ch.Flags;
    }

    public static bool BassChannelGetAttribute(int handle, ChannelAttribute attribute, out float value)
    {
        if (channels.TryGetValue(handle, out var ch))
        {
            value = attribute switch
            {
                ChannelAttribute.Frequency => ch.BaseFrequency * ch.FrequencyRatio,
                ChannelAttribute.Tempo => (ch.TempoRatio - 1f) * 100f,
                ChannelAttribute.Volume => ch.Volume,
                ChannelAttribute.Pan => ch.Pan,
                ChannelAttribute.ReverseDirection => ch.Reverse ? -1f : 1f,
                ChannelAttribute.Bitrate => (float)ch.BitrateKbps,
                _ => ch.Attributes.TryGetValue(attribute, out float stored) ? stored : 1f
            };
            lastError = Errors.OK;
            return true;
        }

        value = attribute == ChannelAttribute.Frequency ? 44100f : 1f;
        return true;
    }

    private static void ReanchorBeforeRateChange(ChannelState ch)
    {
        lock (ch.StateLock)
        {
            if (ch.IsPlaying)
                ComputeLocalPositionLocked(ch, out _, out _);

            ch.AnchorPosSec = ch.PositionSec;
            ch.AnchorTicks = Stopwatch.GetTimestamp();
            Interlocked.Increment(ref ch.MutationGen);
        }
    }

    private static void PostPlayChannel(ChannelState ch)
    {
        double posSec;
        bool isLoop;
        float vol;
        float pan;
        float effRate;
        bool rev;
        int jsId = ch.JsChannelId;

        lock (ch.StateLock)
        {
            ch.SnapshotPushedParams();
            ch.JsHasEnded = false;
            ch.IsPlaying = true;
            ch.AnchorPosSec = ch.PositionSec;
            ch.AnchorTicks = Stopwatch.GetTimestamp();
            ch.AnchorLoopBase = ch.LastLoopCount;
            posSec = ch.PositionSec;
            isLoop = ch.IsLooping;
            vol = ch.Volume;
            pan = ch.Pan;
            effRate = ch.EffectiveRate;
            rev = ch.Reverse;
            Interlocked.Increment(ref ch.PendingMutations);
            Interlocked.Increment(ref ch.MutationGen);
        }

        WasmMainThread.Post(() =>
        {
            try
            {
                AudioBridge.AudioPlayChannel(jsId, posSec, isLoop, vol, pan, effRate, rev);
            }
            finally
            {
                Interlocked.Decrement(ref ch.PendingMutations);
            }
        });
    }

    private static void PostPauseChannel(ChannelState ch, bool markEnded)
    {
        lock (ch.StateLock)
        {
            if (ch.IsPlaying)
                ComputeLocalPositionLocked(ch, out _, out _);

            ch.IsPlaying = false;
            if (markEnded)
            {
                ch.HasReachedEnd = true;
                ch.JsHasEnded = true;
                ch.PositionSec = 0;
                ch.AnchorPosSec = 0;
            }
            else
            {
                ch.AnchorPosSec = ch.PositionSec;
            }
            ch.AnchorTicks = Stopwatch.GetTimestamp();
            Interlocked.Increment(ref ch.PendingMutations);
            Interlocked.Increment(ref ch.MutationGen);
        }

        int jsId = ch.JsChannelId;
        WasmMainThread.Post(() =>
        {
            try
            {
                AudioBridge.AudioPauseChannel(jsId);
            }
            finally
            {
                Interlocked.Decrement(ref ch.PendingMutations);
            }
        });
    }

    public static bool BassChannelSetAttribute(int handle, ChannelAttribute attribute, float value)
    {
        if (!channels.TryGetValue(handle, out var ch))
        {
            lastError = Errors.Handle;
            return false;
        }

        ch.Attributes[attribute] = value;

        switch (attribute)
        {
            case ChannelAttribute.Volume:
                ch.Volume = value;
                ch.SyncParamsToJs();
                break;

            case ChannelAttribute.Pan:
                ch.Pan = value;
                ch.SyncParamsToJs();
                break;

            case ChannelAttribute.Frequency:
                if (value == 0f)
                {
                    ReanchorBeforeRateChange(ch);
                    ch.FrequencyRatio = 1f;
                    ch.SyncParamsToJs();
                }
                else if (ch.BaseFrequency > 0 && value > 0)
                {
                    ReanchorBeforeRateChange(ch);
                    ch.FrequencyRatio = Math.Clamp(value / ch.BaseFrequency, 0.05f, 8.0f);
                    ch.SyncParamsToJs();
                }
                break;

            case ChannelAttribute.Tempo:
                ReanchorBeforeRateChange(ch);
                ch.TempoRatio = Math.Clamp(1.0f + value / 100.0f, 0.05f, 8.0f);
                ch.SyncParamsToJs();
                break;

            case ChannelAttribute.ReverseDirection:
                ReanchorBeforeRateChange(ch);
                ch.Reverse = value < 0;
                ch.SyncParamsToJs();
                break;
        }

        lastError = Errors.OK;
        return true;
    }

    public static double BassChannelGetAttributeDouble(int handle, ChannelAttribute attribute)
    {
        BassChannelGetAttribute(handle, attribute, out float val);
        return val;
    }

    public static bool BassChannelSetAttributeDouble(int handle, ChannelAttribute attribute, double value)
        => BassChannelSetAttribute(handle, attribute, (float)value);

    public static bool BassChannelPlay(int handle, bool restart)
    {
        if (!channels.TryGetValue(handle, out var ch))
        {
            lastError = Errors.Handle;
            return false;
        }

        if (ch.IsMixer)
        {
            lastError = Errors.OK;
            return true;
        }

        if (restart)
        {
            lock (ch.StateLock)
            {
                ch.PositionSec = 0;
                ch.AnchorPosSec = 0;
                ch.AnchorTicks = Stopwatch.GetTimestamp();
                ch.HasReachedEnd = false;
                ch.JsHasEnded = false;
                ch.EndSyncFired = false;
                Interlocked.Increment(ref ch.MutationGen);
            }
        }

        if (ch.JsChannelId > 0 && !ch.HasReachedEnd)
            PostPlayChannel(ch);

        lastError = Errors.OK;
        return true;
    }

    public static bool BassChannelPause(int handle)
    {
        if (!channels.TryGetValue(handle, out var ch))
        {
            lastError = Errors.Handle;
            return false;
        }

        if (!ch.IsMixer && ch.JsChannelId > 0 && ch.IsPlaying)
            PostPauseChannel(ch, markEnded: false);

        lastError = Errors.OK;
        return true;
    }

    public static bool BassChannelStop(int handle)
    {
        if (!channels.TryGetValue(handle, out var ch))
        {
            lastError = Errors.Handle;
            return false;
        }

        if (!ch.IsMixer && ch.JsChannelId > 0)
            PostPauseChannel(ch, markEnded: true);

        lastError = Errors.OK;
        return true;
    }

    public static PlaybackState BassChannelIsActive(int handle)
    {
        if (!channels.TryGetValue(handle, out var ch))
            return PlaybackState.Stopped;

        if (ch.IsMixer)
            return PlaybackState.Playing;

        if (ch.IsPlaying)
            EvaluatePositionAndSync(ch);

        return ch.HasReachedEnd ? PlaybackState.Stopped : PlaybackState.Playing;
    }

    public static long BassChannelGetLength(int handle, PositionFlags mode)
    {
        if (channels.TryGetValue(handle, out var ch))
        {
            lastError = Errors.OK;
            return SecondsToBytes(ch, ch.DurationSec);
        }

        if (samples.TryGetValue(handle, out var sample))
        {
            lastError = Errors.OK;
            int factor = Math.Max(1, sample.Buffer.Frequency) * Math.Max(1, sample.Buffer.Channels) * 2;
            return (long)Math.Round(sample.Buffer.DurationSec * factor);
        }

        lastError = Errors.Handle;
        return -1;
    }

    public static long BassChannelGetPosition(int handle, PositionFlags mode)
    {
        if (!channels.TryGetValue(handle, out var ch))
        {
            lastError = Errors.Handle;
            return -1;
        }

        if (ch.IsMixer)
        {
            lastError = Errors.OK;
            return 0;
        }

        if (ch.IsPlaying)
            EvaluatePositionAndSync(ch);

        lastError = Errors.OK;
        return SecondsToBytes(ch, ch.PositionSec);
    }

    public static bool BassChannelSetPosition(int handle, long pos, PositionFlags mode)
    {
        if (!channels.TryGetValue(handle, out var ch))
        {
            lastError = Errors.Handle;
            return false;
        }

        if (ch.IsMixer)
        {
            lastError = Errors.OK;
            return true;
        }

        double seconds = Math.Clamp(BytesToSeconds(ch, pos), 0.0, ch.DurationSec > 0 ? ch.DurationSec : double.MaxValue);
        lock (ch.StateLock)
        {
            ch.PositionSec = seconds;
            ch.AnchorPosSec = seconds;
            ch.AnchorTicks = Stopwatch.GetTimestamp();
            ch.DecodeFrameCursor = (int)Math.Round(seconds * Math.Max(1, ch.DecodedSampleRate));

            if (ch.DurationSec <= 0 || seconds < ch.DurationSec)
            {
                ch.HasReachedEnd = false;
                ch.JsHasEnded = false;
                ch.EndSyncFired = false;
            }
        }

        if (ch.JsChannelId > 0)
        {
            int jsId = ch.JsChannelId;
            Interlocked.Increment(ref ch.PendingMutations);
            Interlocked.Increment(ref ch.MutationGen);
            WasmMainThread.Post(() =>
            {
                try
                {
                    AudioBridge.AudioSeekChannel(jsId, seconds);
                }
                finally
                {
                    Interlocked.Decrement(ref ch.PendingMutations);
                }
            });
        }

        lastError = Errors.OK;
        return true;
    }

    public static double BassChannelBytes2Seconds(int handle, long pos)
    {
        if (channels.TryGetValue(handle, out var ch))
            return BytesToSeconds(ch, pos);

        if (samples.TryGetValue(handle, out var sample))
        {
            int denom = Math.Max(1, sample.Buffer.Frequency) * Math.Max(1, sample.Buffer.Channels) * 2;
            return pos / (double)denom;
        }

        return pos / (double)(44100 * 4);
    }

    public static long BassChannelSeconds2Bytes(int handle, double pos)
    {
        if (channels.TryGetValue(handle, out var ch))
            return SecondsToBytes(ch, pos);

        if (samples.TryGetValue(handle, out var sample))
        {
            int factor = Math.Max(1, sample.Buffer.Frequency) * Math.Max(1, sample.Buffer.Channels) * 2;
            return (long)Math.Round(pos * factor);
        }

        return (long)Math.Round(pos * 44100 * 4);
    }

    public static bool BassChannelSetDevice(int handle, int device)
    {
        lastError = Errors.OK;
        return true;
    }

    public static bool BassChannelGetLevel(int handle, float[] levels, float length, LevelRetrievalFlags flags)
    {
        if (levels.Length > 0)
            Array.Clear(levels);

        if (!channels.TryGetValue(handle, out var ch))
        {
            lastError = Errors.Handle;
            return false;
        }

        if (!ch.IsPlaying || ch.JsChannelId <= 0 || levels.Length < 2)
        {
            lastError = Errors.OK;
            return true;
        }

        ch.WantsLevel = true;
        levels[0] = Volatile.Read(ref ch.CachedLevelL);
        levels[1] = Volatile.Read(ref ch.CachedLevelR);

        lastError = Errors.OK;
        return true;
    }

    public static int BassChannelGetDataFloat(int handle, float[] buffer, int length)
    {
        if (!channels.TryGetValue(handle, out var ch) || buffer.Length == 0)
        {
            lastError = Errors.Handle;
            return -1;
        }

        // Negative values encode BASS DataFlags (e.g. FFT512 / FFT1024).
        if (length < 0)
        {
            if (ch.IsPlaying && ch.JsChannelId > 0)
            {
                ch.WantsFft = true;
                int copiedFloats;
                lock (ch.StateLock)
                {
                    int availableFloats = ch.CachedFftBytes / sizeof(float);
                    copiedFloats = Math.Min(buffer.Length, availableFloats);
                    if (copiedFloats > 0)
                        ch.CachedFft.AsSpan(0, copiedFloats).CopyTo(buffer);
                }

                if (copiedFloats < buffer.Length)
                    Array.Clear(buffer, copiedFloats, buffer.Length - copiedFloats);

                lastError = Errors.OK;
                return copiedFloats * sizeof(float);
            }

            if ((ch.Flags & BassFlags.Decode) != 0 && ch.MixerHandle == 0)
            {
                lastError = Errors.Ended;
                return -1;
            }

            Array.Clear(buffer);
            lastError = Errors.OK;
            return 0;
        }

        // Waveform decode path: read float32 interleaved PCM from JS buffer.
        if (ch.Buffer != null && ch.Buffer.JsBufferId > 0)
        {
            int maxBytes = Math.Min(length, buffer.Length * sizeof(float));
            int floatCount = maxBytes / sizeof(float);
            if (floatCount <= 0)
            {
                lastError = Errors.Ended;
                return -1;
            }

            int bytesRead;
            if (WasmMainThread.IsMainThread)
            {
                bytesRead = AudioBridge.AudioReadPcm(ch.Buffer.JsBufferId, ch.DecodeFrameCursor, MemoryMarshal.AsBytes(buffer.AsSpan(0, floatCount)));
            }
            else
            {
                int bufId = ch.Buffer.JsBufferId;
                int cursor = ch.DecodeFrameCursor;
                byte[] pcmBytes = new byte[floatCount * sizeof(float)];
                bytesRead = WasmMainThread.Invoke(() => AudioBridge.AudioReadPcm(bufId, cursor, pcmBytes));
                if (bytesRead > 0)
                    pcmBytes.AsSpan(0, Math.Min(bytesRead, pcmBytes.Length)).CopyTo(MemoryMarshal.AsBytes(buffer.AsSpan(0, floatCount)));
            }

            if (bytesRead <= 0)
            {
                lastError = Errors.Ended;
                return -1;
            }

            int framesRead = bytesRead / (Math.Max(1, ch.DecodedChannels) * sizeof(float));
            ch.DecodeFrameCursor += framesRead;
            lastError = Errors.OK;
            return bytesRead;
        }

        lastError = Errors.Ended;
        return -1;
    }

    public static int BassChannelGetDataPtr(int handle, IntPtr buffer, int length)
    {
        lastError = Errors.OK;
        return 0;
    }

    public static int BassChannelSetFX(int handle, EffectType type, int priority)
    {
        int fxHandle = Interlocked.Increment(ref nextHandle);
        fxHandles[fxHandle] = handle;
        lastError = Errors.OK;
        return fxHandle;
    }

    public static bool BassFXSetParameters(int handle, IEffectParameter parameters)
    {
        lastError = Errors.OK;
        return true;
    }

    public static bool BassChannelRemoveFX(int handle, int fxHandle)
    {
        fxHandles.TryRemove(fxHandle, out _);
        lastError = Errors.OK;
        return true;
    }

    public static bool BassStreamFree(int handle)
    {
        if (!channels.TryGetValue(handle, out var ch))
        {
            lastError = Errors.Handle;
            return false;
        }

        if (ch.OwnerSample != null)
        {
            lock (ch.OwnerSample.ActiveChannelHandles)
                ch.OwnerSample.ActiveChannelHandles.Remove(ch.Handle);
        }

        DisposeChannelInternal(ch);
        lastError = Errors.OK;
        return true;
    }

    public static bool BassSampleFree(int handle)
    {
        if (!samples.TryRemove(handle, out var sample))
        {
            lastError = Errors.Handle;
            return false;
        }

        ReleaseBufferRef(sample.Buffer);
        lastError = Errors.OK;
        return true;
    }

    public static Version BassMixGetVersion() => new(2, 4, 12, 0);

    public static int BassMixCreateMixerStream(int frequency, int channelsCount, BassFlags flags)
    {
        int handle = Interlocked.Increment(ref nextHandle);
        int mixerFreq = frequency > 0 ? frequency : 44100;
        int mixerChannels = channelsCount > 0 ? channelsCount : 2;
        var state = new ChannelState
        {
            Handle = handle,
            IsMixer = true,
            BaseFrequency = mixerFreq,
            Channels = mixerChannels,
            DecodedSampleRate = mixerFreq,
            DecodedChannels = mixerChannels,
            Flags = flags
        };
        state.AliasHandles.Add(handle);
        channels[handle] = state;
        lastError = Errors.OK;
        return handle;
    }

    public static bool BassMixMixerAddChannel(int handle, int channel, BassFlags flags)
    {
        if (!channels.TryGetValue(channel, out var ch))
        {
            lastError = Errors.Handle;
            return false;
        }

        // Reject duplicate additions so BassAudioMixer.AddChannelToBassMix stays idempotent.
        if (ch.MixerHandle == handle)
        {
            lastError = Errors.Already;
            return false;
        }

        ch.MixerHandle = handle;

        if ((flags & BassFlags.MixerChanPause) != 0)
        {
            ch.Flags |= BassFlags.MixerChanPause;
        }
        else
        {
            ch.Flags &= ~BassFlags.MixerChanPause;
            if (!ch.IsPlaying && !ch.HasReachedEnd && ch.JsChannelId > 0)
                PostPlayChannel(ch);
        }

        lastError = Errors.OK;
        return true;
    }

    public static bool BassMixMixerRemoveChannel(int handle)
    {
        if (!channels.TryGetValue(handle, out var ch))
        {
            lastError = Errors.Handle;
            return false;
        }

        ch.MixerHandle = 0;
        if (ch.IsPlaying && ch.JsChannelId > 0)
            PostPauseChannel(ch, markEnded: false);

        lastError = Errors.OK;
        return true;
    }

    public static BassFlags BassMixChannelFlags(int handle, BassFlags flags, BassFlags mask)
        => BassChannelFlags(handle, flags, mask);

    public static bool BassMixChannelAddFlag(int handle, BassFlags flag)
    {
        if (!channels.TryGetValue(handle, out var ch))
        {
            lastError = Errors.Handle;
            return false;
        }

        ch.Flags |= flag;

        if ((flag & BassFlags.MixerChanPause) != 0 && ch.IsPlaying && ch.JsChannelId > 0)
            PostPauseChannel(ch, markEnded: false);

        lastError = Errors.OK;
        return true;
    }

    public static bool BassMixChannelRemoveFlag(int handle, BassFlags flag)
    {
        if (!channels.TryGetValue(handle, out var ch))
        {
            lastError = Errors.Handle;
            return false;
        }

        ch.Flags &= ~flag;

        if ((flag & BassFlags.MixerChanPause) != 0 && !ch.IsPlaying && !ch.HasReachedEnd && ch.JsChannelId > 0)
            PostPlayChannel(ch);

        lastError = Errors.OK;
        return true;
    }

    public static bool BassMixChannelHasFlag(int handle, BassFlags flag)
        => channels.TryGetValue(handle, out var ch) && (ch.Flags & flag) == flag;

    public static long BassMixChannelGetPosition(int handle, PositionFlags mode)
        => BassChannelGetPosition(handle, mode);

    public static bool BassMixChannelSetPosition(int handle, long position, PositionFlags mode)
        => BassChannelSetPosition(handle, position, mode);

    public static int BassMixChannelSetSync(int handle, SyncFlags type, long parameter, SyncProcedure procedure, IntPtr user)
    {
        if (!channels.TryGetValue(handle, out var ch))
        {
            lastError = Errors.Handle;
            return 0;
        }

        int syncHandle = Interlocked.Increment(ref nextSyncHandle);
        ch.Syncs.Add(new SyncEntry
        {
            SyncHandle = syncHandle,
            Type = type,
            Procedure = procedure,
            User = user
        });

        lastError = Errors.OK;
        return syncHandle;
    }

    public static bool BassMixChannelRemoveSync(int handle, int syncHandle)
    {
        if (!channels.TryGetValue(handle, out var ch))
        {
            lastError = Errors.Handle;
            return false;
        }

        ch.Syncs.RemoveAll(s => s.SyncHandle == syncHandle);
        lastError = Errors.OK;
        return true;
    }

    public static int BassMixChannelGetLevel(int handle, float[] levels, float length, LevelRetrievalFlags flags)
        => BassChannelGetLevel(handle, levels, length, flags) ? 1 : -1;

    public static int BassMixChannelGetData(int handle, float[] buffer, int length)
        => BassChannelGetDataFloat(handle, buffer, length);

    public static int[] BassMixMixerGetChannels(int handle)
    {
        var seen = new HashSet<int>();
        foreach (var ch in channels.Values)
        {
            if (!ch.IsMixer && ch.MixerHandle == handle)
                seen.Add(ch.Handle);
        }

        lastError = Errors.OK;
        return [.. seen];
    }

    public static Version BassFxGetVersion() => new(2, 4, 12, 6);
}
