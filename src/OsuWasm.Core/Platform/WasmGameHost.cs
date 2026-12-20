using System.Reflection;
using osu.Framework;
using osu.Framework.Configuration;
using osu.Framework.Graphics.Textures;
using osu.Framework.Graphics.Video;
using osu.Framework.Input;
using osu.Framework.Input.Handlers;
using osu.Framework.IO.Stores;
using osu.Framework.Logging;
using osu.Framework.Platform;
using osu.Framework.Threading;
using OsuWasm.Core.Audio;
using OsuWasm.Core.Graphics;
using OsuWasm.Core.Graphics.Video;
using OsuWasm.Core.Graphics.WebGL;
using OsuWasm.Core.Graphics.WebGPU;
using OsuWasm.Core.Interop;

namespace OsuWasm.Core.Platform;

/// <summary>
/// Browser-wasm GameHost running osu.Framework (MultiThreaded with dedicated input loop or SingleThread fallback) driven by requestAnimationFrame.
/// </summary>
public sealed class WasmGameHost : GameHost
{
    private readonly int initialWidth;
    private readonly int initialHeight;
    private readonly float initialScale;
    private readonly string preferredRenderer;
    private readonly WasmTextInputSource textInputSource = new();
    private readonly WasmClipboard clipboard = new();
    private WasmWindow? wasmWindow;
    private WasmGpuRendererBase? wasmRenderer;
    private WasmThreadRunner? wasmThreadRunner;

    public WasmInputHandler InputHandler { get; } = new();
    public WasmTextInputSource TextInput => textInputSource;
    public WasmClipboard WasmClipboard => clipboard;

    public override bool CanExit => false;
    public override bool OnScreenKeyboardOverlapsGameWindow => false;
    public override IEnumerable<string> UserStoragePaths => ["/wasm-storage"];

    public WasmGameHost(string gameName, int initialWidth = 1280, int initialHeight = 720, float initialScale = 1f, string preferredRenderer = "webgl2")
        : base(gameName)
    {
        this.initialWidth = Math.Max(320, initialWidth);
        this.initialHeight = Math.Max(240, initialHeight);
        this.initialScale = Math.Max(0.5f, initialScale);
        this.preferredRenderer = string.IsNullOrWhiteSpace(preferredRenderer) ? "webgl2" : preferredRenderer.Trim().ToLowerInvariant();
    }

    protected override void SetupConfig(IDictionary<FrameworkSetting, object> defaultOverrides)
    {
        defaultOverrides[FrameworkSetting.ExecutionMode] = WasmMainThread.SupportsRealThreads
            ? ExecutionMode.MultiThreaded
            : ExecutionMode.SingleThread;
        defaultOverrides[FrameworkSetting.FrameSync] = FrameSync.Unlimited;
        defaultOverrides[FrameworkSetting.WindowMode] = WindowMode.Windowed;
        base.SetupConfig(defaultOverrides);

        if (!WasmMainThread.SupportsRealThreads
            && Config?.Get<ExecutionMode>(FrameworkSetting.ExecutionMode) == ExecutionMode.MultiThreaded)
        {
            Config.SetValue(FrameworkSetting.ExecutionMode, ExecutionMode.SingleThread);
        }
    }

    protected override ThreadRunner CreateThreadRunner(InputThread mainThread)
        => wasmThreadRunner = new WasmThreadRunner(mainThread);

    protected override IWindow CreateWindow(GraphicsSurfaceType preferredSurface)
    {
        wasmWindow = new WasmWindow(initialWidth, initialHeight, initialScale);
        wasmWindow.Started += () => wasmThreadRunner?.StartDedicatedInputLoop(() => wasmWindow?.TriggerUpdate());
        wasmWindow.Exited += () => wasmThreadRunner?.StopDedicatedInputLoop();
        return wasmWindow;
    }


    protected override void ChooseAndSetupRenderer()
    {
        RendererType resolved;
        if (preferredRenderer == "webgpu")
        {
            wasmRenderer = new WasmWebGPURenderer();
            SetupRendererAndWindow(wasmRenderer, GraphicsSurfaceType.Vulkan);
            resolved = RendererType.Vulkan;
        }
        else
        {
            wasmRenderer = new WasmWebGL2Renderer();
            SetupRendererAndWindow(wasmRenderer, GraphicsSurfaceType.OpenGL);
            resolved = RendererType.OpenGL;
        }

        typeof(GameHost)
            .GetProperty(nameof(ResolvedRenderer), BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            ?.SetValue(this, resolved);

        if (resolved == RendererType.OpenGL
            && !WasmRendererSettingsShim.IsWebGPUSupported
            && Config?.Get<RendererType>(FrameworkSetting.Renderer) == RendererType.Vulkan)
        {
            Config.SetValue(FrameworkSetting.Renderer, RendererType.Automatic);
            Logger.Log("WebGPU requested in configuration but unavailable; reset FrameworkSetting.Renderer to Automatic.", LoggingTarget.Runtime, LogLevel.Important);
        }
    }

    public override Storage GetStorage(string path) => new WasmStorage(path, this);

    protected override Clipboard CreateClipboard() => clipboard;

    protected override TextInputSource CreateTextInput() => textInputSource;

    public override IResourceStore<TextureUpload> CreateTextureLoaderStore(IResourceStore<byte[]> underlyingStore)
        => new WasmTextureLoaderStore(underlyingStore);

    public override VideoDecoder CreateVideoDecoder(Stream stream)
        => new WasmHtmlVideoDecoder(Renderer, stream);

    protected override IEnumerable<InputHandler> CreateAvailableInputHandlers()
        => [InputHandler];

    public override bool OpenFileExternally(string filename) => false;
    public override bool PresentFileExternally(string filename) => false;

    public override void OpenUrlExternally(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return;

        string trimmed = url.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeMailto))
        {
            Logger.Log($"Rejected external URL with unsupported or invalid format: \"{url}\"", LoggingTarget.Runtime, LogLevel.Important);
            return;
        }

        WasmMainThread.Post(() => FeatureBridge.OpenUrl(trimmed));
    }

    public void TickFromBrowser()
    {
        WasmMainThread.DrainPending();
        ManagedBassProxy.SyncFromMainThread();
        WasmHtmlVideoDecoder.SyncAllFromMainThread();
        textInputSource.FlushPending();
        if (wasmThreadRunner == null || !wasmThreadRunner.RunUpdateAndDrawFromBrowser())
            wasmWindow?.TriggerUpdate();
        WasmMainThread.DrainPending();
    }

    public void ResizeFromBrowser(int width, int height, float scale = 1f)
    {
        wasmWindow?.Resize(width, height, scale);
        wasmRenderer?.EnqueueResize(Math.Max(320, width), Math.Max(240, height));
    }

    public void FlushConfigsAndPersistence()
    {
        try { Config?.Save(); } catch { }
        WasmPersistence.FlushNow();
    }

    public void RequestBrowserReload(bool clearRendererQueryParam = true)
    {
        FlushConfigsAndPersistence();
        WasmMainThread.Post(() => FeatureBridge.ReloadApp(clearRendererQueryParam));
    }

    protected override void Dispose(bool disposing)
    {
        wasmThreadRunner?.StopDedicatedInputLoop();
        base.Dispose(disposing);
    }
}
