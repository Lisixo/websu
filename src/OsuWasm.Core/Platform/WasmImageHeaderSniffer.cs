using System.Buffers.Binary;
using OsuWasm.Core.Interop;

namespace OsuWasm.Core.Platform;

internal static class WasmImageHeaderSniffer
{
    private const int MaxDimension = 16384;

    public static bool TryIdentify(ReadOnlySpan<byte> data, out int width, out int height, out WasmImageMime mime)
    {
        width = 0;
        height = 0;
        mime = WasmImageMime.Unknown;

        if (TryParsePng(data, out width, out height))
        {
            mime = WasmImageMime.Png;
            return true;
        }

        if (TryParseJpeg(data, out width, out height))
        {
            mime = WasmImageMime.Jpeg;
            return true;
        }

        if (TryParseWebP(data, out width, out height))
        {
            mime = WasmImageMime.WebP;
            return true;
        }

        width = 0;
        height = 0;
        mime = WasmImageMime.Unknown;
        return false;
    }

    private static bool IsValidSize(int w, int h)
        => w > 0 && h > 0 && w <= MaxDimension && h <= MaxDimension;

    private static bool TryParsePng(ReadOnlySpan<byte> data, out int width, out int height)
    {
        width = 0;
        height = 0;

        if (data.Length < 24)
            return false;

        // PNG signature: 89 50 4E 47 0D 0A 1A 0A, followed by IHDR chunk at offset 12.
        if (data[0] != 0x89 || data[1] != 0x50 || data[2] != 0x4E || data[3] != 0x47 ||
            data[4] != 0x0D || data[5] != 0x0A || data[6] != 0x1A || data[7] != 0x0A ||
            data[12] != 0x49 || data[13] != 0x48 || data[14] != 0x44 || data[15] != 0x52)
        {
            return false;
        }

        width = BinaryPrimitives.ReadInt32BigEndian(data.Slice(16, 4));
        height = BinaryPrimitives.ReadInt32BigEndian(data.Slice(20, 4));
        return IsValidSize(width, height);
    }

    private static bool TryParseJpeg(ReadOnlySpan<byte> data, out int width, out int height)
    {
        width = 0;
        height = 0;

        if (data.Length < 4 || data[0] != 0xFF || data[1] != 0xD8)
            return false;

        int pos = 2;
        while (pos < data.Length)
        {
            if (data[pos] != 0xFF)
                return false;

            while (pos < data.Length && data[pos] == 0xFF)
                pos++;

            if (pos >= data.Length)
                return false;

            byte marker = data[pos++];

            // EOI (0xD9) or SOS (0xDA) ends header segment scanning.
            if (marker == 0xD9 || marker == 0xDA)
                break;

            // Standalone markers without payload length.
            if (marker == 0x00 || marker == 0x01 || (marker >= 0xD0 && marker <= 0xD8))
                continue;

            if (pos + 2 > data.Length)
                return false;

            ushort segLen = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos, 2));
            if (segLen < 2 || pos + segLen > data.Length)
                return false;

            // SOF0..SOF15 excluding DHT (0xC4), JPG (0xC8), DAC (0xCC).
            if (marker >= 0xC0 && marker <= 0xCF && marker != 0xC4 && marker != 0xC8 && marker != 0xCC)
            {
                if (segLen < 7)
                    return false;

                height = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos + 3, 2));
                width = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos + 5, 2));
                return IsValidSize(width, height);
            }

            pos += segLen;
        }

        return false;
    }

    private static bool TryParseWebP(ReadOnlySpan<byte> data, out int width, out int height)
    {
        width = 0;
        height = 0;

        if (data.Length < 30)
            return false;

        // RIFF....WEBP
        if (data[0] != 0x52 || data[1] != 0x49 || data[2] != 0x46 || data[3] != 0x46 ||
            data[8] != 0x57 || data[9] != 0x45 || data[10] != 0x42 || data[11] != 0x50)
        {
            return false;
        }

        // Chunk FourCC at offset 12..16
        byte c0 = data[12], c1 = data[13], c2 = data[14], c3 = data[15];

        // "VP8 "
        if (c0 == 0x56 && c1 == 0x50 && c2 == 0x38 && c3 == 0x20)
        {
            if ((data[20] & 1) != 0 || data[23] != 0x9D || data[24] != 0x01 || data[25] != 0x2A)
                return false;

            width = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(26, 2)) & 0x3FFF;
            height = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(28, 2)) & 0x3FFF;
            return IsValidSize(width, height);
        }

        // "VP8L"
        if (c0 == 0x56 && c1 == 0x50 && c2 == 0x38 && c3 == 0x4C)
        {
            if (data[20] != 0x2F)
                return false;

            uint bits = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(21, 4));
            width = (int)(bits & 0x3FFF) + 1;
            height = (int)((bits >> 14) & 0x3FFF) + 1;
            return IsValidSize(width, height);
        }

        // "VP8X"
        if (c0 == 0x56 && c1 == 0x50 && c2 == 0x38 && c3 == 0x58)
        {
            // Skip animated WebP (animation flag bit 1).
            if ((data[20] & 0x02) != 0)
                return false;

            width = 1 + (data[24] | (data[25] << 8) | (data[26] << 16));
            height = 1 + (data[27] | (data[28] << 8) | (data[29] << 16));
            return IsValidSize(width, height);
        }

        return false;
    }
}
