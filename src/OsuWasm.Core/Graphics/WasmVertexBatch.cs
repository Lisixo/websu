using System.Runtime.InteropServices;
using osu.Framework.Graphics.Rendering;
using osu.Framework.Graphics.Rendering.Vertices;

namespace OsuWasm.Core.Graphics;

internal sealed class WasmVertexBatch<TVertex> : IVertexBatch<TVertex>
    where TVertex : unmanaged, IEquatable<TVertex>, IVertex
{
    private readonly WasmGpuRendererBase renderer;
    private readonly PrimitiveTopology topology;
    private readonly bool isQuad;
    private readonly WasmVertexLayoutDescriptor layout;
    private readonly TVertex[] vertices;
    private int count;

    public int Size { get; }
    public Action<TVertex> AddAction { get; }

    public WasmVertexBatch(WasmGpuRendererBase renderer, int size, PrimitiveTopology topology, bool isQuad)
    {
        this.renderer = renderer;
        this.topology = topology;
        this.isQuad = isQuad;
        layout = WasmVertexLayout<TVertex>.Descriptor;
        int vertexCapacity = isQuad ? Math.Max(1, size) * IRenderer.VERTICES_PER_QUAD : Math.Max(3, size);
        Size = vertexCapacity;
        vertices = new TVertex[vertexCapacity];
        AddAction = Add;
    }

    public void Add(TVertex vertex)
    {
        if (count == 0)
            renderer.SetActiveBatch(this);

        if (count >= vertices.Length)
            Draw();

        if (count == 0)
            renderer.SetActiveBatch(this);

        vertices[count++] = vertex;
    }

    public int Draw()
    {
        if (count == 0)
            return 0;

        int drawn = count;
        count = 0;

        renderer.EnsureVertexLayoutRegistered(layout);

        if (isQuad)
        {
            int quadCount = drawn / 4;
            if (quadCount == 0)
                return 0;

            ReadOnlySpan<byte> bytes = MemoryMarshal.AsBytes(vertices.AsSpan(0, quadCount * 4));
            renderer.SubmitQuadSpan(layout.LayoutId, bytes, quadCount);
            return quadCount * 6;
        }
        else
        {
            ReadOnlySpan<byte> bytes = MemoryMarshal.AsBytes(vertices.AsSpan(0, drawn));
            renderer.SubmitVertexSpan(layout.LayoutId, bytes, drawn, topology);
            return drawn;
        }
    }

    void IVertexBatch.ResetCounters()
    {
        count = 0;
    }

    public void Dispose()
    {
    }
}
