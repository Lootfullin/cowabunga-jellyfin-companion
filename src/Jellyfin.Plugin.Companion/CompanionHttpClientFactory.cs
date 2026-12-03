using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.Companion.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Companion;

public sealed partial class CompanionHttpClientFactory : IDisposable
{
    private const int DefaultMaxRetryAttempts = 3;
    private static readonly TimeSpan DefaultPooledConnectionLifetime = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan MaxTmdbRetryDelay = TimeSpan.FromSeconds(10);

    internal static CompanionHttpClientFactory Shared { get; } = new();

    private readonly object _sync = new();
    private readonly Func<PluginConfiguration?, bool, HttpMessageHandler>? _handlerFactory;
    private readonly TimeSpan _baseRetryDelay;
    private HttpClient? _proxiedClient;
    private string? _proxiedFingerprint;
    private HttpClient? _directClient;
    private bool _disposed;

    public CompanionHttpClientFactory()
        : this(handlerFactory: null, baseRetryDelay: TimeSpan.FromMilliseconds(500))
    {
    }

    internal CompanionHttpClientFactory(
        Func<PluginConfiguration?, bool, HttpMessageHandler>? handlerFactory,
        TimeSpan? baseRetryDelay = null)
    {
        _handlerFactory = handlerFactory;
        _baseRetryDelay = baseRetryDelay ?? TimeSpan.FromMilliseconds(500);
    }

    public HttpClient GetProxiedClient(PluginConfiguration? config = null)
    {
        var effectiveConfig = config ?? CompanionPlugin.GetConfiguration();
        var fingerprint = ComputeProxyFingerprint(effectiveConfig);

        HttpClient? staleClient = null;
        HttpClient current;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_proxiedClient is not null
                && string.Equals(_proxiedFingerprint, fingerprint, StringComparison.Ordinal))
            {
                return _proxiedClient;
            }

            staleClient = _proxiedClient;
            _proxiedClient = CreateClient(effectiveConfig, useProxy: true);
            _proxiedFingerprint = fingerprint;
            current = _proxiedClient;
        }

        staleClient?.Dispose();
        return current;
    }

    public HttpClient GetDirectClient()
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _directClient ??= CreateClient(config: null, useProxy: false);
            return _directClient;
        }
    }

    internal async Task<HttpResponseMessage> SendTmdbGetAsync(
        PluginConfiguration config,
        string url,
        TimeSpan timeout,
        ILogger? logger,
        CancellationToken cancellationToken)
    {
        var client = GetProxiedClient(config);
        return await SendWithRetryAsync(
            client,
            url,
            timeout,
            userAgent: null,
            logger,
            cancellationToken).ConfigureAwait(false);
    }

    internal async Task<HttpResponseMessage> SendWithRetryAsync(
        HttpClient client,
        string url,
        TimeSpan timeout,
        string? userAgent,
        ILogger? logger,
        CancellationToken cancellationToken,
        int maxAttempts = DefaultMaxRetryAttempts)
    {
        for (var attempt = 1; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("Accept", "application/json");
            if (!string.IsNullOrWhiteSpace(userAgent))
            {
                request.Headers.TryAddWithoutValidation("User-Agent", userAgent);
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(timeout);

            var response = await client.SendAsync(request, timeoutCts.Token).ConfigureAwait(false);
            if (!ShouldRetryTmdb(response.StatusCode) || attempt >= maxAttempts)
            {
                return response;
            }

            var statusCode = (int)response.StatusCode;
            var delay = ComputeRetryDelay(response, attempt, _baseRetryDelay, MaxTmdbRetryDelay);
            response.Dispose();

            logger?.LogWarning(
                "Companion HTTP request returned {StatusCode}; retry {Attempt}/{MaxAttempts} in {DelayMs} ms for {Url}",
                statusCode,
                attempt + 1,
                maxAttempts,
                (int)delay.TotalMilliseconds,
                MaskApiKey(url));

            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
        }
    }

    internal static bool ShouldRetryTmdb(HttpStatusCode statusCode) =>
        statusCode is HttpStatusCode.TooManyRequests
            or HttpStatusCode.InternalServerError
            or HttpStatusCode.BadGateway
            or HttpStatusCode.ServiceUnavailable
            or HttpStatusCode.GatewayTimeout;

    internal static TimeSpan ComputeRetryDelay(
        HttpResponseMessage response,
        int attempt,
        TimeSpan baseDelay,
        TimeSpan maxDelay)
    {
        TimeSpan? retryAfter = null;
        if (response.Headers.RetryAfter?.Delta is { } delta)
        {
            retryAfter = delta;
        }
        else if (response.Headers.RetryAfter?.Date is { } date)
        {
            retryAfter = date - DateTimeOffset.UtcNow;
        }

        if (retryAfter is { } rawDelay)
        {
            if (rawDelay < TimeSpan.Zero)
            {
                return TimeSpan.Zero;
            }

            return rawDelay > maxDelay ? maxDelay : rawDelay;
        }

        var factor = Math.Pow(2, Math.Max(0, attempt - 1));
        var computed = TimeSpan.FromMilliseconds(baseDelay.TotalMilliseconds * factor);
        return computed > maxDelay ? maxDelay : computed;
    }

    internal static string MaskApiKey(string url) =>
        string.IsNullOrEmpty(url)
            ? string.Empty
            : ApiKeyQueryRegex().Replace(url, "$1***");

    internal static bool TryCreateProxy(PluginConfiguration config, out IWebProxy? proxy)
    {
        proxy = null;
        if (string.IsNullOrWhiteSpace(config.ProxyUrl))
        {
            return false;
        }

        var trimmed = config.ProxyUrl.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var proxyUri)
            || (proxyUri.Scheme != Uri.UriSchemeHttp
                && proxyUri.Scheme != Uri.UriSchemeHttps))
        {
            return false;
        }

        var webProxy = new WebProxy(proxyUri);
        if (!string.IsNullOrWhiteSpace(config.ProxyUsername))
        {
            webProxy.Credentials = new NetworkCredential(
                config.ProxyUsername,
                config.ProxyPassword);
        }

        proxy = webProxy;
        return true;
    }

    internal static string ComputeProxyFingerprint(PluginConfiguration config)
    {
        var raw = string.Join(
            '\0',
            config.ProxyUrl?.Trim() ?? string.Empty,
            config.ProxyUsername ?? string.Empty,
            config.ProxyPassword ?? string.Empty);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw)));
    }

    private HttpClient CreateClient(PluginConfiguration? config, bool useProxy)
    {
        HttpMessageHandler handler;
        var disposeHandler = true;
        if (_handlerFactory is not null)
        {
            handler = _handlerFactory(config, useProxy);
            disposeHandler = false;
        }
        else
        {
            var sockets = new SocketsHttpHandler
            {
                PooledConnectionLifetime = DefaultPooledConnectionLifetime,
            };
            if (useProxy && config is not null && TryCreateProxy(config, out var proxy))
            {
                sockets.Proxy = proxy;
                sockets.UseProxy = true;
            }

            handler = sockets;
        }

        return new HttpClient(handler, disposeHandler)
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
    }

    public void Dispose()
    {
        HttpClient? proxied;
        HttpClient? direct;
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            proxied = _proxiedClient;
            direct = _directClient;
            _proxiedClient = null;
            _directClient = null;
            _proxiedFingerprint = null;
        }

        proxied?.Dispose();
        direct?.Dispose();
    }

    [GeneratedRegex(@"([?&]api_key=)[^&]*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ApiKeyQueryRegex();
}
