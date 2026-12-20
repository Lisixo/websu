using System.Buffers.Binary;
using System.Text;

namespace OsuWasm.Core.Graphics.Video;

internal readonly record struct WasmVideoHeaderInfo(
    string Mime,
    double DurationMs,
    int Width,
    int Height);

/// <summary>
/// Pure-managed container header sniffer for MP4/MOV, WebM/MKV, AVI, Ogg, and FLV streams.
/// Extracts MIME type, duration, and video dimensions synchronously for VideoDecoder initialization.
/// </summary>
internal static class WasmVideoHeaderSniffer
{
    public static WasmVideoHeaderInfo Inspect(ReadOnlySpan<byte> data)
    {
        if (data.Length < 12)
            return new WasmVideoHeaderInfo(string.Empty, 0, 0, 0);

        if (TryParseMp4(data, out var mp4))
            return mp4;

        if (TryParseEbml(data, out var ebml))
            return ebml;

        if (TryParseAvi(data, out var avi))
            return avi;

        // "OggS"
        if (data[0] == 0x4F && data[1] == 0x67 && data[2] == 0x67 && data[3] == 0x53)
            return new WasmVideoHeaderInfo("video/ogg", 0, 0, 0);

        // "FLV"
        if (data[0] == 0x46 && data[1] == 0x4C && data[2] == 0x56)
            return new WasmVideoHeaderInfo("video/x-flv", 0, 0, 0);

        return new WasmVideoHeaderInfo(string.Empty, 0, 0, 0);
    }

    private static bool TryParseMp4(ReadOnlySpan<byte> data, out WasmVideoHeaderInfo info)
    {
        info = default;

        // Check for an ftyp box at the start (or moov directly).
        if (!TryReadIsoBox(data, 0, data.Length, out uint firstType, out _, out _))
            return false;

        if (firstType != FourCc("ftyp") && firstType != FourCc("moov") && firstType != FourCc("mdat") && firstType != FourCc("free") && firstType != FourCc("wide"))
            return false;

        bool sawFtypOrMoov = firstType == FourCc("ftyp") || firstType == FourCc("moov");
        double durationMs = 0;
        int width = 0;
        int height = 0;

        int pos = 0;
        while (pos < data.Length && TryReadIsoBox(data, pos, data.Length, out uint boxType, out int payloadStart, out int boxEnd))
        {
            if (boxType == FourCc("ftyp"))
                sawFtypOrMoov = true;

            if (boxType == FourCc("moov"))
            {
                sawFtypOrMoov = true;
                ParseMoov(data, payloadStart, boxEnd, ref durationMs, ref width, ref height);
                break;
            }

            if (boxEnd <= pos)
                break;
            pos = boxEnd;
        }

        if (!sawFtypOrMoov)
            return false;

        info = new WasmVideoHeaderInfo("video/mp4", durationMs, width, height);
        return true;
    }

