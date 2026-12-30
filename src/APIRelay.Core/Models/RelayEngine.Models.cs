using System.Diagnostics;
using System.ComponentModel;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Nodes;

namespace APIRelay
{
    internal enum AppLanguage
    {
        English,
        Chinese
    }

    internal sealed partial class RelayEngine
    {
        private sealed record UsageInfo(int PromptTokens, int CompletionTokens, int CachedTokens, int CacheCreationTokens, int TotalTokens, string Model, bool CacheTokensSeparateFromInput)
        {
            public static UsageInfo Empty { get; } = new(0, 0, 0, 0, 0, string.Empty, false);
        }

        private sealed class StreamingProgressLogger
        {
            private readonly RelayEngine owner;
            private readonly string requestId;
            private readonly string mode;
            private readonly Stopwatch stopwatch;
            private long lastLogMs;
            private long lastLogProviderBytes;

            public StreamingProgressLogger(RelayEngine owner, string requestId, string mode, Stopwatch stopwatch)
            {
                this.owner = owner;
                this.requestId = requestId;
                this.mode = mode;
                this.stopwatch = stopwatch;
            }

            public void Report(long providerBytes, long clientBytes, bool force)
            {
                var elapsedMs = stopwatch.ElapsedMilliseconds;
                var elapsedSinceLastLogMs = elapsedMs - lastLogMs;
                var bytesSinceLastLog = providerBytes - lastLogProviderBytes;
                if (!force && elapsedSinceLastLogMs < StreamingProgressLogIntervalMs && bytesSinceLastLog < StreamingProgressLogBytes)
                {
                    return;
                }

                lastLogMs = elapsedMs;
                lastLogProviderBytes = providerBytes;
                owner.AppendInternalLog($"Request {requestId} streaming progress. Mode={mode}; ProviderBytes={providerBytes}; ClientBytes={clientBytes}; SinceLastLogMs={elapsedSinceLastLogMs}; ElapsedMs={elapsedMs}");
            }
        }

        internal sealed class RequestRecord
        {
            public DateTime Timestamp { get; set; }
            public bool IsCodexSubscription { get; set; }
            public string Model { get; set; } = string.Empty;
            public string Path { get; set; } = string.Empty;
            public string Summary { get; set; } = string.Empty;
            public int StatusCode { get; set; }
            public int PromptTokens { get; set; }
            public int CompletionTokens { get; set; }
            public int CachedTokens { get; set; }
            public int CacheCreationTokens { get; set; }
            public bool CacheTokensSeparateFromInput { get; set; }
            public int TotalTokens { get; set; }
            public decimal? Cost { get; set; }
            public long ElapsedMs { get; set; }
            public long FirstResponseMs { get; set; }
        }

        private sealed record RelayConfig(Uri LocalUri);

        private sealed record RelayRoute(
            ApiRouteKind ToProtocol,
            ApiRouteKind FromProtocol,
            bool IsManagedTool = false,
            ManagedRuntimeRoute? ManagedRoute = null,
            int ProviderId = 0,
            string? OriginalModelId = null,
            bool IsAggregate = false);

        private sealed record ClientResponseBody(byte[] Body, string? ContentType);

        private sealed record StreamingRelayResult(long FirstByteMs, UsageInfo Usage, long ProviderBytes, long ClientBytes);

        private sealed record ProtocolRequest(
            string Model,
            JsonElement Messages,
            JsonElement? System,
            JsonElement? Input,
            JsonElement? Tools,
            int MaxTokens,
            bool? Stream,
            JsonElement? Temperature,
            JsonElement? TopP);

        private sealed record ProtocolResponse(string Id, string Model, string Content, string FinishReason, UsageInfo Usage, string? Error = null);

        internal sealed record ModelListItem(string Id, string DisplayName, long? Created);

        private sealed class StreamingProtocolConversionState
        {
            private readonly Dictionary<int, ToolCallStreamState> toolCallsByAnthropicIndex = new();

            public StreamingProtocolConversionState(string model, byte[]? requestBody = null)
            {
                Model = model;
                AnthropicTools = requestBody == null ? new AnthropicToolMap(null) : ReadAnthropicToolMap(requestBody);
            }

