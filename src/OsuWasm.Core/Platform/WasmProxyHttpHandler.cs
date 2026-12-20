using System.Net.Http;
#if ENABLE_DANGEROUS_FEATURES
using OsuWasm.Core.Config;
#endif

namespace OsuWasm.Core.Platform;

/// <summary>
/// Rewrites cross-origin osu! API/CDN HTTP requests onto a
/// reverse proxy origin (<c>&lt;proxyOrigin&gt;&lt;pathAndQuery&gt;</c>) when running under browser-wasm.
/// </summary>
public sealed class WasmProxyHttpHandler : DelegatingHandler
{
    public WasmProxyHttpHandler()
        : base(new HttpClientHandler())
    {
    }

#if ENABLE_DANGEROUS_FEATURES
    public static Uri? TryRewriteUri(Uri? originalUri, string? proxyOrigin)
    {
        if (originalUri == null || !originalUri.IsAbsoluteUri || string.IsNullOrWhiteSpace(proxyOrigin))
            return null;

        if (!string.Equals(originalUri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(originalUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return null;

        if (!Uri.TryCreate(proxyOrigin, UriKind.Absolute, out Uri? proxyBase))
            return null;

        string proxyAuthority = proxyBase.GetLeftPart(UriPartial.Authority);
        if (string.Equals(originalUri.Authority, proxyBase.Authority, StringComparison.OrdinalIgnoreCase))
        {
            if (!string.Equals(originalUri.Scheme, proxyBase.Scheme, StringComparison.OrdinalIgnoreCase))
                return new Uri($"{proxyAuthority}{originalUri.PathAndQuery}", UriKind.Absolute);

            return null;
        }

        string proxyPrefix = $"{proxyAuthority}/proxy/";
        string rewritten = $"{proxyPrefix}{originalUri.Authority}{originalUri.PathAndQuery}";
        return new Uri(rewritten, UriKind.Absolute);
    }
#endif

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
#if !ENABLE_DANGEROUS_FEATURES
        throw new HttpRequestException("Online requests are blocked");
#else
        var config = NetworkConfig.Instance;

        if (!config.UnlockRequests.Value)
            throw new HttpRequestException("Online requests are blocked");

        Uri? customUri = config.TryRewriteRequestUri(request.RequestUri);
        if (customUri != null)
        {
            request.RequestUri = customUri;
            request.Headers.Host = null;
        }

        if (config.EnableProxy.Value)
        {
            string? proxyOrigin = config.GetProxyBaseOrigin();
            Uri? rewritten = TryRewriteUri(request.RequestUri, proxyOrigin);
            if (rewritten != null)
            {
                request.RequestUri = rewritten;
                request.Headers.Host = null;
            }
        }

        if (request.Headers.TryGetValues("User-Agent", out IEnumerable<string>? userAgentValues))
        {
            string userAgent = string.Join(" ", userAgentValues).Trim();
            if (!string.IsNullOrEmpty(userAgent))
            {
                request.Headers.Remove("X-User-Agent");
                request.Headers.TryAddWithoutValidation("X-User-Agent", userAgent);
            }
        }

        return base.SendAsync(request, cancellationToken);
#endif
    }
}
