using System.Runtime.InteropServices;
using osu.Framework.Graphics.Rendering;

namespace OsuWasm.Core.Graphics;

internal interface IWasmUniformBuffer
{
    uint Version { get; }
    void CopyBytesTo(ref byte[] scratch, out int length);
}

internal sealed class WasmUniformBuffer<TData> : IUniformBuffer<TData>, IWasmUniformBuffer
    where TData : unmanaged, IEquatable<TData>
{
    private TData data;
    private uint version = 1;

    public uint Version => Volatile.Read(ref version);

    public TData Data
    {
        get => data;
        set
        {
            if (!value.Equals(data))
            {
                data = value;
                Interlocked.Increment(ref version);
            }
        }
    }

    public void CopyBytesTo(ref byte[] scratch, out int length)
    {
        ReadOnlySpan<byte> src = MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref data, 1));
        length = src.Length;
        if (scratch.Length < length)
            scratch = new byte[length];
        src.CopyTo(scratch);
    }

    public void Dispose()
    {
    }
}

internal sealed class WasmShaderStorageBufferObject<TData> : IShaderStorageBufferObject<TData>
    where TData : unmanaged, IEquatable<TData>
{
    private readonly TData[] data;

    public int Size => data.Length;

    public WasmShaderStorageBufferObject(int ssboSize)
    {
        data = new TData[Math.Max(1, ssboSize)];
    }

    public TData this[int index]
    {
        get => data[index];
        set => data[index] = value;
    }

    public void Dispose()
    {
    }
}
