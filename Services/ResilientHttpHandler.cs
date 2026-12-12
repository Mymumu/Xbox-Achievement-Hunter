using System.Net;
using System.Net.Http;
using System.Net.Sockets;

namespace XboxAchievementHunter.Services;

/// <summary>
/// Smart HTTP message handler that respects working system proxies (Clash / v2rayN / etc.),
/// but automatically falls back to a direct connection when a stale/dead local loopback proxy
/// (e.g. 127.0.0.1:10808 after a proxy tool exited) refuses or fails the connection.
/// </summary>
internal sealed class ResilientHttpHandler : HttpMessageHandler
{
#if IOS
    private readonly HttpMessageInvoker _iosInvoker;

    public ResilientHttpHandler()
    {
        // Native Apple NSURLSession respects iOS system proxies, VPN/Shadowrocket/PAC,
        // and Happy Eyeballs IPv4/IPv6 dual-stack far better than managed SocketsHttpHandler.
        _iosInvoker = new HttpMessageInvoker(new NSUrlSessionHandler(), disposeHandler: true);
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        => _iosInvoker.SendAsync(request, cancellationToken);

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _iosInvoker.Dispose();
        }
        base.Dispose(disposing);
    }
#else
    private static long _bypassDeadProxyUntilTicks;

    private readonly HttpMessageInvoker _proxyInvoker;
    private readonly HttpMessageInvoker _directInvoker;

    public ResilientHttpHandler()
    {
        var proxyHandler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            UseProxy = true,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectTimeout = TimeSpan.FromSeconds(10)
        };
        var directHandler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            UseProxy = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectTimeout = TimeSpan.FromSeconds(12)
        };

        _proxyInvoker = new HttpMessageInvoker(proxyHandler, disposeHandler: true);
        _directInvoker = new HttpMessageInvoker(directHandler, disposeHandler: true);
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        bool hasLoopbackProxy = IsLoopbackSystemProxy(request.RequestUri);

        // If we recently confirmed the local loopback proxy is dead, go direct immediately for 60s
        if (hasLoopbackProxy && DateTimeOffset.UtcNow.UtcTicks < Interlocked.Read(ref _bypassDeadProxyUntilTicks))
        {
            return await _directInvoker.SendAsync(request, cancellationToken);
        }

        if (!hasLoopbackProxy)
        {
            return await _proxyInvoker.SendAsync(request, cancellationToken);
        }

        // Snapshot request body & content headers before first send so we can safely retry direct if the local proxy is dead
        byte[]? bodyBytes = null;
        List<KeyValuePair<string, IEnumerable<string>>>? contentHeaders = null;
        if (request.Content != null)
        {
            bodyBytes = await request.Content.ReadAsByteArrayAsync(cancellationToken);
            contentHeaders = request.Content.Headers
                .Select(h => new KeyValuePair<string, IEnumerable<string>>(h.Key, h.Value.ToArray()))
                .ToList();
            request.Content = CreateByteContent(bodyBytes, contentHeaders);
        }

        try
        {
            return await _proxyInvoker.SendAsync(request, cancellationToken);
        }
        catch (HttpRequestException ex) when (IsLikelyDeadLocalProxyError(ex))
        {
            using var directReq = CloneRequest(request, bodyBytes, contentHeaders);
            var directResp = await _directInvoker.SendAsync(directReq, cancellationToken);

            // Local proxy was dead/misconfigured and direct worked -> skip dead proxy for 60s
            Interlocked.Exchange(ref _bypassDeadProxyUntilTicks, DateTimeOffset.UtcNow.AddSeconds(60).UtcTicks);
            return directResp;
        }
    }

    private static bool IsLoopbackSystemProxy(Uri? targetUri)
    {
        if (targetUri == null) return false;
        try
        {
            var proxy = HttpClient.DefaultProxy;
            if (proxy == null || proxy.IsBypassed(targetUri)) return false;
            var proxyUri = proxy.GetProxy(targetUri);
            if (proxyUri == null || proxyUri == targetUri) return false;
            return proxyUri.IsLoopback ||
                   string.Equals(proxyUri.Host, "localhost", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(proxyUri.Host, "127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(proxyUri.Host, "::1", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsLikelyDeadLocalProxyError(HttpRequestException ex)
    {
        if (ex.HttpRequestError is HttpRequestError.ProxyTunnelError
            or HttpRequestError.ConnectionError
            or HttpRequestError.InvalidResponse
            or HttpRequestError.ResponseEnded)
        {
            return true;
        }

        for (Exception? cur = ex; cur != null; cur = cur.InnerException)
        {
            if (cur is SocketException se &&
                se.SocketErrorCode is SocketError.ConnectionRefused
                    or SocketError.ConnectionReset
                    or SocketError.ConnectionAborted
                    or SocketError.HostUnreachable
                    or SocketError.NetworkUnreachable)
            {
                return true;
            }

            if (cur.Message.Contains("127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
                cur.Message.Contains("localhost", StringComparison.OrdinalIgnoreCase) ||
                cur.Message.Contains("[::1]", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static HttpRequestMessage CloneRequest(
        HttpRequestMessage original,
        byte[]? bodyBytes,
        List<KeyValuePair<string, IEnumerable<string>>>? contentHeaders)
    {
        var clone = new HttpRequestMessage(original.Method, original.RequestUri)
        {
            Version = original.Version,
            VersionPolicy = original.VersionPolicy
        };

        foreach (var header in original.Headers)
        {
            clone.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        if (bodyBytes != null)
        {
            clone.Content = CreateByteContent(bodyBytes, contentHeaders);
        }

        return clone;
    }

    private static ByteArrayContent CreateByteContent(
        byte[] bodyBytes,
        List<KeyValuePair<string, IEnumerable<string>>>? contentHeaders)
    {
        var content = new ByteArrayContent(bodyBytes);
        if (contentHeaders != null)
        {
            foreach (var h in contentHeaders)
            {
                content.Headers.TryAddWithoutValidation(h.Key, h.Value);
            }
        }
        return content;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _proxyInvoker.Dispose();
            _directInvoker.Dispose();
        }
        base.Dispose(disposing);
    }
#endif
}
