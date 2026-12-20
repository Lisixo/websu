using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Text;

namespace OsuWasm.Core.Graphics;

/// <summary>
/// Lock-free on the DrawThread, double-buffered binary command encoder that batches an entire frame's
/// GPU calls into a single byte span flushed atomically at SwapBuffers().
/// Off-thread resource creation/resize and disposal commands are staged in lock-protected auxiliary buffers.
/// </summary>
public sealed class WasmRenderCommandBuffer
{
    internal const byte OpResizeSurface = 1;
    internal const byte OpClear = 2;
    internal const byte OpSetViewport = 3;
    internal const byte OpSetScissorState = 4;
    internal const byte OpSetScissor = 5;
    internal const byte OpSetBlend = 6;
    internal const byte OpSetBlendMask = 7;
    internal const byte OpCreateTexture = 8;
    internal const byte OpResizeTexture = 9;
    internal const byte OpUploadTexture = 10;
    internal const byte OpBindTexture = 11;
    internal const byte OpDeleteTexture = 12;
    internal const byte OpCreateFrameBuffer = 13;
    internal const byte OpResizeFrameBuffer = 14;
    internal const byte OpBindFrameBuffer = 15;
    internal const byte OpDeleteFrameBuffer = 16;
    internal const byte OpUseShader = 17;
    internal const byte OpUpdateGlobalUniforms = 18;
    internal const byte OpUpdateNamedUniforms = 19;
    internal const byte OpDrawVertices = 20;
    internal const byte OpCreateShader = 21;
    internal const byte OpDeleteShader = 22;
    internal const byte OpRegisterVertexLayout = 23;
    internal const byte OpSetDepthInfo = 24;
    internal const byte OpSetStencilInfo = 25;
    internal const byte OpDrawIndexedQuads = 26;
    internal const byte OpUploadEncodedTexture = 27;
    internal const byte OpUploadVideoTexture = 28;

    private readonly object auxLock = new();

    private byte[] writeBuf = new byte[524288];
    private byte[] flushBuf = new byte[524288];
    private int writeOffset;

    private byte[] auxPreBuf = new byte[16384];
    private int auxPreOffset;

    private byte[] auxDeleteBuf = new byte[4096];
    private int auxDeleteOffset;

    private byte[] combinedFlushBuf = new byte[524288];
    private int drawThreadId;

    private bool IsDrawThread => Volatile.Read(ref drawThreadId) == Environment.CurrentManagedThreadId;

