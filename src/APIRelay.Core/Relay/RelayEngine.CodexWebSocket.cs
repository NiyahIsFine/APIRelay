using System.Diagnostics;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace APIRelay;

internal sealed partial class RelayEngine
{
    private async Task RelaySubscriptionWebSocketAsync(HttpListenerContext context, Uri upstream, CancellationToken cancellationToken)
    {
        // The subscription router has already pinned the HTTPS destination. The two
        // WebSocket connections negotiate their own upgrade keys and framing.
        using var server = new ClientWebSocket();
        foreach (var (name, value) in SubscriptionRequestHeaders(context.Request))
            server.Options.SetRequestHeader(name, value);
        if (context.Request.Headers["Sec-WebSocket-Protocol"] is { } protocols)
            foreach (var protocol in protocols.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                server.Options.AddSubProtocol(protocol);

        var handshake = new SubscriptionHandshake(subscriptionHttpClient, context.Response);
        using var invoker = new HttpMessageInvoker(handshake);
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            try
            {
                var target = new UriBuilder(upstream) { Scheme = Uri.UriSchemeWss }.Uri;
                await server.ConnectAsync(target, invoker, timeout.Token);
            }
            catch (WebSocketException) when (handshake.Rejected)
            {
                return;
            }
        }

        using var client = (await context.AcceptWebSocketAsync(server.SubProtocol)).WebSocket;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var abortServer = lifetime.Token.Register(server.Abort);
        using var abortClient = lifetime.Token.Register(client.Abort);
        var observer = new SubscriptionSocketObserver(this, upstream.AbsolutePath);
        var outgoing = PumpSubscriptionSocketAsync(client, server, observer, true, lifetime);
        var incoming = PumpSubscriptionSocketAsync(server, client, observer, false, lifetime);
        var first = await Task.WhenAny(outgoing, incoming);
        if (!first.IsCompletedSuccessfully) lifetime.Cancel();
        try { await Task.WhenAll(outgoing, incoming); }
        catch (Exception ex) when (lifetime.IsCancellationRequested || ex is WebSocketException or IOException)
        {
            // Upgraded sockets cannot accept an HTTP error. Do not log handshake details.
        }
    }

    // ClientWebSocket discards the body of a failed handshake. Relay upstream errors
    // (especially 401 and 429) while the downstream connection is still ordinary HTTP.
    private sealed class SubscriptionHandshake(HttpClient client, HttpListenerResponse local) : HttpMessageHandler
    {
        public bool Rejected { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var reply = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            try
            {
                if (reply.StatusCode == HttpStatusCode.SwitchingProtocols)
                    CopySubscriptionResponseHeaders(local, reply.Headers);
                else if ((int)reply.StatusCode >= 300)
                {
                    local.StatusCode = (int)reply.StatusCode;
                    CopySubscriptionResponseHeaders(local, reply.Headers.Concat(reply.Content.Headers));
                    if (reply.Content.Headers.ContentLength is long length) local.ContentLength64 = length;
                    else local.SendChunked = true;
                    await reply.Content.CopyToAsync(local.OutputStream, token);
                    local.Close();
                    Rejected = true;
                }
                return reply;
            }
            catch
            {
                reply.Dispose();
                throw;
            }
        }
    }

    private static async Task PumpSubscriptionSocketAsync(WebSocket source, WebSocket destination,
        SubscriptionSocketObserver observer, bool toServer, CancellationTokenSource lifetime)
    {
        var buffer = new byte[32 * 1024];
        using var message = new MemoryStream();
        var skip = false;
        while (true)
        {
            var part = await source.ReceiveAsync(buffer.AsMemory(), lifetime.Token);
            if (part.MessageType == WebSocketMessageType.Close)
            {
                // Give the other pump time to propagate the peer's closing frame.
                lifetime.CancelAfter(TimeSpan.FromSeconds(3));
                if (destination.State is WebSocketState.Open or WebSocketState.CloseReceived)
                    await destination.CloseOutputAsync(source.CloseStatus ?? WebSocketCloseStatus.Empty,
                        source.CloseStatusDescription, lifetime.Token);
                return;
            }

            // Only the observation copy is bounded. Even very large or malformed
            // messages pass through fragment by fragment without reserialization.
            if (part.MessageType == WebSocketMessageType.Text)
            {
                skip |= message.Length + part.Count > MaxObservationBytes;
                if (!skip) message.Write(buffer, 0, part.Count);
                if (part.EndOfMessage)
                {
                    if (!skip) observer.Observe(message.GetBuffer().AsMemory(0, (int)message.Length), toServer);
                    message.SetLength(0);
                    if (message.Capacity > 64 * 1024) message.Capacity = 0;
                    skip = false;
                }
            }
            await destination.SendAsync(buffer.AsMemory(0, part.Count), part.MessageType, part.EndOfMessage, lifetime.Token);
        }
    }

    // A reusable Responses socket can carry many sequential response.create requests.
    private sealed class SubscriptionSocketObserver(RelayEngine owner, string path)
    {
        private readonly Stopwatch timer = new();
        private string requestId = string.Empty;
        private string model = string.Empty;
        private long? firstResponseMs;
        private UsageInfo usage = UsageInfo.Empty;

        public void Observe(ReadOnlyMemory<byte> message, bool toServer)
        {
            try
            {
                using var document = JsonDocument.Parse(message);
                var root = document.RootElement;
                var type = ReadString(root, "type");
                lock (timer)
                {
                    // A large request can exceed the capture limit. Its server-side
                    // response.created still allows usage to be counted.
                    if (toServer ? type == "response.create" : !timer.IsRunning && type == "response.created")
                    {
                        requestId = Guid.NewGuid().ToString("N")[..8];
                        model = ReadString(root, "model");
                        if (model.Length == 0 && root.TryGetProperty("response", out var response))
                            model = ReadString(response, "model");
                        usage = UsageInfo.Empty;
                        firstResponseMs = null;
                        timer.Restart();
                    }
                    if (!timer.IsRunning) return;
                    if (owner.TraceEnabled)
                        owner.AppendProtocolLog(requestId, toServer ? ProtocolTraceDirection.ClientToTool : ProtocolTraceDirection.ServerToTool,
                            ApiRouteKind.Responses, Encoding.UTF8.GetString(message.Span));
                    if (toServer) return;
                    firstResponseMs ??= timer.ElapsedMilliseconds;
                    if (TryReadUsage(root, out var next)) usage = MergeUsage(usage, next);
                    var status = type switch
                    {
                        "response.completed" or "response.done" => 200,
                        "response.incomplete" => 206,
                        "response.cancelled" or "response.canceled" => 499,
                        "error" or "response.failed" => 502,
                        _ => 0
                    };
                    if (status == 0) return;
                    timer.Stop();
                    owner.RecordSubscriptionRequest(path, status, usage, timer.ElapsedMilliseconds, firstResponseMs.Value, model);
                }
            }
            catch (Exception)
            {
                // Invalid telemetry or a failed record write must not interrupt forwarding.
            }
        }
    }
}
