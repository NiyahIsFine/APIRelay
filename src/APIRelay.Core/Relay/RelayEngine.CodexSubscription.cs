using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;

namespace APIRelay;

internal sealed partial class RelayEngine
{
    private const string CodexBackend = "https://chatgpt.com/backend-api/codex";
    private readonly HttpClient subscriptionHttpClient = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.None,
        ConnectTimeout = TimeSpan.FromSeconds(30)
    }) { Timeout = Timeout.InfiniteTimeSpan };
    private readonly object subscriptionLock = new();
    private CancellationTokenSource subscriptionCancellation = new();

    private void CancelSubscriptionRequests()
    {
        CancellationTokenSource previous;
        lock (subscriptionLock)
        {
            previous = subscriptionCancellation;
            subscriptionCancellation = new();
        }
        try { previous.Cancel(); }
        catch (AggregateException) { AppendInternalLog("Codex subscription connection cleanup failed."); }
        finally { previous.Dispose(); }
    }

    private async Task HandleSubscriptionAsync(HttpListenerContext context, string id, string prefix, CancellationToken stopping)
    {
        var request = context.Request;
        var response = context.Response;
        CancellationTokenSource lifetime;
        lock (subscriptionLock)
            lifetime = CancellationTokenSource.CreateLinkedTokenSource(stopping, subscriptionCancellation.Token);
        using var requestLifetime = lifetime;
        if (!managedRuntimeSnapshot.CodexSubscriptionEnabled)
        {
            CloseSubscriptionError(response, 404, "Codex subscription mode is not enabled.");
            return;
        }
        if (request.RemoteEndPoint is not { } peer || !IPAddress.IsLoopback(peer.Address)
            || request.LocalEndPoint is not { } local || !IPAddress.IsLoopback(local.Address)
            || request.Headers["Origin"] != null)
        {
            CloseSubscriptionError(response, 403, "Only local Codex clients are allowed.");
            return;
        }

        var url = request.Url!;
        var path = url.AbsolutePath[prefix.Length..];
        // Never resolve an arbitrary client path or provider URL against the authenticated origin.
        var supported = (request.HttpMethod, path, request.IsWebSocketRequest) switch
        {
            ("GET", "/models", false) => !request.HasEntityBody,
            ("POST", "/responses" or "/responses/compact", false) => true,
            ("GET", "/responses", true) => true,
            _ => false
        };
        if (!supported)
        {
            CloseSubscriptionError(response, 404, "Unsupported Codex subscription endpoint.");
            return;
        }
        if (!AuthenticationHeaderValue.TryParse(request.Headers["Authorization"], out var auth)
            || !auth.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(auth.Parameter) || auth.Parameter == "APIRELAY"
            || auth.Parameter.Contains(',') || auth.Parameter.StartsWith("sk-", StringComparison.OrdinalIgnoreCase))
        {
            CloseSubscriptionError(response, 401, "Sign in to Codex with ChatGPT to use subscription mode.");
            return;
        }

        try
        {
            var upstream = new Uri(CodexBackend + path + url.Query);
            AppendInternalLog($"Codex subscription {id} {request.HttpMethod} {path}");
            if (request.IsWebSocketRequest)
                await RelaySubscriptionWebSocketAsync(context, upstream, lifetime.Token);
            else
                await RelaySubscriptionHttpAsync(context, id, upstream, lifetime.Token);
        }
        catch (Exception ex)
        {
            // Exception messages can contain URL parameters or header values.
            AppendInternalLog($"Codex subscription {id} ended ({ex.GetType().Name}).");
            if (lifetime.IsCancellationRequested) response.Abort();
            else CloseSubscriptionError(response, 502, "Codex subscription transport failed.");
        }
    }

    private static void CloseSubscriptionError(HttpListenerResponse response, int statusCode, string message)
    {
        try
        {
            var error = BuildAuthErrorBody(message, "codex_subscription_error");
            response.StatusCode = statusCode;
            response.ContentType = "application/json";
            response.Close(error, true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or HttpListenerException or IOException)
        {
            response.Abort();
        }
    }

    private static readonly HashSet<string> SubscriptionHopHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Host", "Connection", "Keep-Alive", "Proxy-Connection", "Proxy-Authenticate", "Proxy-Authorization",
        "TE", "Trailer", "Transfer-Encoding", "Upgrade", "Content-Length", "Expect"
    };

    private static bool IsSubscriptionHopHeader(string name, string[] connection) =>
        SubscriptionHopHeaders.Contains(name) || name.StartsWith("Sec-WebSocket-", StringComparison.OrdinalIgnoreCase)
        || connection.Contains(name, StringComparer.OrdinalIgnoreCase);

    private static IEnumerable<KeyValuePair<string, string>> SubscriptionRequestHeaders(HttpListenerRequest request)
    {
        var connection = (request.Headers["Connection"] ?? "").Split(',', StringSplitOptions.TrimEntries);
        foreach (var name in request.Headers.AllKeys)
        {
            if (name == null || IsSubscriptionHopHeader(name, connection)
                || name.Equals("Cookie", StringComparison.OrdinalIgnoreCase)
                || name.Equals("X-Api-Key", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("X-Gateway-", StringComparison.OrdinalIgnoreCase)
                || (request.IsWebSocketRequest && (name.StartsWith("Content-", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("Accept-Encoding", StringComparison.OrdinalIgnoreCase)))) continue;
            if (request.Headers[name] is string value) yield return new(name, value);
        }
    }

    private static void CopySubscriptionResponseHeaders(HttpListenerResponse response,
        IEnumerable<KeyValuePair<string, IEnumerable<string>>> headers)
    {
        var connection = headers.Where(pair => pair.Key.Equals("Connection", StringComparison.OrdinalIgnoreCase))
            .SelectMany(pair => pair.Value).SelectMany(value => value.Split(',', StringSplitOptions.TrimEntries)).ToArray();
        foreach (var (name, values) in headers)
        {
            if (IsSubscriptionHopHeader(name, connection)
                || name.Equals("Location", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Set-Cookie", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Alt-Svc", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("Access-Control-", StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var value in values)
            {
                try { response.Headers.Add(name, value); }
                catch (ArgumentException) { /* HTTP.sys owns some response headers. */ }
            }
        }
    }

    private async Task RelaySubscriptionHttpAsync(HttpListenerContext context, string id, Uri upstream, CancellationToken token)
    {
        var request = context.Request;
        var response = context.Response;
        var isModelList = request.HttpMethod == "GET";
        // An HTTP.sys upload can otherwise remain blocked waiting for the next chunk after a mode switch.
        using var abortOnCancel = token.Register(response.Abort);
        var body = request.HasEntityBody ? new SubscriptionContent(request) : null;
        using var outgoing = new HttpRequestMessage(new HttpMethod(request.HttpMethod), upstream) { Content = body };
        foreach (var (name, value) in SubscriptionRequestHeaders(request))
            if (!outgoing.Headers.TryAddWithoutValidation(name, value))
                body?.Headers.TryAddWithoutValidation(name, value);

        var timer = Stopwatch.StartNew();
        using var reply = await subscriptionHttpClient.SendAsync(outgoing, HttpCompletionOption.ResponseHeadersRead, token);
        var model = ObserveSubscriptionRequest(id, body);
        var content = reply.Content;
        response.StatusCode = (int)reply.StatusCode;
        CopySubscriptionResponseHeaders(response, reply.Headers.Concat(content.Headers));
        if (reply.StatusCode is HttpStatusCode.NoContent or HttpStatusCode.NotModified)
        {
            response.Close();
            return;
        }
        if (content.Headers.ContentLength is long length) response.ContentLength64 = length;
        else response.SendChunked = true;

        var observer = isModelList ? null : new SubscriptionObserver(this, id, content.Headers);
        long? firstByteMs = null;
        try
        {
            await using var input = await content.ReadAsStreamAsync(token);
            var buffer = new byte[64 * 1024];
            int read;
            while ((read = await input.ReadAsync(buffer, token)) > 0)
            {
                firstByteMs ??= timer.ElapsedMilliseconds;
                await response.OutputStream.WriteAsync(buffer.AsMemory(0, read), token);
                await response.OutputStream.FlushAsync(token);
                observer?.Append(buffer, read);
            }
            response.Close();
        }
        catch when (firstByteMs.HasValue)
        {
            // A partial upstream response cannot be followed by a second HTTP status or a JSON error.
            response.Abort();
            AppendInternalLog($"Codex subscription {id} interrupted during transfer.");
            return;
        }
        if (observer != null)
        {
            var elapsed = timer.ElapsedMilliseconds;
            RecordSubscriptionRequest(upstream.AbsolutePath, (int)reply.StatusCode, observer.Finish(), elapsed,
                firstByteMs ?? elapsed, model);
        }
    }

    // Stream the original body even if it is compressed, invalid JSON, or larger than the observation limit.
    private sealed class SubscriptionContent(HttpListenerRequest request) : HttpContent
    {
        public SubscriptionCapture Copy { get; } = new();

        protected override bool TryComputeLength(out long length)
        {
            length = request.ContentLength64;
            return length >= 0;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken token)
        {
            var buffer = new byte[64 * 1024];
            int read;
            while ((read = await request.InputStream.ReadAsync(buffer, token)) > 0)
            {
                await stream.WriteAsync(buffer.AsMemory(0, read), token);
                Copy.Append(buffer, read);
            }
        }
    }
}