            public AnthropicToolMap AnthropicTools { get; }
            public bool ProviderCompleted { get; set; }
            public bool TerminalSent { get; set; }
            public JsonObject? ErrorObject { get; set; }
            public int NextResponsesOutputIndex { get; set; }
            public int ResponsesTextOutputIndex { get; set; } = -1;
            public SortedDictionary<int, JsonObject> ServerOutputs { get; } = new();
            public Dictionary<int, JsonObject> SearchBlocks { get; } = new();
            public Dictionary<int, StringBuilder> SearchArguments { get; } = new();
            public int NextSequenceNumber { get; set; }
            public Dictionary<int, int> TextBlockStarts { get; } = new();
            public Dictionary<int, JsonArray> TextBlockCitations { get; } = new();
            public JsonArray ResponseAnnotations { get; } = [];
            public string Id { get; set; } = string.Empty;
            public string Model { get; set; }
            public bool Created { get; set; }
            public bool OpenAiRoleSent { get; set; }
            public string FinishReason { get; set; } = "stop";
            public string? ErrorMessage { get; set; }
            public UsageInfo Usage { get; set; } = UsageInfo.Empty;
            public string ResponsesTextItemId { get; } = "msg_" + Guid.NewGuid().ToString("N");
            public StringBuilder ResponsesText { get; } = new();
            public bool ResponsesTextStarted { get; set; }
            public IEnumerable<ToolCallStreamState> ToolCalls => toolCallsByAnthropicIndex.Values.OrderBy(toolCall => toolCall.OpenAiIndex);

            public ToolCallStreamState GetOrCreateToolCall(int anthropicIndex, string id, string name)
            {
                if (toolCallsByAnthropicIndex.TryGetValue(anthropicIndex, out var existing))
                {
                    if (!string.IsNullOrWhiteSpace(id))
                    {
                        existing.Id = id;
                    }

                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        existing.Name = name;
                    }

                    return existing;
                }

                var toolCall = new ToolCallStreamState(toolCallsByAnthropicIndex.Count, id, name);
                toolCallsByAnthropicIndex[anthropicIndex] = toolCall;
                return toolCall;
            }

            public bool TryGetToolCall(int anthropicIndex, out ToolCallStreamState toolCall)
            {
                return toolCallsByAnthropicIndex.TryGetValue(anthropicIndex, out toolCall!);
            }
        }

        private sealed class ToolCallStreamState(int openAiIndex, string id, string name)
        {
            public int OpenAiIndex { get; } = openAiIndex;
            public string Id { get; set; } = id;
            public string Name { get; set; } = name;
            public AnthropicToolBinding? Binding { get; set; }
            public int ResponsesOutputIndex { get; set; } = -1;
            public bool CustomInputSent { get; set; }
            public bool WrappedArgumentsSent { get; set; }
            public bool Closed { get; set; }
            public bool HasArgumentsDelta { get; set; }
            public string ResponsesItemId { get; } = "fc_" + Guid.NewGuid().ToString("N");
            public StringBuilder Arguments { get; } = new();
        }

        private sealed class StreamingUsageAccumulator
        {
            private readonly Decoder decoder;
            private readonly char[] charBuffer = new char[81920];
            private readonly StringBuilder lineBuffer = new();
            private readonly StringBuilder eventData = new();

            public StreamingUsageAccumulator(Encoding encoding)
            {
                decoder = encoding.GetDecoder();
            }

            public UsageInfo Usage { get; private set; } = UsageInfo.Empty;

            public void AppendBytes(byte[] buffer, int length)
            {
                var completed = false;
                var bytesUsedTotal = 0;

                while (!completed && bytesUsedTotal < length)
                {
                    decoder.Convert(
                        buffer,
                        bytesUsedTotal,
                        length - bytesUsedTotal,
                        charBuffer,
                        0,
                        charBuffer.Length,
                        false,
                        out var bytesUsed,
                        out var charsUsed,
                        out completed);

                    bytesUsedTotal += bytesUsed;
                    AppendChars(charBuffer.AsSpan(0, charsUsed));
                }
            }

            public void AppendLine(string line)
            {
                ProcessLine(line.TrimEnd('\r'));
            }

            public void Complete()
            {
                if (lineBuffer.Length > 0)
                {
                    ProcessLine(lineBuffer.ToString().TrimEnd('\r'));
                    lineBuffer.Clear();
                }

                FlushEventData();
            }

