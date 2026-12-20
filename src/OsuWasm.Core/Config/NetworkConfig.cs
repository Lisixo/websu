#if ENABLE_DANGEROUS_FEATURES
using System.Net;
using System.Text.Json;
using osu.Framework.Logging;
#endif
using osu.Framework.Bindables;
using osu.Framework.Platform;
using osu.Game.Online;

namespace OsuWasm.Core.Config;

/// <summary>
/// Holds runtime and persisted network, proxy, and endpoint URL settings.
/// </summary>
public sealed class NetworkConfig
{
    public const string ConfigFileName = "network_proxy.json";

    public const string DefaultApiUrl = "https://osu.ppy.sh";
    public const string DefaultWebsiteUrl = "https://osu.ppy.sh";
    public const string DefaultAssetsUrl = "https://assets.ppy.sh";
    public const string DefaultSpectatorUrl = "https://spectator.osu.ppy.sh/spectator";
    public const string DefaultMultiplayerUrl = "https://spectator.osu.ppy.sh/multiplayer";
    public const string DefaultMetadataUrl = "https://spectator.osu.ppy.sh/metadata";
    public const string DefaultBeatmapSubmissionServiceUrl = "https://bss.ppy.sh";

#if ENABLE_DANGEROUS_FEATURES
    public const bool DangerousFeaturesEnabled = true;
#else
    public const bool DangerousFeaturesEnabled = false;
#endif

    public static NetworkConfig Instance { get; } = new();

#if ENABLE_DANGEROUS_FEATURES
    private readonly object syncLock = new();
    private Storage? storage;
    private bool isLoading;
#endif

    public BindableBool UnlockRequests { get; } = new(false);
    public BindableBool AllowCustomAssetsDomain { get; } = new(false);
    public BindableBool EnableProxy { get; } = new(false);
    public Bindable<string> ProxyIp { get; } = new(string.Empty);
    public Bindable<string> ProxyPort { get; } = new(string.Empty);

    public Bindable<string> APIUrl { get; } = new(DefaultApiUrl);
    public Bindable<string> WebsiteUrl { get; } = new(DefaultWebsiteUrl);
    public Bindable<string> AssetsUrl { get; } = new(DefaultAssetsUrl);
    public Bindable<string> SpectatorUrl { get; } = new(DefaultSpectatorUrl);
    public Bindable<string> MultiplayerUrl { get; } = new(DefaultMultiplayerUrl);
    public Bindable<string> MetadataUrl { get; } = new(DefaultMetadataUrl);
    public Bindable<string> BeatmapSubmissionServiceUrl { get; } = new(DefaultBeatmapSubmissionServiceUrl);

    private NetworkConfig()
    {
#if ENABLE_DANGEROUS_FEATURES
        UnlockRequests.ValueChanged += _ => Save();
        AllowCustomAssetsDomain.ValueChanged += _ => Save();
        EnableProxy.ValueChanged += _ => Save();
        ProxyIp.ValueChanged += _ => Save();
        ProxyPort.ValueChanged += _ => Save();
        APIUrl.ValueChanged += _ => Save();
        WebsiteUrl.ValueChanged += _ => Save();
        AssetsUrl.ValueChanged += _ => Save();
        SpectatorUrl.ValueChanged += _ => Save();
        MultiplayerUrl.ValueChanged += _ => Save();
        MetadataUrl.ValueChanged += _ => Save();
        BeatmapSubmissionServiceUrl.ValueChanged += _ => Save();
#endif
    }

    public static string GetApiUrl(EndpointConfiguration endpoints) =>
#if ENABLE_DANGEROUS_FEATURES
        Instance.ApplyProxyIfEnabled(normalizeOrDefault(Instance.APIUrl.Value, DefaultApiUrl));
#else
        DefaultApiUrl;
#endif

    public static string GetWebsiteUrl(EndpointConfiguration endpoints) =>
#if ENABLE_DANGEROUS_FEATURES
        Instance.ApplyProxyIfEnabled(normalizeOrDefault(Instance.WebsiteUrl.Value, DefaultWebsiteUrl));
#else
        DefaultWebsiteUrl;
#endif

    public static string GetSpectatorUrl(EndpointConfiguration endpoints) =>
#if ENABLE_DANGEROUS_FEATURES
        Instance.ApplyProxyIfEnabled(normalizeOrDefault(Instance.SpectatorUrl.Value, DefaultSpectatorUrl));
#else
        DefaultSpectatorUrl;
#endif

    public static string GetMultiplayerUrl(EndpointConfiguration endpoints) =>
#if ENABLE_DANGEROUS_FEATURES
        Instance.ApplyProxyIfEnabled(normalizeOrDefault(Instance.MultiplayerUrl.Value, DefaultMultiplayerUrl));
#else
        DefaultMultiplayerUrl;
#endif