    public void BeginFrame()
    {
        Volatile.Write(ref drawThreadId, Environment.CurrentManagedThreadId);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void EnsureCapacity(ref byte[] buf, int offset, int additionalBytes)
    {
        int required = offset + additionalBytes;
        if (required <= buf.Length)
            return;

        int newCap = buf.Length;
        while (newCap < required)
            newCap *= 2;
        Array.Resize(ref buf, newCap);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteInt32(byte[] buf, ref int offset, int value)
    {
        if (!BitConverter.IsLittleEndian)
            value = BinaryPrimitives.ReverseEndianness(value);
        Unsafe.WriteUnaligned(ref buf[offset], value);
        offset += 4;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteSingle(byte[] buf, ref int offset, float value)
    {
        if (!BitConverter.IsLittleEndian)
        {
            int bits = BinaryPrimitives.ReverseEndianness(BitConverter.SingleToInt32Bits(value));
            Unsafe.WriteUnaligned(ref buf[offset], bits);
        }
        else
        {
            Unsafe.WriteUnaligned(ref buf[offset], value);
        }
        offset += 4;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteBool(byte[] buf, ref int offset, bool value)
    {
        buf[offset++] = value ? (byte)1 : (byte)0;
    }

    private static void WriteString(ref byte[] buf, ref int offset, string value)
    {
        int byteCount = Encoding.UTF8.GetByteCount(value);
        EnsureCapacity(ref buf, offset, 4 + byteCount);
        WriteInt32(buf, ref offset, byteCount);
        if (byteCount > 0)
        {
            Encoding.UTF8.GetBytes(value, buf.AsSpan(offset, byteCount));
            offset += byteCount;
        }
    }

    public void WriteResizeSurface(int width, int height)
    {
        if (IsDrawThread)
        {
            EnsureCapacity(ref writeBuf, writeOffset, 9);
            writeBuf[writeOffset++] = OpResizeSurface;
            WriteInt32(writeBuf, ref writeOffset, width);
            WriteInt32(writeBuf, ref writeOffset, height);
            return;
        }

        lock (auxLock)
        {
            EnsureCapacity(ref auxPreBuf, auxPreOffset, 9);
            auxPreBuf[auxPreOffset++] = OpResizeSurface;
            WriteInt32(auxPreBuf, ref auxPreOffset, width);
            WriteInt32(auxPreBuf, ref auxPreOffset, height);
        }
    }

    public void WriteClear(float r, float g, float b, float a, float depth, int stencil, bool clearDepth, bool clearStencil)
    {
        if (IsDrawThread)
        {
            WriteClearTo(ref writeBuf, ref writeOffset, r, g, b, a, depth, stencil, clearDepth, clearStencil);
            return;
        }

        lock (auxLock)
            WriteClearTo(ref auxPreBuf, ref auxPreOffset, r, g, b, a, depth, stencil, clearDepth, clearStencil);
    }

    private static void WriteClearTo(ref byte[] buf, ref int offset, float r, float g, float b, float a, float depth, int stencil, bool clearDepth, bool clearStencil)
    {
        EnsureCapacity(ref buf, offset, 27);
        buf[offset++] = OpClear;
        WriteSingle(buf, ref offset, r);
        WriteSingle(buf, ref offset, g);
        WriteSingle(buf, ref offset, b);
        WriteSingle(buf, ref offset, a);
        WriteSingle(buf, ref offset, depth);
        WriteInt32(buf, ref offset, stencil);
        WriteBool(buf, ref offset, clearDepth);
        WriteBool(buf, ref offset, clearStencil);
    }

    public void WriteSetViewport(int x, int y, int width, int height)
    {
        if (IsDrawThread)
        {
            EnsureCapacity(ref writeBuf, writeOffset, 17);
            writeBuf[writeOffset++] = OpSetViewport;
            WriteInt32(writeBuf, ref writeOffset, x);
            WriteInt32(writeBuf, ref writeOffset, y);
            WriteInt32(writeBuf, ref writeOffset, width);
            WriteInt32(writeBuf, ref writeOffset, height);
            return;
        }

        lock (auxLock)
        {
            EnsureCapacity(ref auxPreBuf, auxPreOffset, 17);
            auxPreBuf[auxPreOffset++] = OpSetViewport;
            WriteInt32(auxPreBuf, ref auxPreOffset, x);
            WriteInt32(auxPreBuf, ref auxPreOffset, y);
            WriteInt32(auxPreBuf, ref auxPreOffset, width);
            WriteInt32(auxPreBuf, ref auxPreOffset, height);
        }
    }

    public void WriteSetScissorState(bool enabled)
    {
        if (IsDrawThread)
        {
            EnsureCapacity(ref writeBuf, writeOffset, 2);
            writeBuf[writeOffset++] = OpSetScissorState;
            WriteBool(writeBuf, ref writeOffset, enabled);
            return;
        }

        lock (auxLock)
        {
            EnsureCapacity(ref auxPreBuf, auxPreOffset, 2);
            auxPreBuf[auxPreOffset++] = OpSetScissorState;
            WriteBool(auxPreBuf, ref auxPreOffset, enabled);
        }
    }

    public void WriteSetScissor(int x, int y, int width, int height)
    {
        if (IsDrawThread)
        {
            EnsureCapacity(ref writeBuf, writeOffset, 17);
            writeBuf[writeOffset++] = OpSetScissor;
            WriteInt32(writeBuf, ref writeOffset, x);
            WriteInt32(writeBuf, ref writeOffset, y);
            WriteInt32(writeBuf, ref writeOffset, width);
            WriteInt32(writeBuf, ref writeOffset, height);
            return;
        }

        lock (auxLock)
        {
            EnsureCapacity(ref auxPreBuf, auxPreOffset, 17);
            auxPreBuf[auxPreOffset++] = OpSetScissor;
            WriteInt32(auxPreBuf, ref auxPreOffset, x);
            WriteInt32(auxPreBuf, ref auxPreOffset, y);
            WriteInt32(auxPreBuf, ref auxPreOffset, width);
            WriteInt32(auxPreBuf, ref auxPreOffset, height);
        }
    }

    public void WriteSetBlend(bool disabled, int srcColor, int dstColor, int srcAlpha, int dstAlpha, int rgbEq, int alphaEq)
    {
        if (IsDrawThread)
        {
            WriteSetBlendTo(ref writeBuf, ref writeOffset, disabled, srcColor, dstColor, srcAlpha, dstAlpha, rgbEq, alphaEq);
            return;
        }

        lock (auxLock)
            WriteSetBlendTo(ref auxPreBuf, ref auxPreOffset, disabled, srcColor, dstColor, srcAlpha, dstAlpha, rgbEq, alphaEq);
    }

    private static void WriteSetBlendTo(ref byte[] buf, ref int offset, bool disabled, int srcColor, int dstColor, int srcAlpha, int dstAlpha, int rgbEq, int alphaEq)
    {
        EnsureCapacity(ref buf, offset, 26);
        buf[offset++] = OpSetBlend;
        WriteBool(buf, ref offset, disabled);
        WriteInt32(buf, ref offset, srcColor);
        WriteInt32(buf, ref offset, dstColor);
        WriteInt32(buf, ref offset, srcAlpha);
        WriteInt32(buf, ref offset, dstAlpha);
        WriteInt32(buf, ref offset, rgbEq);
        WriteInt32(buf, ref offset, alphaEq);
    }

    public void WriteSetBlendMask(bool r, bool g, bool b, bool a)
    {
        if (IsDrawThread)
        {
            EnsureCapacity(ref writeBuf, writeOffset, 5);
            writeBuf[writeOffset++] = OpSetBlendMask;
            WriteBool(writeBuf, ref writeOffset, r);
            WriteBool(writeBuf, ref writeOffset, g);
            WriteBool(writeBuf, ref writeOffset, b);
            WriteBool(writeBuf, ref writeOffset, a);
            return;
        }

        lock (auxLock)
        {
            EnsureCapacity(ref auxPreBuf, auxPreOffset, 5);
            auxPreBuf[auxPreOffset++] = OpSetBlendMask;
            WriteBool(auxPreBuf, ref auxPreOffset, r);
            WriteBool(auxPreBuf, ref auxPreOffset, g);
            WriteBool(auxPreBuf, ref auxPreOffset, b);
            WriteBool(auxPreBuf, ref auxPreOffset, a);
        }
    }

    public void WriteCreateTexture(int texId, int width, int height, int filteringMode, int pixelFormat)
    {
        if (IsDrawThread)
        {
            WriteCreateTextureTo(ref writeBuf, ref writeOffset, texId, width, height, filteringMode, pixelFormat);
            return;
        }

        lock (auxLock)
            WriteCreateTextureTo(ref auxPreBuf, ref auxPreOffset, texId, width, height, filteringMode, pixelFormat);
    }

    private static void WriteCreateTextureTo(ref byte[] buf, ref int offset, int texId, int width, int height, int filteringMode, int pixelFormat)
    {
        EnsureCapacity(ref buf, offset, 21);
        buf[offset++] = OpCreateTexture;
        WriteInt32(buf, ref offset, texId);
        WriteInt32(buf, ref offset, width);
        WriteInt32(buf, ref offset, height);
        WriteInt32(buf, ref offset, filteringMode);
        WriteInt32(buf, ref offset, pixelFormat);
    }

    public void WriteResizeTexture(int texId, int width, int height)
    {
        if (IsDrawThread)
        {
            EnsureCapacity(ref writeBuf, writeOffset, 13);
            writeBuf[writeOffset++] = OpResizeTexture;
            WriteInt32(writeBuf, ref writeOffset, texId);
            WriteInt32(writeBuf, ref writeOffset, width);
            WriteInt32(writeBuf, ref writeOffset, height);
            return;
        }

        lock (auxLock)
        {
            EnsureCapacity(ref auxPreBuf, auxPreOffset, 13);
            auxPreBuf[auxPreOffset++] = OpResizeTexture;
            WriteInt32(auxPreBuf, ref auxPreOffset, texId);
            WriteInt32(auxPreBuf, ref auxPreOffset, width);
            WriteInt32(auxPreBuf, ref auxPreOffset, height);
        }
    }

    public void WriteUploadTexture(int texId, int x, int y, int width, int height, ReadOnlySpan<byte> rgba)
    {
        if (IsDrawThread)
        {
            WriteUploadTextureTo(ref writeBuf, ref writeOffset, texId, x, y, width, height, rgba);
            return;
        }

        lock (auxLock)
            WriteUploadTextureTo(ref auxPreBuf, ref auxPreOffset, texId, x, y, width, height, rgba);
    }

    private static void WriteUploadTextureTo(ref byte[] buf, ref int offset, int texId, int x, int y, int width, int height, ReadOnlySpan<byte> rgba)
    {
        EnsureCapacity(ref buf, offset, 25 + rgba.Length);
        buf[offset++] = OpUploadTexture;
        WriteInt32(buf, ref offset, texId);
        WriteInt32(buf, ref offset, x);
        WriteInt32(buf, ref offset, y);
        WriteInt32(buf, ref offset, width);
        WriteInt32(buf, ref offset, height);
        WriteInt32(buf, ref offset, rgba.Length);
        rgba.CopyTo(buf.AsSpan(offset, rgba.Length));
        offset += rgba.Length;
    }

    public void WriteUploadEncodedTexture(int texId, int x, int y, int width, int height, byte mimeId, ReadOnlySpan<byte> encodedBytes)
    {
        if (IsDrawThread)
        {
            WriteUploadEncodedTextureTo(ref writeBuf, ref writeOffset, texId, x, y, width, height, mimeId, encodedBytes);
            return;
        }

        lock (auxLock)
            WriteUploadEncodedTextureTo(ref auxPreBuf, ref auxPreOffset, texId, x, y, width, height, mimeId, encodedBytes);
    }

    private static void WriteUploadEncodedTextureTo(ref byte[] buf, ref int offset, int texId, int x, int y, int width, int height, byte mimeId, ReadOnlySpan<byte> encodedBytes)
    {
        EnsureCapacity(ref buf, offset, 26 + encodedBytes.Length);
        buf[offset++] = OpUploadEncodedTexture;
        WriteInt32(buf, ref offset, texId);
        WriteInt32(buf, ref offset, x);
        WriteInt32(buf, ref offset, y);
        WriteInt32(buf, ref offset, width);
        WriteInt32(buf, ref offset, height);
        buf[offset++] = mimeId;
        WriteInt32(buf, ref offset, encodedBytes.Length);
        encodedBytes.CopyTo(buf.AsSpan(offset, encodedBytes.Length));
        offset += encodedBytes.Length;
    }

    public void WriteUploadVideoTexture(int texId, int videoId)
    {
        if (IsDrawThread)
        {
            EnsureCapacity(ref writeBuf, writeOffset, 9);
            writeBuf[writeOffset++] = OpUploadVideoTexture;
            WriteInt32(writeBuf, ref writeOffset, texId);
            WriteInt32(writeBuf, ref writeOffset, videoId);
            return;
        }

        lock (auxLock)
        {
            EnsureCapacity(ref auxPreBuf, auxPreOffset, 9);
            auxPreBuf[auxPreOffset++] = OpUploadVideoTexture;
            WriteInt32(auxPreBuf, ref auxPreOffset, texId);
            WriteInt32(auxPreBuf, ref auxPreOffset, videoId);
        }
    }

    public void WriteBindTexture(int texId, int unit)
    {
        if (IsDrawThread)
        {
            EnsureCapacity(ref writeBuf, writeOffset, 9);
            writeBuf[writeOffset++] = OpBindTexture;
            WriteInt32(writeBuf, ref writeOffset, texId);
            WriteInt32(writeBuf, ref writeOffset, unit);
            return;
        }

        lock (auxLock)
        {
            EnsureCapacity(ref auxPreBuf, auxPreOffset, 9);
            auxPreBuf[auxPreOffset++] = OpBindTexture;
            WriteInt32(auxPreBuf, ref auxPreOffset, texId);
            WriteInt32(auxPreBuf, ref auxPreOffset, unit);
        }
    }

    public void WriteDeleteTexture(int texId)
    {
        if (IsDrawThread)
        {
            EnsureCapacity(ref writeBuf, writeOffset, 5);
            writeBuf[writeOffset++] = OpDeleteTexture;
            WriteInt32(writeBuf, ref writeOffset, texId);
            return;
        }

        lock (auxLock)
        {
            EnsureCapacity(ref auxDeleteBuf, auxDeleteOffset, 5);
            auxDeleteBuf[auxDeleteOffset++] = OpDeleteTexture;
            WriteInt32(auxDeleteBuf, ref auxDeleteOffset, texId);
        }
    }

    public void WriteCreateFrameBuffer(int fboId, int texId, bool withDepthStencil)
    {
        if (IsDrawThread)
        {
            EnsureCapacity(ref writeBuf, writeOffset, 10);
            writeBuf[writeOffset++] = OpCreateFrameBuffer;
            WriteInt32(writeBuf, ref writeOffset, fboId);
            WriteInt32(writeBuf, ref writeOffset, texId);
            WriteBool(writeBuf, ref writeOffset, withDepthStencil);
            return;
        }

        lock (auxLock)
        {
            EnsureCapacity(ref auxPreBuf, auxPreOffset, 10);
            auxPreBuf[auxPreOffset++] = OpCreateFrameBuffer;
            WriteInt32(auxPreBuf, ref auxPreOffset, fboId);
            WriteInt32(auxPreBuf, ref auxPreOffset, texId);
            WriteBool(auxPreBuf, ref auxPreOffset, withDepthStencil);
        }
    }

    public void WriteResizeFrameBuffer(int fboId, int texId, int width, int height, bool withDepthStencil)
    {
        if (IsDrawThread)
        {
            EnsureCapacity(ref writeBuf, writeOffset, 18);
            writeBuf[writeOffset++] = OpResizeFrameBuffer;
            WriteInt32(writeBuf, ref writeOffset, fboId);
            WriteInt32(writeBuf, ref writeOffset, texId);
            WriteInt32(writeBuf, ref writeOffset, width);
            WriteInt32(writeBuf, ref writeOffset, height);
            WriteBool(writeBuf, ref writeOffset, withDepthStencil);
            return;
        }

        lock (auxLock)
        {
            EnsureCapacity(ref auxPreBuf, auxPreOffset, 18);
            auxPreBuf[auxPreOffset++] = OpResizeFrameBuffer;
            WriteInt32(auxPreBuf, ref auxPreOffset, fboId);
            WriteInt32(auxPreBuf, ref auxPreOffset, texId);
            WriteInt32(auxPreBuf, ref auxPreOffset, width);
            WriteInt32(auxPreBuf, ref auxPreOffset, height);
            WriteBool(auxPreBuf, ref auxPreOffset, withDepthStencil);
        }
    }

    public void WriteBindFrameBuffer(int fboId)
    {
        if (IsDrawThread)
        {
            EnsureCapacity(ref writeBuf, writeOffset, 5);
            writeBuf[writeOffset++] = OpBindFrameBuffer;
            WriteInt32(writeBuf, ref writeOffset, fboId);
            return;
        }

        lock (auxLock)
        {
            EnsureCapacity(ref auxPreBuf, auxPreOffset, 5);
            auxPreBuf[auxPreOffset++] = OpBindFrameBuffer;
            WriteInt32(auxPreBuf, ref auxPreOffset, fboId);
        }
    }

    public void WriteDeleteFrameBuffer(int fboId)
    {
        if (IsDrawThread)
        {
            EnsureCapacity(ref writeBuf, writeOffset, 5);
            writeBuf[writeOffset++] = OpDeleteFrameBuffer;
            WriteInt32(writeBuf, ref writeOffset, fboId);
            return;
        }

        lock (auxLock)
        {
            EnsureCapacity(ref auxDeleteBuf, auxDeleteOffset, 5);
            auxDeleteBuf[auxDeleteOffset++] = OpDeleteFrameBuffer;
            WriteInt32(auxDeleteBuf, ref auxDeleteOffset, fboId);
        }
    }

    public void WriteUseShader(int shaderId)
    {
        if (IsDrawThread)
        {
            EnsureCapacity(ref writeBuf, writeOffset, 5);
            writeBuf[writeOffset++] = OpUseShader;
            WriteInt32(writeBuf, ref writeOffset, shaderId);
            return;
        }

        lock (auxLock)
        {
            EnsureCapacity(ref auxPreBuf, auxPreOffset, 5);
            auxPreBuf[auxPreOffset++] = OpUseShader;
            WriteInt32(auxPreBuf, ref auxPreOffset, shaderId);
        }
    }

    public void WriteUpdateGlobalUniforms(ReadOnlySpan<byte> data)
    {
        if (IsDrawThread)
        {
            EnsureCapacity(ref writeBuf, writeOffset, 5 + data.Length);
            writeBuf[writeOffset++] = OpUpdateGlobalUniforms;
            WriteInt32(writeBuf, ref writeOffset, data.Length);
            data.CopyTo(writeBuf.AsSpan(writeOffset, data.Length));
            writeOffset += data.Length;
            return;
        }

        lock (auxLock)
        {
            EnsureCapacity(ref auxPreBuf, auxPreOffset, 5 + data.Length);
            auxPreBuf[auxPreOffset++] = OpUpdateGlobalUniforms;
            WriteInt32(auxPreBuf, ref auxPreOffset, data.Length);
            data.CopyTo(auxPreBuf.AsSpan(auxPreOffset, data.Length));
            auxPreOffset += data.Length;
        }
    }

    public void WriteUpdateNamedUniforms(int blockId, ReadOnlySpan<byte> data)
    {
        if (IsDrawThread)
        {
            EnsureCapacity(ref writeBuf, writeOffset, 9 + data.Length);
            writeBuf[writeOffset++] = OpUpdateNamedUniforms;
            WriteInt32(writeBuf, ref writeOffset, blockId);
            WriteInt32(writeBuf, ref writeOffset, data.Length);
            data.CopyTo(writeBuf.AsSpan(writeOffset, data.Length));
            writeOffset += data.Length;
            return;
        }

        lock (auxLock)
        {
            EnsureCapacity(ref auxPreBuf, auxPreOffset, 9 + data.Length);
            auxPreBuf[auxPreOffset++] = OpUpdateNamedUniforms;
            WriteInt32(auxPreBuf, ref auxPreOffset, blockId);
            WriteInt32(auxPreBuf, ref auxPreOffset, data.Length);
            data.CopyTo(auxPreBuf.AsSpan(auxPreOffset, data.Length));
            auxPreOffset += data.Length;
        }
    }

    public void WriteDrawVertices(int layoutId, int vertexCount, int topology, ReadOnlySpan<byte> vertexBytes)
    {
        if (IsDrawThread)
        {
            EnsureCapacity(ref writeBuf, writeOffset, 17 + vertexBytes.Length);
            writeBuf[writeOffset++] = OpDrawVertices;
            WriteInt32(writeBuf, ref writeOffset, layoutId);
            WriteInt32(writeBuf, ref writeOffset, vertexCount);
            WriteInt32(writeBuf, ref writeOffset, topology);
            WriteInt32(writeBuf, ref writeOffset, vertexBytes.Length);
            vertexBytes.CopyTo(writeBuf.AsSpan(writeOffset, vertexBytes.Length));
            writeOffset += vertexBytes.Length;
            return;
        }

        lock (auxLock)
        {
            EnsureCapacity(ref auxPreBuf, auxPreOffset, 17 + vertexBytes.Length);
            auxPreBuf[auxPreOffset++] = OpDrawVertices;
            WriteInt32(auxPreBuf, ref auxPreOffset, layoutId);
            WriteInt32(auxPreBuf, ref auxPreOffset, vertexCount);
            WriteInt32(auxPreBuf, ref auxPreOffset, topology);
            WriteInt32(auxPreBuf, ref auxPreOffset, vertexBytes.Length);
            vertexBytes.CopyTo(auxPreBuf.AsSpan(auxPreOffset, vertexBytes.Length));
            auxPreOffset += vertexBytes.Length;
        }
    }

    public void WriteDrawIndexedQuads(int layoutId, int quadCount, ReadOnlySpan<byte> vertexBytes)
    {
        if (IsDrawThread)
        {
            EnsureCapacity(ref writeBuf, writeOffset, 13 + vertexBytes.Length);
            writeBuf[writeOffset++] = OpDrawIndexedQuads;
            WriteInt32(writeBuf, ref writeOffset, layoutId);
            WriteInt32(writeBuf, ref writeOffset, quadCount);
            WriteInt32(writeBuf, ref writeOffset, vertexBytes.Length);
            vertexBytes.CopyTo(writeBuf.AsSpan(writeOffset, vertexBytes.Length));
            writeOffset += vertexBytes.Length;
            return;
        }

        lock (auxLock)
        {
            EnsureCapacity(ref auxPreBuf, auxPreOffset, 13 + vertexBytes.Length);
            auxPreBuf[auxPreOffset++] = OpDrawIndexedQuads;
            WriteInt32(auxPreBuf, ref auxPreOffset, layoutId);
            WriteInt32(auxPreBuf, ref auxPreOffset, quadCount);
            WriteInt32(auxPreBuf, ref auxPreOffset, vertexBytes.Length);
            vertexBytes.CopyTo(auxPreBuf.AsSpan(auxPreOffset, vertexBytes.Length));
            auxPreOffset += vertexBytes.Length;
        }
    }

    public void WriteCreateShader(
        int shaderId,
        string name,
        string vsSource,
        string fsSource,
        IReadOnlyList<(string UniformName, int Unit)> textureBindings,
        IReadOnlyList<(string BlockName, int BlockId)> customUboBindings)
    {
        if (IsDrawThread)
        {
            WriteCreateShaderTo(ref writeBuf, ref writeOffset, shaderId, name, vsSource, fsSource, textureBindings, customUboBindings);
            return;
        }

        lock (auxLock)
            WriteCreateShaderTo(ref auxPreBuf, ref auxPreOffset, shaderId, name, vsSource, fsSource, textureBindings, customUboBindings);
    }

    private static void WriteCreateShaderTo(
        ref byte[] buf,
        ref int offset,
        int shaderId,
        string name,
        string vsSource,
        string fsSource,
        IReadOnlyList<(string UniformName, int Unit)> textureBindings,
        IReadOnlyList<(string BlockName, int BlockId)> customUboBindings)
    {
        EnsureCapacity(ref buf, offset, 5);
        buf[offset++] = OpCreateShader;
        WriteInt32(buf, ref offset, shaderId);
        WriteString(ref buf, ref offset, name);
        WriteString(ref buf, ref offset, vsSource);
        WriteString(ref buf, ref offset, fsSource);

        EnsureCapacity(ref buf, offset, 4);
        WriteInt32(buf, ref offset, textureBindings.Count);
        foreach (var (uniformName, unit) in textureBindings)
        {
            WriteString(ref buf, ref offset, uniformName);
            EnsureCapacity(ref buf, offset, 4);
            WriteInt32(buf, ref offset, unit);
        }

        EnsureCapacity(ref buf, offset, 4);
        WriteInt32(buf, ref offset, customUboBindings.Count);
        foreach (var (blockName, blockId) in customUboBindings)
        {
            WriteString(ref buf, ref offset, blockName);
            EnsureCapacity(ref buf, offset, 4);
            WriteInt32(buf, ref offset, blockId);
        }
    }

    public void WriteDeleteShader(int shaderId)
    {
        if (IsDrawThread)
        {
            EnsureCapacity(ref writeBuf, writeOffset, 5);
            writeBuf[writeOffset++] = OpDeleteShader;
            WriteInt32(writeBuf, ref writeOffset, shaderId);
            return;
        }

        lock (auxLock)
        {
            EnsureCapacity(ref auxDeleteBuf, auxDeleteOffset, 5);
            auxDeleteBuf[auxDeleteOffset++] = OpDeleteShader;
            WriteInt32(auxDeleteBuf, ref auxDeleteOffset, shaderId);
        }
    }

    internal void WriteRegisterVertexLayout(WasmVertexLayoutDescriptor layout)
    {
        if (IsDrawThread)
        {
            WriteRegisterVertexLayoutTo(ref writeBuf, ref writeOffset, layout);
            return;
        }

        lock (auxLock)
            WriteRegisterVertexLayoutTo(ref auxPreBuf, ref auxPreOffset, layout);
    }

    private static void WriteRegisterVertexLayoutTo(ref byte[] buf, ref int offset, WasmVertexLayoutDescriptor layout)
    {
        EnsureCapacity(ref buf, offset, 13 + layout.Attributes.Length * 17);
        buf[offset++] = OpRegisterVertexLayout;
        WriteInt32(buf, ref offset, layout.LayoutId);
        WriteInt32(buf, ref offset, layout.Stride);
        WriteInt32(buf, ref offset, layout.Attributes.Length);
        foreach (var attr in layout.Attributes)
        {
            WriteInt32(buf, ref offset, attr.Location);
            WriteInt32(buf, ref offset, attr.Count);
            WriteInt32(buf, ref offset, attr.GlType);
            WriteBool(buf, ref offset, attr.Normalized);
            WriteInt32(buf, ref offset, attr.Offset);
        }
    }

    public void WriteSetDepthInfo(bool depthTest, bool writeDepth, int glFunc)
    {
        if (IsDrawThread)
        {
            EnsureCapacity(ref writeBuf, writeOffset, 7);
            writeBuf[writeOffset++] = OpSetDepthInfo;
            WriteBool(writeBuf, ref writeOffset, depthTest);
            WriteBool(writeBuf, ref writeOffset, writeDepth);
            WriteInt32(writeBuf, ref writeOffset, glFunc);
            return;
        }

        lock (auxLock)
        {
            EnsureCapacity(ref auxPreBuf, auxPreOffset, 7);
            auxPreBuf[auxPreOffset++] = OpSetDepthInfo;
            WriteBool(auxPreBuf, ref auxPreOffset, depthTest);
            WriteBool(auxPreBuf, ref auxPreOffset, writeDepth);
            WriteInt32(auxPreBuf, ref auxPreOffset, glFunc);
        }
    }

    public void WriteSetStencilInfo(bool stencilTest, int glFunc, int testValue, int mask, int failOp, int zFailOp, int passOp)
    {
        if (IsDrawThread)
        {
            WriteSetStencilInfoTo(ref writeBuf, ref writeOffset, stencilTest, glFunc, testValue, mask, failOp, zFailOp, passOp);
            return;
        }

        lock (auxLock)
            WriteSetStencilInfoTo(ref auxPreBuf, ref auxPreOffset, stencilTest, glFunc, testValue, mask, failOp, zFailOp, passOp);
    }

    private static void WriteSetStencilInfoTo(ref byte[] buf, ref int offset, bool stencilTest, int glFunc, int testValue, int mask, int failOp, int zFailOp, int passOp)
    {
        EnsureCapacity(ref buf, offset, 26);
        buf[offset++] = OpSetStencilInfo;
        WriteBool(buf, ref offset, stencilTest);
        WriteInt32(buf, ref offset, glFunc);
        WriteInt32(buf, ref offset, testValue);
        WriteInt32(buf, ref offset, mask);
        WriteInt32(buf, ref offset, failOp);
        WriteInt32(buf, ref offset, zFailOp);
        WriteInt32(buf, ref offset, passOp);
    }

    public void Flush(Action<Span<byte>> executor)
    {
        int count = writeOffset;
        byte[] toFlush = writeBuf;
        writeBuf = flushBuf;
        flushBuf = toFlush;
        writeOffset = 0;

        int preLen;
        int delLen;
        int totalLen;
        lock (auxLock)
        {
            preLen = auxPreOffset;
            delLen = auxDeleteOffset;
            if (preLen == 0 && delLen == 0)
            {
                if (count > 0)
                    executor(toFlush.AsSpan(0, count));
                return;
            }

            totalLen = preLen + count + delLen;
            if (totalLen > combinedFlushBuf.Length)
            {
                int newCap = combinedFlushBuf.Length;
                while (newCap < totalLen)
                    newCap *= 2;
                combinedFlushBuf = new byte[newCap];
            }

            if (preLen > 0)
            {
                auxPreBuf.AsSpan(0, preLen).CopyTo(combinedFlushBuf);
                auxPreOffset = 0;
            }
            if (count > 0)
                toFlush.AsSpan(0, count).CopyTo(combinedFlushBuf.AsSpan(preLen));
            if (delLen > 0)
            {
                auxDeleteBuf.AsSpan(0, delLen).CopyTo(combinedFlushBuf.AsSpan(preLen + count));
                auxDeleteOffset = 0;
            }
        }

        if (totalLen > 0)
            executor(combinedFlushBuf.AsSpan(0, totalLen));
    }
}