            private void AppendChars(ReadOnlySpan<char> chars)
            {
                foreach (var character in chars)
                {
                    if (character == '\n')
                    {
                        ProcessLine(lineBuffer.ToString().TrimEnd('\r'));
                        lineBuffer.Clear();
                        continue;
                    }

                    lineBuffer.Append(character);
                }
            }

            private void ProcessLine(string line)
            {
                var trimmedLine = line.Trim();
                if (trimmedLine.Length == 0)
                {
                    FlushEventData();
                    return;
                }

                if (!trimmedLine.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                eventData.AppendLine(trimmedLine[5..].TrimStart());
            }

            private void FlushEventData()
            {
                if (eventData.Length == 0)
                {
                    return;
                }

                Usage = MergeUsage(Usage, ExtractUsageFromEventData(eventData.ToString()));
                eventData.Clear();
            }
        }

        private sealed class StreamingProtocolTraceAccumulator
        {
            private readonly Decoder decoder;
            private readonly Action<string> appendEvent;
            private readonly char[] charBuffer = new char[81920];
            private readonly StringBuilder lineBuffer = new();
            private readonly StringBuilder eventData = new();
            private readonly StringBuilder rawData = new();

            public StreamingProtocolTraceAccumulator(Encoding encoding, Action<string> appendEvent)
            {
                decoder = encoding.GetDecoder();
                this.appendEvent = appendEvent;
            }

            public void AppendBytes(byte[] buffer, int length)
            {
                var completed = false;
                var bytesUsedTotal = 0;

                while (!completed && bytesUsedTotal < length)
                {
                    decoder.Convert(
                        buffer,
                        bytesUsedTotal,
                        length - bytesUsedTotal,
                        charBuffer,
                        0,
                        charBuffer.Length,
                        false,
                        out var bytesUsed,
                        out var charsUsed,
                        out completed);

                    bytesUsedTotal += bytesUsed;
                    AppendChars(charBuffer.AsSpan(0, charsUsed));
                }
            }

            public void Complete()
            {
                if (lineBuffer.Length > 0)
                {
                    ProcessLine(lineBuffer.ToString().TrimEnd('\r'));
                    lineBuffer.Clear();
                }

                FlushEventData();
            }

            private void AppendChars(ReadOnlySpan<char> chars)
            {
                foreach (var character in chars)
                {
                    if (character == '\n')
                    {
                        ProcessLine(lineBuffer.ToString().TrimEnd('\r'));
                        lineBuffer.Clear();
                        continue;
                    }

                    lineBuffer.Append(character);
                }
            }

            private void ProcessLine(string line)
            {
                var trimmedLine = line.Trim();
                if (trimmedLine.Length == 0)
                {
                    FlushEventData();
                    return;
                }

                if (trimmedLine.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                {
                    eventData.AppendLine(trimmedLine[5..].TrimStart());
                    return;
                }

                rawData.AppendLine(line);
            }

            private void FlushEventData()
            {
                if (eventData.Length > 0)
                {
                    appendEvent(eventData.ToString());
                    eventData.Clear();
                }

                if (rawData.Length == 0)
                {
                    return;
                }

                appendEvent(rawData.ToString());
                rawData.Clear();
            }
        }

        internal enum ApiRouteKind
        {
            Responses,
            ChatCompletions,
            AnthropicMessages
        }

        internal enum ProviderType
        {
            OpenAICompatible,
            Anthropic
        }

        internal enum ManagedToolKind
        {
            Claude,
            Codex
        }

        private enum ProtocolTraceDirection
        {
            ClientToTool,
            ToolToServer,
            ServerToTool,
            ToolToClient
        }

        internal sealed class RelaySettings
        {
            public string LocalUrl { get; set; } = string.Empty;
            public string Language { get; set; } = AppLanguage.English.ToString();
            public string ProviderUrl { get; set; } = string.Empty;
            public string ApiKey { get; set; } = string.Empty;
            public string ProviderType { get; set; } = string.Empty;
            public string AnthropicVersion { get; set; } = "2023-06-01";
            public int ProviderConfigVersion { get; set; }
            public bool AutoStartRelay { get; set; }
            public bool RelayShouldRun { get; set; }
            public bool ResumeOnLaunch { get; set; } = true;
            public bool StartOnLogin { get; set; }
            public bool ProtocolTraceVisible { get; set; }
            public bool UsageBubbleVisible { get; set; } = true;
            public string Theme { get; set; } = "Dark";
            public int? UsageBubbleLocationX { get; set; }
            public int? UsageBubbleLocationY { get; set; }
            public List<ProviderEndpointConfig> ProviderConfigs { get; set; } = new();
            public List<RegisteredModelConfig> RegisteredModels { get; set; } = new();
            public ToolConfigurationSettings ToolConfiguration { get; set; } = new();
            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
            public List<ModelCostConfig>? ModelCosts { get; set; }
        }

