using osu.Framework.Graphics;
using osu.Framework.Graphics.Sprites;
using osu.Game.Overlays.Toolbar;
using OsuWasm.Core.Platform;

namespace OsuWasm.Core.Screens;

/// <summary>
/// Toolbar button placed to the left of <see cref="ToolbarNewsButton"/> that toggles
/// browser fullscreen with exclusive cursor (Pointer Lock) for lowest input latency.
/// </summary>
public partial class ToolbarFullscreenButton : ToolbarButton
{
    protected override Anchor TooltipAnchor => Anchor.TopRight;

    public ToolbarFullscreenButton()
    {
        Action = WasmFullscreenState.Toggle;
        updateVisuals(WasmFullscreenState.IsFullscreen);
    }

    protected override void LoadComplete()
    {
        base.LoadComplete();
        WasmFullscreenState.FullscreenChanged += onFullscreenChanged;
        updateVisuals(WasmFullscreenState.IsFullscreen);
    }

    private void onFullscreenChanged(bool isFullscreen)
        => Schedule(() => updateVisuals(isFullscreen));

    private void updateVisuals(bool fullscreen)
    {
        SetIcon(fullscreen ? FontAwesome.Solid.Compress : FontAwesome.Solid.Expand);
        TooltipMain = fullscreen ? "Exit fullscreen" : "Fullscreen";
        TooltipSub = fullscreen ? "Return to windowed mode" : "Enter fullscreen with exclusive cursor";
    }

    protected override void Dispose(bool isDisposing)
    {
        WasmFullscreenState.FullscreenChanged -= onFullscreenChanged;
        base.Dispose(isDisposing);
    }
}
