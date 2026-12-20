using System.Collections;
using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Resources;
using System.Runtime.Loader;
using osu.Framework.Bindables;
using osu.Framework.Configuration;
using osu.Framework.Localisation;
using osu.Framework.Threading;
using OsuWasm.Core.Interop;

namespace OsuWasm.Core.Platform;

/// <summary>
/// Loads .NET WASM satellite resource assemblies on demand and refreshes osu.Framework
/// localisation bindings once a newly selected culture's resources are available.
/// </summary>
public static class WasmLocalisation
{
    private static readonly ConcurrentDictionary<string, byte> loadedCultures = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, byte> loadedAssetUrls = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, Task<int>> inFlightAssetLoads = new(StringComparer.OrdinalIgnoreCase);

    static WasmLocalisation()
    {
        // English uses code-first fallbacks in osu.Game's ResourceManagerLocalisationStore.
        loadedCultures.TryAdd("en", 0);
    }

    public static bool IsEnglishOrLoaded(CultureInfo? culture)
    {
        if (culture == null || string.IsNullOrEmpty(culture.Name))
            return true;

        if (isEnglishCulture(culture))
            return true;

        return loadedCultures.ContainsKey(culture.Name);
    }

    public static string GetCultureChainCsv(CultureInfo culture)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var parts = new List<string>();

        for (CultureInfo? current = culture; current != null && !string.IsNullOrEmpty(current.Name); current = current.Parent)
        {
            if (seen.Add(current.Name))
                parts.Add(current.Name);
        }

