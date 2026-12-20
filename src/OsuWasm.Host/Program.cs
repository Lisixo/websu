using System.Runtime.Versioning;

[assembly: SupportedOSPlatform("browser")]

namespace OsuWasm.Host;

internal static class Program
{
    private static int Main()
    {
        Console.WriteLine("[OsuWasm.Host] .NET 10 browser-wasm host ready.");
        return 0;
    }
}