        internal abstract class ProviderModel
        {
            public int ProviderId { get; set; }
            public ApiRouteKind Protocol { get; set; }
            public string ModelId { get; set; } = string.Empty;
            public string DisplayName { get; set; } = string.Empty;
            [JsonIgnore] public string ProviderName { get; set; } = "";
            [JsonIgnore] public string ProviderLabel => $"{ProviderName} · #{ProviderId}";
            [JsonIgnore] public string ProtocolLabel => ProtocolName(Protocol);
            [JsonIgnore] public string DisplayLabel => FormatModelName(ModelId, DisplayName, ProviderName);
            [JsonIgnore] public string Alias => CreateManagedModelAlias(Protocol, ModelId, ProviderId);
        }

        internal sealed class RegisteredModelConfig : ProviderModel
        {
            public DateTime RegisteredAtUtc { get; set; }
        }

        internal sealed class ToolConfigurationSettings
        {
            public ManagedModelIdMode ModelIdMode { get; set; } = ManagedModelIdMode.ProtocolAlias;
            public ClaudeToolSettings Claude { get; set; } = new();
            public CodexToolSettings Codex { get; set; } = new();
        }

        internal enum ManagedModelIdMode
        {
            ProtocolAlias,
            OriginalId
        }

        internal sealed class ClaudeToolSettings
        {
            public string HaikuModelAlias { get; set; } = string.Empty;
            public string SonnetModelAlias { get; set; } = string.Empty;
            public string OpusModelAlias { get; set; } = string.Empty;
            public bool EnableToolSearch { get; set; }
            public bool UseMaximumEffort { get; set; }
            public bool Enabled { get; set; }
        }

        internal sealed class CodexToolSettings
        {
            public bool SubscriptionMode { get; set; }
            public string ModelAlias { get; set; } = string.Empty;
            public string ReasoningEffort { get; set; } = string.Empty;
            public bool PreserveAccountLogin { get; set; } = true;
            public List<CodexCandidate> Candidates { get; set; } = new();
            public long? ModelContextWindow { get; set; }
            public long? ModelAutoCompactTokenLimit { get; set; }
            public bool Enabled { get; set; }

            public CodexToolSettings Clone() => new()
            {
                SubscriptionMode = SubscriptionMode,
                ModelAlias = ModelAlias,
                ReasoningEffort = ReasoningEffort,
                PreserveAccountLogin = PreserveAccountLogin,
                Candidates = Candidates.Select(c => c.Clone()).ToList(),
                ModelContextWindow = ModelContextWindow,
                ModelAutoCompactTokenLimit = ModelAutoCompactTokenLimit,
                Enabled = Enabled
            };

            public void Normalize()
            {
                Candidates = (Candidates ?? new()).Where(c => c != null && Enum.IsDefined(c.Protocol) && !string.IsNullOrWhiteSpace(c.ModelId))
                    .DistinctBy(c => (c.ProviderId, c.ModelId)).ToList();
                foreach (var candidate in Candidates)
                {
                    candidate.Normalize();
                }
                var selected = Candidates.FirstOrDefault(c => c.Alias == ModelAlias);
                if (selected == null)
                {
                    selected = Candidates.FirstOrDefault();
                    ModelAlias = selected?.Alias ?? "";
                    if (selected == null && !SubscriptionMode) Enabled = false;
                }
                if (!ReasoningEfforts.TryParse(ReasoningEffort, out var effort) || selected?.SupportedEfforts.Contains(effort) != true)
                    ReasoningEffort = "";
                else ReasoningEffort = effort.ToWire();
                if (ModelContextWindow <= 0) ModelContextWindow = null;
                if (ModelAutoCompactTokenLimit <= 0) ModelAutoCompactTokenLimit = null;
            }
        }