    public static string GetMetadataUrl(EndpointConfiguration endpoints) =>
#if ENABLE_DANGEROUS_FEATURES
        Instance.ApplyProxyIfEnabled(normalizeOrDefault(Instance.MetadataUrl.Value, DefaultMetadataUrl));
#else
        DefaultMetadataUrl;
#endif

    public static string? GetBeatmapSubmissionServiceUrl(EndpointConfiguration endpoints) =>
#if ENABLE_DANGEROUS_FEATURES
        Instance.ApplyProxyIfEnabled(normalizeOrDefault(Instance.BeatmapSubmissionServiceUrl.Value, DefaultBeatmapSubmissionServiceUrl));
#else
        DefaultBeatmapSubmissionServiceUrl;
#endif

    public static bool IsTrustedOnlineHost(string host, string suffix, StringComparison comparisonType)
    {
        if (string.IsNullOrEmpty(host))
            return false;

        if (host.EndsWith(suffix, comparisonType))
            return true;

#if ENABLE_DANGEROUS_FEATURES
        return Instance.IsAllowedCustomAssetHost(host);
#else
        return false;
#endif
    }

    public bool IsAllowedCustomAssetHost(string host)
    {
#if ENABLE_DANGEROUS_FEATURES
        if (!AllowCustomAssetsDomain.Value || string.IsNullOrWhiteSpace(host))
            return false;

        string configured = AssetsUrl.Value?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(configured))
            return false;

        string candidate = configured.Contains("://", StringComparison.Ordinal)
            ? configured
            : $"https://{configured}";

        if (!Uri.TryCreate(candidate, UriKind.Absolute, out Uri? assetsUri) || string.IsNullOrWhiteSpace(assetsUri.Host))
            return false;

