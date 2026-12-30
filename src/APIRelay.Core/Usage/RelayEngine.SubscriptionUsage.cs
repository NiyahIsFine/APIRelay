using System.IO.Compression;
using System.Net.Http.Headers;
using System.Text;

namespace APIRelay;

internal sealed partial class RelayEngine
{
    // Never feed decoded bytes back into the transport. Cap both wire and inflated copies.
    private const int MaxObservationBytes = 8 * 1024 * 1024;

    private sealed class SubscriptionCapture
    {
        private MemoryStream? bytes = new();

        public void Append(byte[] buffer, int count)
        {
            if (bytes == null) return;
            if (bytes.Length + count > MaxObservationBytes) bytes = null;
            else bytes.Write(buffer, 0, count);
        }

        public byte[]? Decode(string encoding)
        {
            if (bytes == null || bytes.Length == 0) return null;
            if (encoding is "" or "identity") return bytes.ToArray();
            bytes.Position = 0;
            using Stream? decoder = encoding switch
            {
                "zstd" => new ZstdSharp.DecompressionStream(bytes),
                "gzip" => new GZipStream(bytes, CompressionMode.Decompress),
                "deflate" => new ZLibStream(bytes, CompressionMode.Decompress),
                "br" => new BrotliStream(bytes, CompressionMode.Decompress),
                _ => null
            };
            if (decoder == null) return null;
            using var decoded = new MemoryStream();
            var chunk = new byte[64 * 1024];
            int read;
            while ((read = decoder.Read(chunk)) != 0)
            {
                if (decoded.Length + read > MaxObservationBytes) return null;
                decoded.Write(chunk, 0, read);
            }
            return decoded.ToArray();
        }
    }

    private static string SubscriptionEncoding(HttpContentHeaders headers) =>
        string.Join(",", headers.ContentEncoding).ToLowerInvariant();

    private string ObserveSubscriptionRequest(string id, SubscriptionContent? content)
    {
        if (content == null) return "";
        try
        {
            var bytes = content.Copy.Decode(SubscriptionEncoding(content.Headers));
            if (bytes == null) return "";
            if (TraceEnabled) AppendProtocolLog(id, ProtocolTraceDirection.ClientToTool, ApiRouteKind.Responses, bytes);
            return ExtractRequestModel(bytes);
        }
        catch (Exception)
        {
            AppendInternalLog($"Codex subscription {id} request observation skipped.");
            return "";
        }
    }

    private sealed class SubscriptionObserver
    {
        private readonly RelayEngine owner;
        private readonly string id;
        private readonly string encoding;
        private readonly bool isStream;
        private readonly StreamingProtocolTraceAccumulator? events;
        private readonly SubscriptionCapture? capture;
        private UsageInfo usage = UsageInfo.Empty;
        private int bytesWithoutEvent;
        private bool skipped;

        public SubscriptionObserver(RelayEngine owner, string id, HttpContentHeaders headers)
        {
            this.owner = owner;
            this.id = id;
            encoding = SubscriptionEncoding(headers);
            isStream = IsEventStream(headers.ContentType?.MediaType);
            if (isStream && encoding is "" or "identity")
                events = new StreamingProtocolTraceAccumulator(Encoding.UTF8, OnEvent);
            else capture = new SubscriptionCapture();
        }

        private void OnEvent(string data)
        {
            bytesWithoutEvent = 0;
            if (owner.TraceEnabled) owner.AppendProtocolLog(id, ProtocolTraceDirection.ServerToTool, ApiRouteKind.Responses, data);
            // The SSE accumulator also emits control lines and keep-alive comments.
            if (data.AsSpan().TrimStart().StartsWith("{", StringComparison.Ordinal))
                usage = MergeUsage(usage, ExtractUsageFromEventData(data));
        }

        public void Append(byte[] bytes, int count)
        {
            if (skipped) return;
            try
            {
                if (events == null) capture!.Append(bytes, count);
                else if ((bytesWithoutEvent += count) <= MaxObservationBytes) events.AppendBytes(bytes, count);
                else skipped = true;
            }
            catch (Exception) { skipped = true; }
        }

        public UsageInfo Finish()
        {
            if (skipped) return usage;
            try
            {
                if (events != null) events.Complete();
                else if (capture!.Decode(encoding) is { } data)
                {
                    if (isStream)
                    {
                        var decoded = new StreamingProtocolTraceAccumulator(Encoding.UTF8, OnEvent);
                        decoded.AppendBytes(data, data.Length);
                        decoded.Complete();
                    }
                    else OnEvent(Encoding.UTF8.GetString(data));
                }
            }
            catch (Exception) { owner.AppendInternalLog($"Codex subscription {id} response observation skipped."); }
            return usage;
        }
    }

    private void RecordSubscriptionRequest(string path, int statusCode, UsageInfo usage, long elapsedMs,
        long firstResponseMs, string model)
    {
        try
        {
            // Keep the original request model for pricing when the server returns a dated snapshot.
            var recordedModel = string.IsNullOrWhiteSpace(model) ? usage.Model : model;
            AddUsageRecord(path, statusCode, usage, elapsedMs, firstResponseMs, recordedModel,
                "Codex · ChatGPT", true);
            TryBeginInvoke(() => AppendLog($"Codex · ChatGPT {BuildResponseSummary(statusCode, usage, elapsedMs)}", true));
        }
        catch (Exception) { AppendInternalLog("Codex subscription usage could not be recorded."); }
    }
}