        internal sealed class CodexCandidate : ProviderModel
        {
            public long? ContextWindow { get; set; }
            public long? MaxInputTokens { get; set; }
            public long? MaxOutputTokens { get; set; }
            public List<ReasoningEffort> SupportedEfforts { get; set; } = new();
            public ReasoningEffort? DefaultEffort { get; set; }
            public string MetadataSource { get; set; } = "";
            public string ModelDescription { get; set; } = "";
            public CodexModelCapabilities Capabilities { get; set; } = new();
            public bool ContextIsManual { get; set; }
            public bool InputLimitIsManual { get; set; }
            public bool OutputLimitIsManual { get; set; }
            public bool EffortsAreManual { get; set; }
            public CodexCandidate Clone() => new()
            {
                ProviderId = ProviderId,
                ProviderName = ProviderName,
                Protocol = Protocol,
                ModelId = ModelId,
                DisplayName = DisplayName,
                ContextWindow = ContextWindow,
                MaxInputTokens = MaxInputTokens,
                MaxOutputTokens = MaxOutputTokens,
                SupportedEfforts = SupportedEfforts.ToList(),
                DefaultEffort = DefaultEffort,
                MetadataSource = MetadataSource,
                ModelDescription = ModelDescription,
                Capabilities = (Capabilities ?? new()).Clone(),
                ContextIsManual = ContextIsManual,
                InputLimitIsManual = InputLimitIsManual,
                OutputLimitIsManual = OutputLimitIsManual,
                EffortsAreManual = EffortsAreManual
            };

            public ReasoningEffort? ResolveDefaultEffort()
            {
                if (DefaultEffort is { } selected && SupportedEfforts.Contains(selected) && Enum.IsDefined(selected)) return selected;
                if (SupportedEfforts.Contains(APIRelay.ReasoningEffort.High)) return APIRelay.ReasoningEffort.High;
                return SupportedEfforts.Where(Enum.IsDefined).Order().Select(e => (ReasoningEffort?)e).FirstOrDefault();
            }

            public long? ResolveInputContextWindow()
            {
                var context = ContextWindow is > 0 ? ContextWindow : null;
                // The default output budget and the input must fit in the same context.
                if (context is > 0 && MaxOutputTokens is > 0 && MaxOutputTokens < context)
                    context -= MaxOutputTokens;
                return (context, MaxInputTokens) switch
                {
                    (> 0, > 0) => Math.Min(context.Value, MaxInputTokens.Value),
                    (> 0, _) => context,
                    (_, > 0) => MaxInputTokens,
                    _ => null
                };
            }

            public void Normalize()
            {
                Capabilities ??= new();
                Capabilities.Normalize();
                SupportedEfforts = (SupportedEfforts ?? []).Where(Enum.IsDefined).Distinct().Order().ToList();
                if (DefaultEffort is { } effort && !SupportedEfforts.Contains(effort)) DefaultEffort = null;
                if (ContextWindow <= 0) ContextWindow = null;
                if (MaxInputTokens <= 0) MaxInputTokens = null;
                if (MaxOutputTokens <= 0) MaxOutputTokens = null;
            }

            public void FillMissingMetadata(CodexModelMetadata metadata)
            {
                if (!ContextIsManual && metadata.ContextWindow is > 0)
                {
                    ContextWindow = metadata.ContextWindow;
                }
                if (!InputLimitIsManual && metadata.MaxInputTokens is > 0)
                    MaxInputTokens = metadata.MaxInputTokens;
                if (!OutputLimitIsManual && metadata.MaxOutputTokens is > 0)
                    MaxOutputTokens = metadata.MaxOutputTokens;
                if (!EffortsAreManual && SupportedEfforts.Count == 0 && metadata.Efforts.Length > 0)
                {
                    SupportedEfforts = metadata.Efforts.ToList();
                }
                if (!string.IsNullOrWhiteSpace(metadata.Source))
                {
                    Capabilities = metadata.Capabilities.Clone();
                    ModelDescription = metadata.Description;
                    MetadataSource = metadata.Source;
                }
                Normalize();
            }
        }

        private sealed record ManagedRuntimeRoute(
            string Alias,
            ApiRouteKind Protocol,
            string ModelId,
            int ProviderId,
            Uri ProviderUri,
            string ApiKey,
            string AnthropicVersion)
        {
            public IReadOnlyCollection<ReasoningEffort>? CodexEfforts { get; init; }
            public long? CodexMaxOutputTokens { get; init; }
            public bool ClaudeAllowed { get; init; }
            public bool CodexAllowed { get; init; }
        }

