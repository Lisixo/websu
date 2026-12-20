using System.Diagnostics;
using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;
using System.Text.Json;
using osu.Framework.Configuration;
using osu.Framework.Logging;
using osu.Game.Database;
using OsuWasm.Core.Platform;
using Realms;

namespace OsuWasm.Host;

[SupportedOSPlatform("browser")]
public static partial class HostBridge
{
    private const string game_name = "OsuWasmGame";

    private static WasmGameHost? host;
    private static OsuWasmGame? activeOsuGame;
    private static bool tickErrorLogged;
    private static readonly object importLock = new();
    private static readonly List<(string Filename, byte[] Data)> stagedImports = [];
    private static readonly HashSet<string> supportedImportExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".osz", ".olz", ".osk", ".osr"
    };

    [JSExport]
    public static Task<string> ResolveStartupRendererAsync(string? urlRenderer, bool webGpuSupported)
    {
        WasmRendererSettingsShim.IsWebGPUSupported = webGpuSupported;
        WasmPersistence.HydrateToMemfs();

        string? urlPref = urlRenderer?.Trim().ToLowerInvariant();
        if (urlPref == "webgl2")
            return Task.FromResult("webgl2");
        if (urlPref == "webgpu")
            return Task.FromResult(webGpuSupported ? "webgpu" : "webgl2");

        RendererType? saved = WasmRendererSettingsShim.TryReadSavedRenderer("/wasm-storage", game_name);
        string resolved = saved switch
        {
            RendererType.OpenGL or RendererType.Deferred_OpenGL => "webgl2",
            RendererType.Vulkan or RendererType.Deferred_Vulkan => webGpuSupported ? "webgpu" : "webgl2",
            _ => webGpuSupported ? "webgpu" : "webgl2",
        };

        return Task.FromResult(resolved);
    }

    [JSExport]
    public static async Task<string> StartGameAsync(int physWidth, int physHeight, float scale, bool multithreaded, string? renderer)
    {
        try
        {
            if (host != null)
                return "already_running";

            WasmMainThread.Initialize(multithreaded);
            Console.WriteLine($"[OsuWasm.Host] Multithreading: {(multithreaded ? "ENABLED (SharedArrayBuffer + Web Workers)" : "DISABLED (single-thread fallback)")}");

            Logger.NewEntry += entry =>
            {
                if (entry.Level >= LogLevel.Error || entry.Exception != null)
                    Console.Error.WriteLine($"[osu.Framework:{entry.Target}] {entry.Message} {entry.Exception}");
                else if (entry.Level >= LogLevel.Important)
                    Console.WriteLine($"[osu.Framework WARN:{entry.Target}] {entry.Message}");
            };

            RealmPersistenceHooks.OnDatabaseWritten = WasmPersistence.NotifyFileWritten;
            RealmPersistenceHooks.OnDatabaseDeleted = WasmPersistence.NotifyFileDeleted;
            WasmPersistence.HydrateToMemfs();

            await WasmLocalisation.EnsureStartupLocaleLoadedAsync("/wasm-storage", game_name);

            // Eagerly load all official ruleset assemblies so RulesetStore.loadFromAppDomain() finds them.
            _ = typeof(osu.Game.Rulesets.Osu.OsuRuleset).Assembly;
            _ = typeof(osu.Game.Rulesets.Taiko.TaikoRuleset).Assembly;
            _ = typeof(osu.Game.Rulesets.Catch.CatchRuleset).Assembly;
            _ = typeof(osu.Game.Rulesets.Mania.ManiaRuleset).Assembly;

            string normalizedRenderer = string.Equals(renderer?.Trim(), "webgpu", StringComparison.OrdinalIgnoreCase)
                ? "webgpu"
                : "webgl2";
            var sw = Stopwatch.StartNew();
            Console.WriteLine($"[OsuWasm.Host] StartGame(renderer={normalizedRenderer}, {physWidth}x{physHeight} @ {scale:F2}x)...");
            host = new WasmGameHost(game_name, physWidth, physHeight, scale, normalizedRenderer);
            Console.WriteLine($"[OsuWasm.Host] WasmGameHost created in {sw.ElapsedMilliseconds} ms.");

            activeOsuGame = new OsuWasmGame();
            host.Run(activeOsuGame);

            Console.WriteLine($"[OsuWasm.Host] host.Run({game_name}) completed in {sw.ElapsedMilliseconds} ms.");
            return "ok";
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[OsuWasm.Host] StartGame failed: {ex}");
            return $"error: {ex.Message}";
        }
    }

    [JSExport]
    public static Task<bool> TickFrameAsync()
    {
        if (host == null)
            return Task.FromResult(false);

        try
        {
            host.TickFromBrowser();
        }
        catch (Exception ex)
        {
            if (!tickErrorLogged)
            {
                tickErrorLogged = true;
                Console.Error.WriteLine($"[OsuWasm.Host] TickFrame error: {ex}");
            }
        }

        return Task.FromResult(host.TextInput.IsActive);
    }

    [JSExport]
    public static Task ResizeAsync(int physWidth, int physHeight, float scale)
    {
        host?.ResizeFromBrowser(physWidth, physHeight, scale);
        return Task.CompletedTask;
    }

    [JSExport]
    public static Task OnPointerMoveAsync(float physX, float physY)
    {
        host?.InputHandler.EnqueuePointerMove(physX, physY);
        return Task.CompletedTask;
    }

    [JSExport]
    public static Task OnMouseButtonAsync(int button, bool down)
    {
        host?.InputHandler.EnqueueMouseButton(button, down);
        return Task.CompletedTask;
    }

    [JSExport]
    public static Task OnWheelAsync(float deltaX, float deltaY, bool isPrecise)
    {
        host?.InputHandler.EnqueueScroll(deltaX, deltaY, isPrecise);
        return Task.CompletedTask;
    }

    [JSExport]
    public static Task OnKeyEventAsync(string code, string key, bool down, bool ctrl, bool alt, bool shift, bool meta)
    {
        host?.InputHandler.EnqueueKey(code, key, down, ctrl, alt, shift, meta);
        return Task.CompletedTask;
    }

    [JSExport]
    public static Task SyncModifiersAsync(bool ctrl, bool alt, bool shift, bool meta)
    {
        host?.InputHandler.SyncModifiers(ctrl, alt, shift, meta);
        return Task.CompletedTask;
    }

    [JSExport]
    public static Task ReleaseAllKeysAsync()
    {
        host?.InputHandler.ReleaseAllKeys();
        return Task.CompletedTask;
    }

    [JSExport]
    public static Task OnTextInputAsync(string text)
    {
        host?.TextInput.EnqueueTextInput(text);
        return Task.CompletedTask;
    }

    [JSExport]
    public static Task OnPasteAsync(string text)
    {
        if (host == null || string.IsNullOrEmpty(text))
            return Task.CompletedTask;

        host.WasmClipboard.SyncTextFromBrowser(text);
        host.TextInput.EnqueueTextInput(text);
        return Task.CompletedTask;
    }

    [JSExport]
    public static Task<int> StageImportFileAsync(string filename, byte[] data)
    {
        if (activeOsuGame == null || string.IsNullOrWhiteSpace(filename) || data == null || data.Length == 0)
            return Task.FromResult(-1);

        string cleanName = Path.GetFileName(filename);
        string ext = Path.GetExtension(cleanName);
        if (!supportedImportExtensions.Contains(ext))
            return Task.FromResult(-1);

        lock (importLock)
        {
            stagedImports.Add((cleanName, data));
            return Task.FromResult(stagedImports.Count);
        }
    }

    [JSExport]
    public static async Task<string> CommitStagedImportsAsync()
    {
        if (activeOsuGame == null)
        {
            lock (importLock)
                stagedImports.Clear();
            return JsonSerializer.Serialize(new { ok = false, error = "Game is not active." });
        }

        (string Filename, byte[] Data)[] batch;
        lock (importLock)
        {
            if (stagedImports.Count == 0)
                return JsonSerializer.Serialize(new { ok = false, error = "No valid .osz/.olz/.osk/.osr files were staged." });

            batch = stagedImports.ToArray();
            stagedImports.Clear();
        }

        string[] filenames = batch.Select(x => x.Filename).ToArray();
        Console.WriteLine($"[OsuWasm.Host] Importing {batch.Length} file(s): {string.Join(", ", filenames)}");

        try
        {
            var tasks = batch
                .Select(item => new ImportTask(new MemoryStream(item.Data, writable: false), item.Filename))
                .ToArray();

            await activeOsuGame.Import(tasks);

            return JsonSerializer.Serialize(new { ok = true, count = filenames.Length, files = filenames });
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[OsuWasm.Host] Import failed: {ex}");
            return JsonSerializer.Serialize(new { ok = false, error = ex.Message });
        }
    }

    [JSExport]
    public static Task FlushPersistenceAsync()
    {
        activeOsuGame?.FlushLocalConfig();
        host?.FlushConfigsAndPersistence();
        return Task.CompletedTask;
    }

    [JSExport]
    public static Task OnFullscreenChangedAsync(bool isFullscreen)
    {
        WasmFullscreenState.NotifyFromBrowser(isFullscreen);
        return Task.CompletedTask;
    }
}
