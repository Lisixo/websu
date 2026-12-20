using System.Reflection;
using System.Runtime.InteropServices;
using osu.Framework.Graphics.Rendering.Vertices;

namespace OsuWasm.Core.Graphics;

internal readonly record struct WasmVertexAttribute(
    int Location,
    int Count,
    int GlType,
    bool Normalized,
    int Offset);

internal sealed class WasmVertexLayoutDescriptor
{
    public int LayoutId { get; }
    public int Stride { get; }
    public WasmVertexAttribute[] Attributes { get; }

    public WasmVertexLayoutDescriptor(int layoutId, int stride, WasmVertexAttribute[] attributes)
    {
        LayoutId = layoutId;
        Stride = stride;
        Attributes = attributes;
    }
}

internal static class WasmVertexLayoutRegistry
{
    private static int nextLayoutId;

    internal static int AllocateLayoutId() => Interlocked.Increment(ref nextLayoutId);
}

internal static class WasmVertexLayout<TVertex>
    where TVertex : unmanaged, IVertex
{
    public static WasmVertexLayoutDescriptor Descriptor { get; }

    static WasmVertexLayout()
    {
        int stride = Marshal.SizeOf<TVertex>();
        var attrs = new List<WasmVertexAttribute>();
        CollectAttributes(typeof(TVertex), 0, attrs);

        Descriptor = new WasmVertexLayoutDescriptor(
            WasmVertexLayoutRegistry.AllocateLayoutId(),
            stride,
            attrs.ToArray());
    }

    private static void CollectAttributes(Type type, int baseOffset, List<WasmVertexAttribute> attrs)
    {
        foreach (FieldInfo field in type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
        {
            int fieldOffset = baseOffset + Marshal.OffsetOf(type, field.Name).ToInt32();

            if (typeof(IVertex).IsAssignableFrom(field.FieldType))
            {
                CollectAttributes(field.FieldType, fieldOffset, attrs);
            }
            else if (field.GetCustomAttribute<VertexMemberAttribute>(inherit: true) is { } attr)
            {
                attrs.Add(new WasmVertexAttribute(
                    attrs.Count,
                    attr.Count,
                    (int)attr.Type,
                    attr.Normalized,
                    fieldOffset));
            }
        }
    }
}