        private sealed record ManagedProviderEndpoint(int ProviderId, Uri ProviderUri, string ApiKey, string AnthropicVersion);

        private sealed record ManagedProviderBinding(ManagedProviderEndpoint? Endpoint, string Error);

        private sealed class ManagedRuntimeSnapshot
        {
            public ManagedModelIdMode ModelIdMode { get; init; }
            public bool ClaudeEnabled { get; init; }
            public bool CodexEnabled { get; init; }
            public bool CodexSubscriptionEnabled { get; init; }
            public IReadOnlyDictionary<string, ManagedRuntimeRoute> AliasRoutes { get; init; } = new Dictionary<string, ManagedRuntimeRoute>(StringComparer.Ordinal);
            public IReadOnlyDictionary<string, ManagedRuntimeRoute> ClaudeModels { get; init; } = new Dictionary<string, ManagedRuntimeRoute>(StringComparer.Ordinal);
            public IReadOnlyDictionary<string, ManagedRuntimeRoute> CodexModels { get; init; } = new Dictionary<string, ManagedRuntimeRoute>(StringComparer.Ordinal);
            public IReadOnlyDictionary<ApiRouteKind, ManagedProviderBinding> FallbackProviders { get; init; } = new Dictionary<ApiRouteKind, ManagedProviderBinding>();
        }

        internal sealed class ManagedConfigurationApplyState
        {
            public ManagedToolKind Tool { get; set; }
            public string TargetPath { get; set; } = string.Empty;
            public string BackupPath { get; set; } = string.Empty;
            public bool TargetOriginallyExisted { get; set; }
            public bool RestoreCompleted { get; set; }
            public DateTime AppliedAtUtc { get; set; }
            public string? CatalogPath { get; set; }
            public string? CatalogBackupPath { get; set; }
            public bool CatalogOriginallyExisted { get; set; }
        }

        private sealed class ProtectedProviderSecret
        {
            public int ProviderId { get; set; }
            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
            public ApiRouteKind? Protocol { get; set; }
            public string ProtectedValue { get; set; } = string.Empty;
        }

        internal sealed class ProviderEndpointConfig
        {
            public int ProviderId { get; set; }
            public string Name { get; set; } = "";
            [JsonIgnore] public string Label => $"{Name} · #{ProviderId} · {ProtocolName(RouteKind)}";
            public ApiRouteKind RouteKind { get; set; }
            public ProviderType ProviderType { get; set; }
            public string ProviderUrl { get; set; } = string.Empty;
            public string ModelListUrl { get; set; } = string.Empty;
            public bool ModelListUrlOverridden { get; set; }
            public string AnthropicVersion { get; set; } = "2023-06-01";
        }

        internal sealed class ModelCostConfig : INotifyPropertyChanged
        {
            private string modelName = string.Empty;
            private decimal inputCostPerMillion, outputCostPerMillion, cacheHitCostPerMillion, cacheCreationCostPerMillion;
            private bool overwrite, referencePrice;
            public event PropertyChangedEventHandler? PropertyChanged;
            public string ModelName { get => modelName; set => SetValue(ref modelName, value); }
            public decimal InputCostPerMillion { get => inputCostPerMillion; set => SetValue(ref inputCostPerMillion, value); }
            public decimal OutputCostPerMillion { get => outputCostPerMillion; set => SetValue(ref outputCostPerMillion, value); }
            public decimal CacheHitCostPerMillion { get => cacheHitCostPerMillion; set => SetValue(ref cacheHitCostPerMillion, value); }
            public decimal CacheCreationCostPerMillion { get => cacheCreationCostPerMillion; set => SetValue(ref cacheCreationCostPerMillion, value); }
            public bool Overwrite { get => overwrite; set => SetValue(ref overwrite, value); }
            public bool ReferencePrice { get => referencePrice; set => SetValue(ref referencePrice, value); }
            private void SetValue<T>(ref T field, T value, [CallerMemberName] string? name = null)
            {
                if (EqualityComparer<T>.Default.Equals(field, value)) return;
                field = value;
                PropertyChanged?.Invoke(this, new(name));
            }
        }
    }
}
