using OsuWasm.Core.Interop;

namespace OsuWasm.Core.Platform;

/// <summary>
/// Tracks browser fullscreen state and dispatches fullscreen + exclusive cursor toggles to JS.
/// </summary>
public static class WasmFullscreenState
{
    public static bool IsFullscreen { get; private set; }

    public static event Action<bool>? FullscreenChanged;

    public static void NotifyFromBrowser(bool isFullscreen)
    {
        if (IsFullscreen == isFullscreen)
            return;

        IsFullscreen = isFullscreen;
        FullscreenChanged?.Invoke(isFullscreen);
    }

    public static void Toggle()
    {
        if (!OperatingSystem.IsBrowser())
            return;

        WasmMainThread.Post(() => FeatureBridge.ToggleFullscreen());
    }
}
