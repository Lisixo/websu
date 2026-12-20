using System.Collections.Immutable;
using System.Drawing;
using osu.Framework.Bindables;
using osu.Framework.Configuration;
using osu.Framework.Graphics;
using osu.Framework.Platform;
using RectangleF = osu.Framework.Graphics.Primitives.RectangleF;

namespace OsuWasm.Core.Platform;

/// <summary>
/// Browser canvas window implementing IWindow and IOpenGLGraphicsSurface with a non-blocking rAF loop.
/// </summary>
public sealed class WasmWindow : IWindow, IGraphicsSurface, IOpenGLGraphicsSurface
{
    private readonly Bindable<bool> cursorInWindow = new(true);
    private readonly Bindable<bool> isActive = new(true);
    private readonly BindableSafeArea safeAreaPadding = new();
    private readonly Bindable<MarginPadding> borderSize = new();
    private readonly Bindable<WindowMode> windowMode = new(osu.Framework.Configuration.WindowMode.Windowed);
    private readonly Bindable<Display> currentDisplayBindable = new();
    private readonly Bindable<DisplayMode> currentDisplayMode = new();

    private Size clientSize;
    private Size logicalSize;
    private float scale;
    private Display primaryDisplay;
    private ImmutableArray<Display> displays;
    private WindowState windowState = WindowState.Normal;
    private string title = "websu";

    public WasmWindow(int width, int height, float scale = 1f)
    {
        this.scale = Math.Max(0.5f, scale);
        clientSize = new Size(Math.Max(320, width), Math.Max(240, height));
        logicalSize = new Size(Math.Max(160, (int)Math.Round(clientSize.Width / this.scale)), Math.Max(120, (int)Math.Round(clientSize.Height / this.scale)));
        var mode = new DisplayMode("RGBA8", clientSize, 32, 60f, 0);
        primaryDisplay = new Display(0, "Browser Canvas", new Rectangle(Point.Empty, clientSize), new Rectangle(Point.Empty, clientSize), [mode]);
        displays = [primaryDisplay];
        currentDisplayBindable.Value = primaryDisplay;
        currentDisplayMode.Value = mode;
    }

    public IGraphicsSurface GraphicsSurface => this;

    // IGraphicsSurface
    public IntPtr WindowHandle => new(1);
    public GraphicsSurfaceType Type => GraphicsSurfaceType.OpenGL;
    public void Initialise() { }
    public Size GetDrawableSize() => clientSize;

    // IOpenGLGraphicsSurface
    public bool VerticalSync { get; set; } = true;
    public IntPtr WindowContext => new(1);
    public IntPtr CurrentContext => new(1);
    public int? BackbufferFramebuffer => 0;
    public void SwapBuffers() { }
    public void CreateContext() { }
    public void MakeCurrent(IntPtr context) { }
    public void ClearCurrent() { }
    public void DeleteContext(IntPtr context) { }
    public IntPtr GetProcAddress(string symbol) => IntPtr.Zero;

    public void SetupWindow(FrameworkConfigManager config)
    {
    }

    public void Create()
    {
    }

    public void Run()
    {
        // Intentionally non-blocking: browser requestAnimationFrame drives Update/Draw,
        // while Started can launch the dedicated 1000Hz input loop.
        Started?.Invoke();
    }

    public void TriggerUpdate()
    {
        Update?.Invoke();
    }

    public void Resize(int width, int height, float newScale = 1f)
    {
        int w = Math.Max(320, width);
        int h = Math.Max(240, height);
        float s = Math.Max(0.5f, newScale);
        if (clientSize.Width == w && clientSize.Height == h && Math.Abs(scale - s) < 0.001f)
            return;

        scale = s;
        clientSize = new Size(w, h);
        logicalSize = new Size(Math.Max(160, (int)Math.Round(w / s)), Math.Max(120, (int)Math.Round(h / s)));
        var mode = new DisplayMode("RGBA8", clientSize, 32, 60f, 0);
        primaryDisplay = new Display(0, "Browser Canvas", new Rectangle(Point.Empty, clientSize), new Rectangle(Point.Empty, clientSize), [mode]);
        displays = [primaryDisplay];
        currentDisplayBindable.Value = primaryDisplay;
        currentDisplayMode.Value = mode;
        Resized?.Invoke();
    }

    public void OnDraw() { }

    public void Close()
    {
        Exited?.Invoke();
    }

    public void CycleMode() { }
    public void Raise() { }
    public void Hide() { }
    public void Show() { }
    public void Flash(bool flashUntilFocused = false) { }
    public void CancelFlash() { }
    public void EnableScreenSuspension() { }
    public void DisableScreenSuspension() { }
    public void SetIconFromStream(Stream imageStream) { }
    public Point PointToClient(Point point) => point;
    public Point PointToScreen(Point point) => point;

    public event Action? Started;
    public event Action? Update;
    public event Action? ExitRequested;
    public event Action? Exited;
    public event Action? Suspended;
    public event Action? Resumed;
    public event Action? LowOnMemory;
    public event Action? Resized;
    public event Action? KeymapChanged;
    public event Action<string>? DragDrop;
    public event Action<WindowState>? WindowStateChanged;
    public event Action<IEnumerable<Display>>? DisplaysChanged;

    public IBindable<bool> CursorInWindow => cursorInWindow;
    public CursorState CursorState { get; set; }
    public RectangleF? CursorConfineRect { get; set; }

    public WindowState WindowState
    {
        get => windowState;
        set
        {
            if (windowState == value) return;
            windowState = value;
            WindowStateChanged?.Invoke(value);
        }
    }

    public WindowMode DefaultWindowMode => osu.Framework.Configuration.WindowMode.Windowed;
    public IBindable<bool> IsActive => isActive;
    public BindableSafeArea SafeAreaPadding => safeAreaPadding;
    public IBindable<MarginPadding> BorderSize => borderSize;
    public IEnumerable<WindowMode> SupportedWindowModes => [osu.Framework.Configuration.WindowMode.Windowed];
    public Bindable<WindowMode> WindowMode => windowMode;
    public ImmutableArray<Display> Displays => displays;
    public Display PrimaryDisplay => primaryDisplay;
    public Bindable<Display> CurrentDisplayBindable => currentDisplayBindable;
    public IBindable<DisplayMode> CurrentDisplayMode => currentDisplayMode;

    public bool Focused => isActive.Value;
    public Size ClientSize => clientSize;
    public Point Position => Point.Empty;
    public bool PositionAccurate => true;
    public Size Size => logicalSize;
    public float Scale => scale;
    public Size MinSize { get; set; } = new Size(320, 240);
    public Size MaxSize { get; set; } = new Size(8192, 8192);
    public bool Resizable { get; set; } = true;

    public string Title
    {
        get => title;
        set => title = value;
    }

    public void Dispose()
    {
        _ = ExitRequested;
        _ = Suspended;
        _ = Resumed;
        _ = LowOnMemory;
        _ = KeymapChanged;
        _ = DragDrop;
        _ = DisplaysChanged;
    }
}
