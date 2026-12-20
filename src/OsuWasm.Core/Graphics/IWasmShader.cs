using osu.Framework.Graphics.Shaders;

namespace OsuWasm.Core.Graphics;

internal interface IWasmShader : IShader
{
    int ShaderId { get; }
    void EnsureCreated();
}