        return string.Join(',', parts);
    }

    public static Task<int> EnsureCultureLoadedAsync(string? cultureCode)
    {
        if (string.IsNullOrWhiteSpace(cultureCode))
            return Task.FromResult(0);

        try
        {
            var culture = CultureInfo.GetCultureInfo(cultureCode.Trim());
            return EnsureCultureLoadedAsync(culture);
        }
        catch (CultureNotFoundException)
        {
            return Task.FromResult(0);
        }
    }

    public static async Task<int> EnsureCultureLoadedAsync(CultureInfo? culture)
    {
        if (!OperatingSystem.IsBrowser() || culture == null || string.IsNullOrEmpty(culture.Name))
            return 0;

        if (IsEnglishOrLoaded(culture))
            return 0;

        string csv = GetCultureChainCsv(culture);
        if (string.IsNullOrEmpty(csv))
        {
            loadedCultures.TryAdd(culture.Name, 0);
            return 0;
        }

        string urlsText = WasmMainThread.Invoke(() => FeatureBridge.GetSatelliteAssetUrls(csv));
        if (string.IsNullOrWhiteSpace(urlsText))
        {
            loadedCultures.TryAdd(culture.Name, 0);
            return 0;
        }

        string[] urls = urlsText
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (urls.Length == 0)
        {
            loadedCultures.TryAdd(culture.Name, 0);
            return 0;
        }

        int[] results = await Task.WhenAll(urls.Select(ensureAssetLoadedAsync));
        if (results.Any(r => r < 0))
            return -1;

        loadedCultures.TryAdd(culture.Name, 0);
        return results.Any(r => r > 0) ? 1 : 0;
    }

    public static string? TryReadSavedLocale(string storageRoot, string gameName)
    {
        try
        {
            string iniPath = Path.Combine(storageRoot, gameName, "framework.ini");
            if (!File.Exists(iniPath))
                return null;

            foreach (string line in File.ReadLines(iniPath))
            {
                int eqIdx = line.IndexOf('=');
                if (eqIdx <= 0)
                    continue;

                string key = line.Substring(0, eqIdx).Trim();
                if (!key.Equals("Locale", StringComparison.OrdinalIgnoreCase))
                    continue;

                string value = line.Substring(eqIdx + 1).Trim();
                return string.IsNullOrEmpty(value) ? null : value;
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[OsuWasm.Localisation] Failed reading framework.ini: {ex.Message}");
        }

        return null;
    }

    public static async Task EnsureStartupLocaleLoadedAsync(string storageRoot, string gameName)
    {
        string? initialLocale = TryReadSavedLocale(storageRoot, gameName);
        if (string.IsNullOrWhiteSpace(initialLocale))
            initialLocale = CultureInfo.CurrentUICulture.Name;

        if (!string.IsNullOrWhiteSpace(initialLocale))
            await EnsureCultureLoadedAsync(initialLocale);
    }

    public static void ClearStoreCaches(ILocalisationStore store)
    {
        Type storeType = store.GetType();

        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        if (storeType.GetField("lookupCache", flags)?.GetValue(store) is IDictionary lookupCache)
        {
            lock (lookupCache)
                lookupCache.Clear();
        }

        if (storeType.GetField("resourceManagers", flags)?.GetValue(store) is IDictionary resourceManagers)
        {
            lock (resourceManagers)
            {
                foreach (object? value in resourceManagers.Values)
                {
                    if (value is ResourceManager manager)
                        manager.ReleaseAllResources();
                }

                resourceManagers.Clear();
            }
        }
    }

    public static IDisposable Attach(
        LocalisationManager localisation,
        FrameworkConfigManager frameworkConfig,
        Scheduler scheduler)
    {
        ArgumentNullException.ThrowIfNull(localisation);
        ArgumentNullException.ThrowIfNull(frameworkConfig);
        ArgumentNullException.ThrowIfNull(scheduler);

        return new WasmLocalisationSubscription(localisation, frameworkConfig, scheduler);
    }

    private static bool isEnglishCulture(CultureInfo culture)
    {
        return culture.Name.Equals("en", StringComparison.OrdinalIgnoreCase)
               || culture.Name.StartsWith("en-", StringComparison.OrdinalIgnoreCase);
    }

    private static Task<int> ensureAssetLoadedAsync(string url)
    {
        if (loadedAssetUrls.ContainsKey(url))
            return Task.FromResult(0);

        return inFlightAssetLoads.GetOrAdd(url, loadSingleAssetAsync);
    }

    private static async Task<int> loadSingleAssetAsync(string url)
    {
        try
        {
            int byteLength = await fetchAssetOnMainThreadAsync(url);
            if (byteLength <= 0)
                return -1;

            byte[] bytes = new byte[byteLength];
            int copied = WasmMainThread.IsMainThread
                ? FeatureBridge.TakeFetchedAssetBytes(url, bytes)
                : WasmMainThread.Invoke(() => FeatureBridge.TakeFetchedAssetBytes(url, bytes));
            if (copied <= 0)
                return -1;

            using var ms = new MemoryStream(bytes, 0, Math.Min(copied, bytes.Length), writable: false);
            AssemblyLoadContext.Default.LoadFromStream(ms);
            loadedAssetUrls.TryAdd(url, 0);
            Console.WriteLine($"[OsuWasm.Localisation] Loaded satellite assembly: {url} ({copied} B)");
            return 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[OsuWasm.Localisation] Failed to load satellite assembly \"{url}\": {ex.Message}");
            return -1;
        }
        finally
        {
            inFlightAssetLoads.TryRemove(url, out _);
        }
    }

    private static Task<int> fetchAssetOnMainThreadAsync(string url)
    {
        if (WasmMainThread.IsMainThread)
            return FeatureBridge.FetchAssetBytesAsync(url);

        var tcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        WasmMainThread.Post(() =>
        {
            try
            {
                FeatureBridge.FetchAssetBytesAsync(url).ContinueWith(t =>
                {
                    if (t.IsFaulted)
                        tcs.TrySetException(t.Exception!.InnerExceptions);
                    else if (t.IsCanceled)
                        tcs.TrySetCanceled();
                    else
                        tcs.TrySetResult(t.Result);
                }, TaskScheduler.Default);
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });

        return tcs.Task;
    }

    private sealed class WasmLocalisationSubscription : IDisposable
    {
        private readonly LocalisationManager localisation;
        private readonly Scheduler scheduler;
        private readonly IBindable<LocalisationParameters> currentParameters;
        private readonly Bindable<string> frameworkLocale;
        private int disposed;

        public WasmLocalisationSubscription(
            LocalisationManager localisation,
            FrameworkConfigManager frameworkConfig,
            Scheduler scheduler)
        {
            this.localisation = localisation;
            this.scheduler = scheduler;
            currentParameters = localisation.CurrentParameters.GetBoundCopy();
            frameworkLocale = frameworkConfig.GetBindable<string>(FrameworkSetting.Locale);

            currentParameters.BindValueChanged(onParametersChanged, true);
        }

        private void onParametersChanged(ValueChangedEvent<LocalisationParameters> e)
        {
            if (Volatile.Read(ref disposed) != 0)
                return;

            ILocalisationStore? store = e.NewValue.Store;
            if (store == null || IsEnglishOrLoaded(store.EffectiveCulture))
                return;

            _ = loadAndRefreshAsync(store);
        }

        private async Task loadAndRefreshAsync(ILocalisationStore store)
        {
            try
            {
                int status = await EnsureCultureLoadedAsync(store.EffectiveCulture).ConfigureAwait(false);
                if (status > 0 && Volatile.Read(ref disposed) == 0)
                {
                    ClearStoreCaches(store);
                    scheduler.Add(() =>
                    {
                        if (Volatile.Read(ref disposed) == 0 && ReferenceEquals(localisation.CurrentParameters.Value.Store, store))
                            frameworkLocale.TriggerChange();
                    });
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[OsuWasm.Localisation] Failed to load culture \"{store.EffectiveCulture.Name}\": {ex}");
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
                return;

            currentParameters.UnbindAll();
            frameworkLocale.UnbindAll();
        }
    }
}
