using System.Buffers.Binary;
using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;

namespace OsuWasm.Core.Interop;

public enum WasmRenderBackend
{
    WebGL2 = 0,
    WebGPU = 1,
}

internal enum WasmImageMime : byte
{
    Unknown = 0,
    Png = 1,
    Jpeg = 2,
    WebP = 3,
}

internal readonly record struct WasmRenderCapabilities(
    int MaxTextureSize,
    bool SupportsImageBitmap,
    WasmRenderBackend ActiveBackend);

internal static partial class RenderBridge
{
    private const string JSPATH = "bridge/render/interop.js";

    public static bool SupportsImageBitmap { get; private set; } = OperatingSystem.IsBrowser();

    [SupportedOSPlatform("browser")]
    private static partial class Imports
    {
        [JSImport("initRenderer", JSPATH)]
        internal static partial void InitRenderer(int backendKind, int width, int height);

        [JSImport("executeRenderCommands", JSPATH)]
        internal static partial void ExecuteRenderCommands([JSMarshalAs<JSType.MemoryView>] Span<byte> commandBytes);

        [JSImport("queryCapabilities", JSPATH)]
        internal static partial void QueryCapabilities([JSMarshalAs<JSType.MemoryView>] Span<byte> outCapsBytes);
    }

    public static void InitRenderer(WasmRenderBackend backend, int width, int height)
    {
        if (OperatingSystem.IsBrowser())
            Imports.InitRenderer((int)backend, width, height);
    }

    public static void ExecuteRenderCommands(Span<byte> commandBytes)
    {
        if (OperatingSystem.IsBrowser() && commandBytes.Length > 0)
            Imports.ExecuteRenderCommands(commandBytes);
    }

    public static WasmRenderCapabilities QueryCapabilities()
    {
        if (!OperatingSystem.IsBrowser())
        {
            SupportsImageBitmap = false;
            return new WasmRenderCapabilities(4096, false, WasmRenderBackend.WebGL2);
        }

        Span<byte> buf = stackalloc byte[16];
        Imports.QueryCapabilities(buf);

        int rawMaxTex = BinaryPrimitives.ReadInt32LittleEndian(buf[0..4]);
        int maxTex = rawMaxTex > 0 ? rawMaxTex : 4096;
        bool supportsImageBitmap = BinaryPrimitives.ReadInt32LittleEndian(buf[4..8]) != 0;
        var backend = BinaryPrimitives.ReadInt32LittleEndian(buf[8..12]) == (int)WasmRenderBackend.WebGPU
            ? WasmRenderBackend.WebGPU
            : WasmRenderBackend.WebGL2;

        SupportsImageBitmap = supportsImageBitmap;
        return new WasmRenderCapabilities(maxTex, supportsImageBitmap, backend);
    }
}