        string assetsHost = assetsUri.Host;
        if (string.Equals(host, assetsHost, StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith("." + assetsHost, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string? rootDomain = tryGetRootDomain(assetsHost);
        return rootDomain != null &&
               (string.Equals(host, rootDomain, StringComparison.OrdinalIgnoreCase) ||
                host.EndsWith("." + rootDomain, StringComparison.OrdinalIgnoreCase));
#else
        return false;
#endif
    }

#if ENABLE_DANGEROUS_FEATURES
    private static string? tryGetRootDomain(string host)
    {
        if (IPAddress.TryParse(host, out _))
            return null;

        string[] labels = host.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (labels.Length < 2)
            return null;

        int takeCount = labels.Length >= 3 &&
                        labels[^1].Length == 2 &&
                        isCommonSecondLevelDomain(labels[^2])
            ? 3
            : 2;

        return string.Join('.', labels[^takeCount..]);
    }

    private static bool isCommonSecondLevelDomain(string label) =>
        label.Equals("co", StringComparison.OrdinalIgnoreCase) ||
        label.Equals("com", StringComparison.OrdinalIgnoreCase) ||
        label.Equals("org", StringComparison.OrdinalIgnoreCase) ||
        label.Equals("net", StringComparison.OrdinalIgnoreCase) ||
        label.Equals("gov", StringComparison.OrdinalIgnoreCase) ||
        label.Equals("edu", StringComparison.OrdinalIgnoreCase) ||
        label.Equals("ac", StringComparison.OrdinalIgnoreCase);
#endif

    public string ApplyProxyIfEnabled(string url)
    {
#if ENABLE_DANGEROUS_FEATURES
        if (!EnableProxy.Value || string.IsNullOrWhiteSpace(url))
            return url;

        string? proxyOrigin = GetProxyBaseOrigin();
        if (string.IsNullOrWhiteSpace(proxyOrigin) ||
            !Uri.TryCreate(proxyOrigin, UriKind.Absolute, out Uri? proxyBase) ||
            !Uri.TryCreate(url, UriKind.Absolute, out Uri? targetUri))
        {
            return url;
        }

        if (!string.Equals(targetUri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(targetUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return url;
        }

        string proxyAuthority = proxyBase.GetLeftPart(UriPartial.Authority);
        if (string.Equals(targetUri.Authority, proxyBase.Authority, StringComparison.OrdinalIgnoreCase))
        {
            string existingPath = targetUri.PathAndQuery;
            return existingPath == "/"
                ? proxyAuthority
                : $"{proxyAuthority}{existingPath.TrimEnd('/')}";
        }

        string proxyPrefix = $"{proxyAuthority}/proxy/";
        string pathAndQuery = targetUri.PathAndQuery;
        if (pathAndQuery == "/")
            return $"{proxyPrefix}{targetUri.Authority}";

        return $"{proxyPrefix}{targetUri.Authority}{pathAndQuery.TrimEnd('/')}";
#else
        return url;
#endif
    }

    public static string RewriteUrl(string url)
    {
#if ENABLE_DANGEROUS_FEATURES
        var config = Instance;
        if (string.IsNullOrWhiteSpace(url))
            return url;
        (string DefaultPrefix, string ConfiguredValue)[] mappings =
        [
            (DefaultSpectatorUrl, config.SpectatorUrl.Value),
            (DefaultMultiplayerUrl, config.MultiplayerUrl.Value),
            (DefaultMetadataUrl, config.MetadataUrl.Value),
            (DefaultAssetsUrl, config.AssetsUrl.Value),
            (DefaultBeatmapSubmissionServiceUrl, config.BeatmapSubmissionServiceUrl.Value),
            (DefaultApiUrl, config.APIUrl.Value),
            (DefaultWebsiteUrl, config.WebsiteUrl.Value),
        ];

        foreach (var (defaultPrefix, configuredValue) in mappings)
        {
            if (url.StartsWith(defaultPrefix, StringComparison.OrdinalIgnoreCase))
            {
                string remainder = url[defaultPrefix.Length..];
                if (remainder.Length > 0 && remainder[0] != '/' && remainder[0] != '?' && remainder[0] != '#')
                    continue;

                string replacement = normalizeOrDefault(configuredValue, defaultPrefix).TrimEnd('/');
                if (string.Equals(replacement, defaultPrefix, StringComparison.OrdinalIgnoreCase))
                    return url;

                return $"{replacement}{remainder}";
            }
        }

        return url;
#else
        return url;
#endif
    }

    public Uri? TryRewriteRequestUri(Uri? originalUri)
    {
#if ENABLE_DANGEROUS_FEATURES
        if (originalUri == null || !originalUri.IsAbsoluteUri)
            return null;

        string original = originalUri.AbsoluteUri;
        string rewritten = RewriteUrl(original);
        if (string.Equals(rewritten, original, StringComparison.Ordinal))
            return null;

        return Uri.TryCreate(rewritten, UriKind.Absolute, out Uri? parsed) ? parsed : null;
#else
        return null;
#endif
    }

    public void AttachStorage(Storage targetStorage)
    {
        ArgumentNullException.ThrowIfNull(targetStorage);

#if ENABLE_DANGEROUS_FEATURES
        lock (syncLock)
        {
            storage = targetStorage;
            LoadLocked();
        }
#endif
    }

    public void ApplyToEndpoints(EndpointConfiguration endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

#if ENABLE_DANGEROUS_FEATURES
        endpoints.APIUrl = ApplyProxyIfEnabled(normalizeOrDefault(APIUrl.Value, DefaultApiUrl));
        endpoints.WebsiteUrl = ApplyProxyIfEnabled(normalizeOrDefault(WebsiteUrl.Value, DefaultWebsiteUrl));
        endpoints.SpectatorUrl = ApplyProxyIfEnabled(normalizeOrDefault(SpectatorUrl.Value, DefaultSpectatorUrl));
        endpoints.MultiplayerUrl = ApplyProxyIfEnabled(normalizeOrDefault(MultiplayerUrl.Value, DefaultMultiplayerUrl));
        endpoints.MetadataUrl = ApplyProxyIfEnabled(normalizeOrDefault(MetadataUrl.Value, DefaultMetadataUrl));
        endpoints.BeatmapSubmissionServiceUrl = ApplyProxyIfEnabled(normalizeOrDefault(BeatmapSubmissionServiceUrl.Value, DefaultBeatmapSubmissionServiceUrl));
#else
        endpoints.APIUrl = DefaultApiUrl;
        endpoints.WebsiteUrl = DefaultWebsiteUrl;
        endpoints.SpectatorUrl = DefaultSpectatorUrl;
        endpoints.MultiplayerUrl = DefaultMultiplayerUrl;
        endpoints.MetadataUrl = DefaultMetadataUrl;
        endpoints.BeatmapSubmissionServiceUrl = DefaultBeatmapSubmissionServiceUrl;
#endif
    }

    public string? GetProxyBaseOrigin()
    {
#if ENABLE_DANGEROUS_FEATURES
        string ip = ProxyIp.Value?.Trim() ?? string.Empty;
        string port = ProxyPort.Value?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(ip))
        {
            if (string.IsNullOrEmpty(port))
                return null;

            ip = "127.0.0.1";
        }
        bool hasScheme = ip.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                         ip.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
        string candidate = hasScheme ? ip : $"http://{ip}";

        if (Uri.TryCreate(candidate, UriKind.Absolute, out Uri? parsed))
        {
            if (!string.IsNullOrEmpty(port) && parsed.IsDefaultPort && int.TryParse(port, out int portNumber) && portNumber > 0 && portNumber <= 65535)
            {
                var builder = new UriBuilder(parsed) { Port = portNumber };
                return builder.Uri.GetLeftPart(UriPartial.Authority);
            }

            return parsed.GetLeftPart(UriPartial.Authority);
        }

        if (!string.IsNullOrEmpty(port) && !ip.Contains(':', StringComparison.Ordinal))
            return $"{candidate}:{port}";

        return candidate;
#else
        return null;
#endif
    }

#if ENABLE_DANGEROUS_FEATURES
    private void LoadLocked()
    {
        if (storage == null || !storage.Exists(ConfigFileName))
            return;

        try
        {
            isLoading = true;
            using Stream stream = storage.GetStream(ConfigFileName, FileAccess.Read, FileMode.Open);
            var data = JsonSerializer.Deserialize<PersistedData>(stream);
            if (data == null)
                return;

            UnlockRequests.Value = data.UnlockRequests;
            AllowCustomAssetsDomain.Value = data.AllowCustomAssetsDomain;
            EnableProxy.Value = data.EnableProxy;
            ProxyIp.Value = data.ProxyIp ?? string.Empty;
            ProxyPort.Value = data.ProxyPort ?? string.Empty;
            APIUrl.Value = normalizeOrDefault(data.APIUrl, DefaultApiUrl);
            WebsiteUrl.Value = normalizeOrDefault(data.WebsiteUrl, DefaultWebsiteUrl);
            AssetsUrl.Value = normalizeOrDefault(data.AssetsUrl, DefaultAssetsUrl);
            SpectatorUrl.Value = normalizeOrDefault(data.SpectatorUrl, DefaultSpectatorUrl);
            MultiplayerUrl.Value = normalizeOrDefault(data.MultiplayerUrl, DefaultMultiplayerUrl);
            MetadataUrl.Value = normalizeOrDefault(data.MetadataUrl, DefaultMetadataUrl);
            BeatmapSubmissionServiceUrl.Value = normalizeOrDefault(data.BeatmapSubmissionServiceUrl, DefaultBeatmapSubmissionServiceUrl);
        }
        catch (Exception ex)
        {
            Logger.Log($"[NetworkConfig] Failed to load {ConfigFileName}: {ex.Message}", LoggingTarget.Network, LogLevel.Important);
        }
        finally
        {
            isLoading = false;
        }
    }

    private void Save()
    {
        lock (syncLock)
        {
            if (isLoading || storage == null)
                return;

            try
            {
                var data = new PersistedData
                {
                    UnlockRequests = UnlockRequests.Value,
                    AllowCustomAssetsDomain = AllowCustomAssetsDomain.Value,
                    EnableProxy = EnableProxy.Value,
                    ProxyIp = ProxyIp.Value ?? string.Empty,
                    ProxyPort = ProxyPort.Value ?? string.Empty,
                    APIUrl = APIUrl.Value ?? DefaultApiUrl,
                    WebsiteUrl = WebsiteUrl.Value ?? DefaultWebsiteUrl,
                    AssetsUrl = AssetsUrl.Value ?? DefaultAssetsUrl,
                    SpectatorUrl = SpectatorUrl.Value ?? DefaultSpectatorUrl,
                    MultiplayerUrl = MultiplayerUrl.Value ?? DefaultMultiplayerUrl,
                    MetadataUrl = MetadataUrl.Value ?? DefaultMetadataUrl,
                    BeatmapSubmissionServiceUrl = BeatmapSubmissionServiceUrl.Value ?? DefaultBeatmapSubmissionServiceUrl,
                };

                using Stream stream = storage.GetStream(ConfigFileName, FileAccess.Write, FileMode.Create);
                JsonSerializer.Serialize(stream, data, new JsonSerializerOptions { WriteIndented = true });
            }
            catch (Exception ex)
            {
                Logger.Log($"[NetworkConfig] Failed to save {ConfigFileName}: {ex.Message}", LoggingTarget.Network, LogLevel.Important);
            }
        }
    }

    private static string normalizeOrDefault(string? value, string fallback)
    {
        string trimmed = (value?.Trim() ?? string.Empty).TrimEnd('/');
        return string.IsNullOrEmpty(trimmed) ? fallback : trimmed;
    }

    private sealed class PersistedData
    {
        public bool UnlockRequests { get; set; }
        public bool AllowCustomAssetsDomain { get; set; }
        public bool EnableProxy { get; set; }
        public string? ProxyIp { get; set; }
        public string? ProxyPort { get; set; }
        public string? APIUrl { get; set; }
        public string? WebsiteUrl { get; set; }
        public string? AssetsUrl { get; set; }
        public string? SpectatorUrl { get; set; }
        public string? MultiplayerUrl { get; set; }
        public string? MetadataUrl { get; set; }
        public string? BeatmapSubmissionServiceUrl { get; set; }
    }
#endif
}