    private static void ParseMoov(ReadOnlySpan<byte> data, int start, int end, ref double durationMs, ref int width, ref int height)
    {
        uint mvhdType = FourCc("mvhd");
        uint trakType = FourCc("trak");
        uint tkhdType = FourCc("tkhd");

        int pos = start;
        while (pos < end && TryReadIsoBox(data, pos, end, out uint boxType, out int payloadStart, out int boxEnd))
        {
            if (boxType == mvhdType)
            {
                int payloadLen = boxEnd - payloadStart;
                if (payloadLen >= 20)
                {
                    byte version = data[payloadStart];
                    if (version == 0)
                    {
                        uint timescale = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(payloadStart + 12, 4));
                        uint dur = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(payloadStart + 16, 4));
                        if (timescale > 0 && dur > 0)
                            durationMs = dur * 1000.0 / timescale;
                    }
                    else if (version == 1 && payloadLen >= 32)
                    {
                        uint timescale = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(payloadStart + 20, 4));
                        ulong dur = BinaryPrimitives.ReadUInt64BigEndian(data.Slice(payloadStart + 24, 8));
                        if (timescale > 0 && dur > 0)
                            durationMs = dur * 1000.0 / timescale;
                    }
                }
            }
            else if (boxType == trakType && (width == 0 || height == 0))
            {
                int tpos = payloadStart;
                while (tpos < boxEnd && TryReadIsoBox(data, tpos, boxEnd, out uint childType, out int childPayload, out int childEnd))
                {
                    if (childType == tkhdType)
                    {
                        int tlen = childEnd - childPayload;
                        if (tlen >= 84)
                        {
                            byte version = data[childPayload];
                            int dimOffset = version == 1 ? childPayload + 88 : childPayload + 76;
                            if (dimOffset + 8 <= childEnd)
                            {
                                int w = (int)(BinaryPrimitives.ReadUInt32BigEndian(data.Slice(dimOffset, 4)) >> 16);
                                int h = (int)(BinaryPrimitives.ReadUInt32BigEndian(data.Slice(dimOffset + 4, 4)) >> 16);
                                if (w > 0 && h > 0)
                                {
                                    width = w;
                                    height = h;
                                }
                            }
                        }
                        break;
                    }

                    if (childEnd <= tpos)
                        break;
                    tpos = childEnd;
                }
            }

            if (boxEnd <= pos)
                break;
            pos = boxEnd;
        }
    }

    private static bool TryReadIsoBox(ReadOnlySpan<byte> data, int offset, int limit, out uint type, out int payloadStart, out int boxEnd)
    {
        type = 0;
        payloadStart = 0;
        boxEnd = 0;

        if (offset < 0 || offset + 8 > limit)
            return false;

        uint size32 = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(offset, 4));
        type = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(offset + 4, 4));

        long fullSize;
        int headerSize;
        if (size32 == 1)
        {
            if (offset + 16 > limit)
                return false;

            ulong size64 = BinaryPrimitives.ReadUInt64BigEndian(data.Slice(offset + 8, 8));
            if (size64 < 16 || size64 > (ulong)(limit - offset))
                return false;

            fullSize = (long)size64;
            headerSize = 16;
        }
        else if (size32 == 0)
        {
            fullSize = limit - offset;
            headerSize = 8;
        }
        else
        {
            if (size32 < 8)
                return false;

            fullSize = size32;
            headerSize = 8;
        }

        payloadStart = offset + headerSize;
        long end = offset + fullSize;
        if (end > limit)
            end = limit;
        if (end < payloadStart)
            return false;

        boxEnd = (int)end;
        return true;
    }

    private static uint FourCc(string s)
        => ((uint)s[0] << 24) | ((uint)s[1] << 16) | ((uint)s[2] << 8) | s[3];

    private static bool TryParseEbml(ReadOnlySpan<byte> data, out WasmVideoHeaderInfo info)
    {
        info = default;
        if (data.Length < 4 || data[0] != 0x1A || data[1] != 0x45 || data[2] != 0xDF || data[3] != 0xA3)
            return false;

        string mime = "video/x-matroska";
        double durationMs = 0;
        int width = 0;
        int height = 0;

        int pos = 0;
        while (pos < data.Length && TryReadEbmlElement(data, pos, data.Length, out uint id, out int payloadStart, out int elemEnd))
        {
            if (id == 0x1A45DFA3) // EBML header
            {
                int hpos = payloadStart;
                while (hpos < elemEnd && TryReadEbmlElement(data, hpos, elemEnd, out uint hid, out int hp, out int he))
                {
                    if (hid == 0x4282 && he > hp) // DocType
                    {
                        string docType = Encoding.ASCII.GetString(data[hp..he]).TrimEnd('\0');
                        if (string.Equals(docType, "webm", StringComparison.OrdinalIgnoreCase))
                            mime = "video/webm";
                    }

                    if (he <= hpos) break;
                    hpos = he;
                }
            }
            else if (id == 0x18538067) // Segment
            {
                ParseEbmlSegment(data, payloadStart, elemEnd, ref durationMs, ref width, ref height);
                break;
            }

            if (elemEnd <= pos) break;
            pos = elemEnd;
        }

        info = new WasmVideoHeaderInfo(mime, durationMs, width, height);
        return true;
    }

    private static void ParseEbmlSegment(ReadOnlySpan<byte> data, int start, int end, ref double durationMs, ref int width, ref int height)
    {
        int pos = start;
        int scanLimit = Math.Min(end, start + 512 * 1024); // Segment metadata resides near header (or seekhead)
        while (pos < scanLimit && TryReadEbmlElement(data, pos, end, out uint id, out int payloadStart, out int elemEnd))
        {
            if (id == 0x1549A966) // Info
            {
                ulong timecodeScale = 1_000_000;
                double rawDuration = 0;
                int ipos = payloadStart;
                while (ipos < elemEnd && TryReadEbmlElement(data, ipos, elemEnd, out uint iid, out int ip, out int ie))
                {
                    if (iid == 0x2AD7B1)
                    {
                        ulong scale = ReadEbmlUInt(data[ip..ie]);
                        if (scale > 0)
                            timecodeScale = scale;
                    }
                    else if (iid == 0x4489)
                    {
                        rawDuration = ReadEbmlFloat(data[ip..ie]);
                    }

                    if (ie <= ipos) break;
                    ipos = ie;
                }

                if (rawDuration > 0)
                    durationMs = rawDuration * timecodeScale / 1_000_000.0;
            }
            else if (id == 0x1654AE6B && (width == 0 || height == 0)) // Tracks
            {
                int tpos = payloadStart;
                while (tpos < elemEnd && TryReadEbmlElement(data, tpos, elemEnd, out uint tid, out int tp, out int te))
                {
                    if (tid == 0xAE) // TrackEntry
                    {
                        int epos = tp;
                        while (epos < te && TryReadEbmlElement(data, epos, te, out uint eid, out int ep, out int ee))
                        {
                            if (eid == 0xE0) // Video
                            {
                                int vpos = ep;
                                while (vpos < ee && TryReadEbmlElement(data, vpos, ee, out uint vid, out int vp, out int ve))
                                {
                                    if (vid == 0xB0)
                                        width = (int)ReadEbmlUInt(data[vp..ve]);
                                    else if (vid == 0xBA)
                                        height = (int)ReadEbmlUInt(data[vp..ve]);

                                    if (ve <= vpos) break;
                                    vpos = ve;
                                }
                            }

                            if (ee <= epos) break;
                            epos = ee;
                        }
                    }

                    if (te <= tpos) break;
                    tpos = te;
                }
            }
            else if (id == 0x1F43B675) // Cluster — stop scanning metadata
            {
                break;
            }

            if (elemEnd <= pos) break;
            pos = elemEnd;
        }
    }

    private static bool TryReadEbmlElement(ReadOnlySpan<byte> data, int offset, int limit, out uint id, out int payloadStart, out int elemEnd)
    {
        id = 0;
        payloadStart = 0;
        elemEnd = 0;

        if (offset < 0 || offset >= limit)
            return false;

        if (!TryReadEbmlVint(data, offset, limit, stripMarker: false, out ulong rawId, out int idLen, out _))
            return false;

        int sizeOffset = offset + idLen;
        if (!TryReadEbmlVint(data, sizeOffset, limit, stripMarker: true, out ulong size, out int sizeLen, out bool unknownSize))
            return false;

        id = (uint)rawId;
        payloadStart = sizeOffset + sizeLen;
        if (unknownSize || size > (ulong)(limit - payloadStart))
            elemEnd = limit;
        else
            elemEnd = payloadStart + (int)size;

        return elemEnd >= payloadStart;
    }

    private static bool TryReadEbmlVint(ReadOnlySpan<byte> data, int offset, int limit, bool stripMarker, out ulong value, out int byteLen, out bool allOnes)
    {
        value = 0;
        byteLen = 0;
        allOnes = false;

        if (offset >= limit)
            return false;

        byte first = data[offset];
        if (first == 0)
            return false;

        int mask = 0x80;
        int len = 1;
        while (len <= 8 && (first & mask) == 0)
        {
            mask >>= 1;
            len++;
        }

        if (len > 8 || offset + len > limit)
            return false;

        ulong v = stripMarker ? (ulong)(first & (mask - 1)) : first;
        ulong maxPayload = stripMarker ? (ulong)(mask - 1) : 0xFF;
        bool ones = v == maxPayload;

        for (int i = 1; i < len; i++)
        {
            byte b = data[offset + i];
            v = (v << 8) | b;
            if (b != 0xFF)
                ones = false;
        }

        value = v;
        byteLen = len;
        allOnes = ones;
        return true;
    }

    private static ulong ReadEbmlUInt(ReadOnlySpan<byte> bytes)
    {
        ulong v = 0;
        int count = Math.Min(8, bytes.Length);
        for (int i = 0; i < count; i++)
            v = (v << 8) | bytes[i];
        return v;
    }

    private static double ReadEbmlFloat(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length == 4)
            return BinaryPrimitives.ReadSingleBigEndian(bytes);
        if (bytes.Length == 8)
            return BinaryPrimitives.ReadDoubleBigEndian(bytes);
        return 0;
    }

    private static bool TryParseAvi(ReadOnlySpan<byte> data, out WasmVideoHeaderInfo info)
    {
        info = default;
        if (data.Length < 12)
            return false;

        // "RIFF" .... "AVI "
        if (data[0] != 0x52 || data[1] != 0x49 || data[2] != 0x46 || data[3] != 0x46 ||
            data[8] != 0x41 || data[9] != 0x56 || data[10] != 0x49 || data[11] != 0x20)
            return false;

        double durationMs = 0;
        int width = 0;
        int height = 0;

        int pos = 12;
        int limit = Math.Min(data.Length, 4096);
        while (pos + 8 <= limit)
        {
            uint chunkId = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(pos, 4));
            uint chunkSize = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(pos + 4, 4));
            int payload = pos + 8;

            if (chunkId == 0x5453494C && payload + 4 <= data.Length) // "LIST"
            {
                pos = payload + 4;
                continue;
            }

            if (chunkId == 0x68697661 && payload + 40 <= data.Length) // "avih"
            {
                uint microSecPerFrame = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(payload, 4));
                uint totalFrames = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(payload + 16, 4));
                width = (int)BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(payload + 32, 4));
                height = (int)BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(payload + 36, 4));
                if (microSecPerFrame > 0 && totalFrames > 0)
                    durationMs = totalFrames * (microSecPerFrame / 1000.0);
                break;
            }

            int step = 8 + (int)Math.Min(chunkSize + (chunkSize & 1), int.MaxValue - 8);
            if (step <= 8) break;
            pos += step;
        }

        info = new WasmVideoHeaderInfo("video/x-msvideo", durationMs, width, height);
        return true;
    }
}
