using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Hi3Helper.Plugin.PGR.Tests.Infrastructure;

internal sealed class MockKuroServer : IAsyncDisposable
{
    private readonly HttpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptLoopTask;
    private readonly ConcurrentDictionary<string, Func<HttpListenerContext, Task>> _exactHandlers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Func<HttpListenerContext, Task>> _prefixHandlers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _requestCounts = new(StringComparer.Ordinal);
    private int _disposed;

    public Uri BaseUri { get; }

    public MockKuroServer()
    {
        for (int attempt = 0; attempt < 8; attempt++)
        {
            int port = GetAvailableLoopbackPort();
            var listener = new HttpListener();
            string prefix = $"http://127.0.0.1:{port}/";
            listener.Prefixes.Add(prefix);

            try
            {
                listener.Start();
                _listener = listener;
                BaseUri = new Uri(prefix, UriKind.Absolute);
                _acceptLoopTask = Task.Run(() => AcceptLoopAsync(_cts.Token));
                return;
            }
            catch (HttpListenerException)
            {
                listener.Close();
            }
        }

        throw new InvalidOperationException("Failed to bind MockKuroServer to an ephemeral loopback port.");
    }

    public void MapBytes(string path, byte[] data, string contentType = "application/octet-stream", bool supportsRange = true)
    {
        ArgumentNullException.ThrowIfNull(data);
        byte[] payload = (byte[])data.Clone();

        MapHandler(path, async context =>
        {
            HttpListenerRequest request = context.Request;
            HttpListenerResponse response = context.Response;

            string? rangeHeader = request.Headers["Range"];
            if (supportsRange && !string.IsNullOrWhiteSpace(rangeHeader))
            {
                if (!TryParseByteRange(rangeHeader, payload.LongLength, out long start, out long end))
                {
                    response.StatusCode = (int)HttpStatusCode.RequestedRangeNotSatisfiable;
                    response.Headers["Content-Range"] = $"bytes */{payload.LongLength}";
                    response.ContentLength64 = 0;
                    return;
                }

                long length = end - start + 1;
                response.StatusCode = (int)HttpStatusCode.PartialContent;
                response.ContentType = contentType;
                response.Headers["Accept-Ranges"] = "bytes";
                response.Headers["Content-Range"] = $"bytes {start}-{end}/{payload.LongLength}";
                response.ContentLength64 = length;

                if (!string.Equals(request.HttpMethod, "HEAD", StringComparison.OrdinalIgnoreCase) && length > 0)
                {
                    await response.OutputStream.WriteAsync(payload.AsMemory((int)start, (int)length)).ConfigureAwait(false);
                }

                return;
            }

            response.StatusCode = (int)HttpStatusCode.OK;
            response.ContentType = contentType;
            if (supportsRange)
            {
                response.Headers["Accept-Ranges"] = "bytes";
            }

            response.ContentLength64 = payload.LongLength;
            if (!string.Equals(request.HttpMethod, "HEAD", StringComparison.OrdinalIgnoreCase) && payload.Length > 0)
            {
                await response.OutputStream.WriteAsync(payload).ConfigureAwait(false);
            }
        });
    }

    public void MapJson(string path, string json, bool gzip = false)
    {
        ArgumentNullException.ThrowIfNull(json);
        byte[] utf8 = Encoding.UTF8.GetBytes(json);

        if (!gzip)
        {
            MapBytes(path, utf8, "application/json; charset=utf-8", supportsRange: false);
            return;
        }

        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
        {
            gz.Write(utf8, 0, utf8.Length);
        }

        MapBytes(path, ms.ToArray(), "application/json; charset=utf-8", supportsRange: false);
    }

    public void MapStatus(string path, int statusCode, string? body = null, string contentType = "text/plain")
    {
        byte[] payload = body is null ? [] : Encoding.UTF8.GetBytes(body);
        MapHandler(path, async context =>
        {
            HttpListenerResponse response = context.Response;
            response.StatusCode = statusCode;
            response.ContentType = contentType;
            response.ContentLength64 = payload.LongLength;

            if (!string.Equals(context.Request.HttpMethod, "HEAD", StringComparison.OrdinalIgnoreCase) && payload.Length > 0)
            {
                await response.OutputStream.WriteAsync(payload).ConfigureAwait(false);
            }
        });
    }

    public void MapHandler(string path, Func<HttpListenerContext, Task> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _exactHandlers[NormalizePath(path)] = handler;
    }

    public void MapPrefix(string pathPrefix, Func<HttpListenerContext, Task> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _prefixHandlers[NormalizePath(pathPrefix)] = handler;
    }

    public int GetRequestCount(string path)
    {
        return _requestCounts.TryGetValue(NormalizePath(path), out int count) ? count : 0;
    }

    public void ResetRequestCounts() => _requestCounts.Clear();

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _cts.Cancel();
        try
        {
            _listener.Stop();
            _listener.Close();
        }
        catch (ObjectDisposedException)
        {
        }
        catch (HttpListenerException)
        {
        }

        try
        {
            await _acceptLoopTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (HttpListenerException)
        {
        }
        finally
        {
            _cts.Dispose();
        }
    }

    private async Task AcceptLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (HttpListenerException) when (token.IsCancellationRequested)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (InvalidOperationException)
            {
                break;
            }

            _ = Task.Run(() => HandleRequestAsync(context), CancellationToken.None);
        }
    }

    private async Task HandleRequestAsync(HttpListenerContext context)
    {
        try
        {
            string rawPath = context.Request.Url?.AbsolutePath ?? "/";
            string normalizedPath = NormalizePath(rawPath);
            _requestCounts.AddOrUpdate(normalizedPath, 1, static (_, current) => current + 1);

            Func<HttpListenerContext, Task>? handler = ResolveHandler(normalizedPath);
            if (handler is not null)
            {
                await handler(context).ConfigureAwait(false);
            }
            else
            {
                byte[] notFoundBytes = Encoding.UTF8.GetBytes($"Not Found: {normalizedPath}");
                context.Response.StatusCode = (int)HttpStatusCode.NotFound;
                context.Response.ContentType = "text/plain";
                context.Response.ContentLength64 = notFoundBytes.LongLength;
                await context.Response.OutputStream.WriteAsync(notFoundBytes).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not HttpListenerException and not ObjectDisposedException)
        {
            try
            {
                byte[] errorBytes = Encoding.UTF8.GetBytes(ex.ToString());
                context.Response.StatusCode = (int)HttpStatusCode.InternalServerError;
                context.Response.ContentType = "text/plain";
                context.Response.ContentLength64 = errorBytes.LongLength;
                await context.Response.OutputStream.WriteAsync(errorBytes).ConfigureAwait(false);
            }
            catch
            {
            }
        }
        finally
        {
            try
            {
                context.Response.Close();
            }
            catch
            {
            }
        }
    }

    private Func<HttpListenerContext, Task>? ResolveHandler(string normalizedPath)
    {
        if (_exactHandlers.TryGetValue(normalizedPath, out Func<HttpListenerContext, Task>? exact))
        {
            return exact;
        }

        KeyValuePair<string, Func<HttpListenerContext, Task>>? bestPrefix = null;
        foreach (KeyValuePair<string, Func<HttpListenerContext, Task>> candidate in _prefixHandlers)
        {
            if (normalizedPath.StartsWith(candidate.Key, StringComparison.Ordinal) &&
                (bestPrefix is null || candidate.Key.Length > bestPrefix.Value.Key.Length))
            {
                bestPrefix = candidate;
            }
        }

        return bestPrefix?.Value;
    }

    private static string NormalizePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return "/";
        }

        string trimmed = path.Trim();
        int queryIdx = trimmed.IndexOfAny(['?', '#']);
        if (queryIdx >= 0)
        {
            trimmed = trimmed[..queryIdx];
        }

        trimmed = trimmed.Replace('\\', '/');
        return trimmed.StartsWith('/') ? trimmed : "/" + trimmed;
    }

    private static bool TryParseByteRange(string rangeHeader, long totalLength, out long start, out long end)
    {
        start = 0;
        end = 0;

        if (totalLength <= 0)
        {
            return false;
        }

        ReadOnlySpan<char> span = rangeHeader.AsSpan().Trim();
        const string prefix = "bytes=";
        if (!span.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        span = span[prefix.Length..].Trim();
        if (span.Contains(','))
        {
            return false;
        }

        int dashIdx = span.IndexOf('-');
        if (dashIdx < 0)
        {
            return false;
        }

        ReadOnlySpan<char> startPart = span[..dashIdx].Trim();
        ReadOnlySpan<char> endPart = span[(dashIdx + 1)..].Trim();

        if (startPart.IsEmpty)
        {
            if (!long.TryParse(endPart, out long suffixLength) || suffixLength <= 0)
            {
                return false;
            }

            start = Math.Max(0, totalLength - suffixLength);
            end = totalLength - 1;
            return true;
        }

        if (!long.TryParse(startPart, out start) || start < 0 || start >= totalLength)
        {
            return false;
        }

        if (endPart.IsEmpty)
        {
            end = totalLength - 1;
            return true;
        }

        if (!long.TryParse(endPart, out end) || end < start)
        {
            return false;
        }

        if (end >= totalLength)
        {
            end = totalLength - 1;
        }

        return true;
    }

    private static int GetAvailableLoopbackPort()
    {
        using var socket = new TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        int port = ((IPEndPoint)socket.LocalEndpoint).Port;
        socket.Stop();
        return port;
    }
}
