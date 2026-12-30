using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;

namespace APIRelay;

internal sealed partial class RelayEngine : IAsyncDisposable
{
    private static readonly HttpClient HttpClient = new(new HttpClientHandler
    {
        AutomaticDecompression = DecompressionMethods.All
    });

    private readonly string settingsPath;
    private readonly string modelCostsPath;
    private readonly string secretsPath;
    private readonly string logsDirectory;
    private readonly string recordsDirectory;
    private readonly string internalLogPath;
    private readonly string protocolLogPath;
    private readonly string managedConfigDirectory;
    private readonly string claudeHome;
    private readonly string codexHome;
    private readonly object internalLogLock = new();
    private readonly object protocolLogLock = new();
    private readonly object recordsLock = new();
    private readonly SemaphoreSlim lifecycle = new(1, 1);
    private readonly ConcurrentDictionary<long, Task> requests = new();
    private long requestSequence;
    private readonly List<ModelCostConfig> modelCosts = [];
    private volatile List<RegisteredModelConfig> registeredModels = [];
    private Dictionary<int, ProviderEndpointConfig> providerConfigs = [];
    private Dictionary<int, string> providerApiKeys = [];
    private volatile ManagedRuntimeSnapshot managedRuntimeSnapshot = new();
    private ToolConfigurationSettings toolConfiguration = new();
    private AppLanguage currentLanguage = AppLanguage.Chinese;
    private volatile bool protocolTraceVisible;
    private bool relayShouldRun;
    private bool disposed;
    private CancellationTokenSource? listenerCancellation;
    private HttpListener? listener;
    private Task? listenerTask;
    private RelayConfig? activeConfig;
    private const int DefaultAnthropicMaxTokens = 8192;
    private const long StreamingProgressLogIntervalMs = 5000;
    private const long StreamingProgressLogBytes = 256 * 1024;
    internal const int ProtocolLogFileCount = 50;
    internal const long ProtocolLogFileMaxBytes = 10L * 1024 * 1024;

    public event Action<string>? LogReceived;
    public event Action<RequestRecord>? RequestRecorded;
    public event Action? RunningChanged;

    public string LocalUrl { get; set; } = "http://127.0.0.1:18080/";
    public AppLanguage Language { get => currentLanguage; set => currentLanguage = value; }
    public string Theme { get; set; } = "Dark";
    public bool IsRunning => listener?.IsListening == true;
    public bool ResumeOnLaunch { get; set; } = true;
    public bool StartOnLogin { get; set; }
    public bool ShouldResume => ResumeOnLaunch && relayShouldRun;
    public bool TraceEnabled { get => protocolTraceVisible; set => protocolTraceVisible = value; }
    public bool BubbleVisible { get; set; } = true;
    public int? BubbleX { get; set; }
    public int? BubbleY { get; set; }
    public string LogsDirectory => logsDirectory;
    public string RecordsDirectory => recordsDirectory;
    public string SettingsDirectory => Path.GetDirectoryName(settingsPath)!;
    public IReadOnlyList<ProviderEndpointConfig> Providers => providerConfigs.Values.Select(Clone).ToList();
    public IReadOnlyList<RegisteredModelConfig> RegisteredModels => registeredModels.Select(m => BindProvider(Clone(m))).ToList();
    public IReadOnlyList<ModelCostConfig> ModelCosts
    {
        get
        {
            lock (modelCosts) return modelCosts.Select(CloneModelCost).ToList();
        }
    }
    public ToolConfigurationSettings ClientSettings
    {
        get
        {
            // Activation is a saved preference, independent of the running relay.
            var copy = Clone(toolConfiguration);
            foreach (var candidate in copy.Codex.Candidates) BindProvider(candidate);
            return copy;
        }
    }

    public RelayEngine(string? dataDirectory = null, string? clientHome = null)
    {
        var local = dataDirectory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "APIRelay");
        var roaming = dataDirectory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "APIRelay");
        settingsPath = Path.Combine(roaming, "settings.json");
        modelCostsPath = Path.Combine(roaming, "model-costs.json");
        secretsPath = Path.Combine(local, "secrets.json");
        logsDirectory = Path.Combine(local, "Logs");
        recordsDirectory = Path.Combine(local, "Records");
        internalLogPath = Path.Combine(logsDirectory, "internal.txt");
        protocolLogPath = Path.Combine(logsDirectory, "protocol-trace.txt");
        managedConfigDirectory = Path.Combine(local, "ManagedConfig");
        claudeHome = Path.Combine(clientHome ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");
        codexHome = clientHome == null ? GetCodexHome() : Path.Combine(clientHome, ".codex");
    }

    public void Initialize()
    {
        Directory.CreateDirectory(logsDirectory);
        Directory.CreateDirectory(recordsDirectory);
        EnsureInternalLogFile();
        if (!RestoreManagedToolConfigurations())
            throw new IOException("Some client configurations could not be restored. Close the affected client and check the backup files before continuing.");
        LoadSettings();
        AppendInternalLog("Application initialized.");
    }

    private void LoadSettings()
    {
        RelaySettings? saved = null;
        if (File.Exists(settingsPath))
        {
            saved = JsonSerializer.Deserialize<RelaySettings>(File.ReadAllText(settingsPath))
                ?? throw new InvalidDataException("The settings file is empty.");
            LocalUrl = string.IsNullOrWhiteSpace(saved.LocalUrl) ? LocalUrl : saved.LocalUrl;
            currentLanguage = Enum.TryParse<AppLanguage>(saved.Language, out var language) ? language : AppLanguage.Chinese;
            Theme = saved.Theme;
            relayShouldRun = saved.RelayShouldRun;
            ResumeOnLaunch = saved.ResumeOnLaunch;
            StartOnLogin = saved.StartOnLogin;
            TraceEnabled = saved.ProtocolTraceVisible;
            BubbleVisible = saved.UsageBubbleVisible;
            BubbleX = saved.UsageBubbleLocationX;
            BubbleY = saved.UsageBubbleLocationY;
            toolConfiguration = saved.ToolConfiguration ?? new();
            if (!Enum.IsDefined(toolConfiguration.ModelIdMode))
                toolConfiguration.ModelIdMode = ManagedModelIdMode.ProtocolAlias;
            toolConfiguration.Claude ??= new();
            toolConfiguration.Codex ??= new();
            LoadProviderApiKeys(saved.ProviderConfigVersion == 0);
            LoadProvidersAndRegistrations(saved);
        }
        LoadModelCosts(saved?.ModelCosts);
        if (saved?.ProviderConfigVersion == 0) SaveSettings();
    }

    public bool SaveSettings()
    {
        var saved = new RelaySettings
        {
            LocalUrl = NormalizePrefix(LocalUrl),
            Language = currentLanguage.ToString(),
            Theme = Theme,
            RelayShouldRun = relayShouldRun,
            ResumeOnLaunch = ResumeOnLaunch,
            StartOnLogin = StartOnLogin,
            ProtocolTraceVisible = TraceEnabled,
            UsageBubbleVisible = BubbleVisible,
            UsageBubbleLocationX = BubbleX,
            UsageBubbleLocationY = BubbleY,
            ProviderConfigVersion = 1,
            ProviderConfigs = providerConfigs.Values.ToList(),
            RegisteredModels = registeredModels,
            ToolConfiguration = toolConfiguration
        };
        WriteAllTextAtomically(settingsPath, JsonSerializer.Serialize(saved, new JsonSerializerOptions { WriteIndented = true }));
        return true;
    }

    public async Task StartAsync()
    {
        await lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (IsRunning) return;
            if (!Uri.TryCreate(NormalizePrefix(LocalUrl), UriKind.Absolute, out var uri) ||
                uri.Scheme != Uri.UriSchemeHttp || !string.IsNullOrEmpty(uri.Query) ||
                !string.IsNullOrEmpty(uri.Fragment) || !string.IsNullOrEmpty(uri.UserInfo))
                throw new ArgumentException(GetText(TextId.Txt57));
            ValidateSubscriptionListener(toolConfiguration.Codex, uri);
            activeConfig = new RelayConfig(uri);
            var cancellation = new CancellationTokenSource();
            var server = new HttpListener();
            server.Prefixes.Add(uri.ToString());
            listenerCancellation = cancellation;
            listener = server;
            try
            {
                server.Start();
                ApplyEnabledManagedToolConfigurations(uri);
                relayShouldRun = true;
                SaveSettings();
                listenerTask = Task.Run(() => ListenLoopAsync(server, cancellation.Token));
                AppendLog(GetText(TextId.Txt59, uri), true);
                RunningChanged?.Invoke();
            }
            catch
            {
                await StopCoreAsync(true).ConfigureAwait(false);
                throw;
            }
        }
        finally { lifecycle.Release(); }
    }

    public async Task StopAsync(bool clearRunIntent = true)
    {
        await lifecycle.WaitAsync().ConfigureAwait(false);
        try { await StopCoreAsync(clearRunIntent).ConfigureAwait(false); }
        finally { lifecycle.Release(); }
    }

    private async Task StopCoreAsync(bool clearRunIntent)
    {
        listenerCancellation?.Cancel();
        listener?.Close();
        if (listenerTask != null)
        {
            try { await listenerTask.ConfigureAwait(false); }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or OperationCanceledException)
            { AppendInternalLog("Listener stopped."); }
        }
        await Task.WhenAll(requests.Values).ConfigureAwait(false);
        listenerTask = null;
        listener = null;
        activeConfig = null;
        listenerCancellation?.Dispose();
        listenerCancellation = null;
        var restored = RestoreManagedToolConfigurations();
        managedRuntimeSnapshot = new();
        if (clearRunIntent) relayShouldRun = false;
        SaveSettings();
        RunningChanged?.Invoke();
        if (!restored) throw new IOException("Client configuration recovery failed. Backups have been retained.");
    }

    public async Task SaveRegisteredModelsAsync(IEnumerable<RegisteredModelConfig> models)
    {
        var updated = models.Where(m => !string.IsNullOrWhiteSpace(m.ModelId))
            .DistinctBy(m => (m.ProviderId, m.ModelId)).Select(Clone).ToList();
        await lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            foreach (var model in updated) BindProvider(model);
            if (managedRuntimeSnapshot.ClaudeEnabled)
            {
                var aliases = new[] { toolConfiguration.Claude.HaikuModelAlias, toolConfiguration.Claude.SonnetModelAlias,
                    toolConfiguration.Claude.OpusModelAlias };
                if (aliases.Any(alias => !updated.Any(model => model.Alias == alias)))
                    throw new InvalidOperationException(currentLanguage == AppLanguage.Chinese
                        ? "该模型正在被 Claude Code 使用，请先在客户端设置中切换模型，再移除。"
                        : "This model is in use by Claude Code. Select another model in client settings before removing it.");
            }
            var previous = registeredModels;
            var previousClaude = toolConfiguration.Claude;
            var previousRoutes = managedRuntimeSnapshot;
            try
            {
                registeredModels = updated;
                if (!previousRoutes.ClaudeEnabled)
                {
                    toolConfiguration.Claude = Clone(previousClaude);
                    ClearRemovedClaudeSelections();
                }
                if (activeConfig != null) BuildManagedRuntimeRouteSnapshot();
                SaveSettings();
            }
            catch
            {
                registeredModels = previous;
                toolConfiguration.Claude = previousClaude;
                managedRuntimeSnapshot = previousRoutes;
                throw;
            }
        }
        finally { lifecycle.Release(); }
    }

    private void ValidateSubscriptionListener(CodexToolSettings settings, Uri localUri)
    {
        if (settings.Enabled && settings.SubscriptionMode && !IsSubscriptionListener(localUri))
            throw new ArgumentException(currentLanguage == AppLanguage.Chinese
                ? "Codex 订阅模式仅支持本机 HTTP 地址，请使用 127.0.0.1、[::1] 或 localhost，并检查路径。"
                : "Codex subscription mode requires a local HTTP URL. Use 127.0.0.1, [::1] or localhost and check the path.");
    }

    public async Task SaveClientSettingsAsync(ToolConfigurationSettings draft)
    {
        await lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!Enum.IsDefined(draft.ModelIdMode))
                throw new ArgumentException("Invalid managed model ID mode.");
            foreach (var candidate in draft.Codex.Candidates) BindProvider(candidate);
            draft.Codex.Normalize();
            var previous = toolConfiguration;
            if (!IsRunning)
            {
                // Offline edits only update APIRelay's preferences, never client files.
                toolConfiguration = Clone(draft);
                try { SaveSettings(); }
                catch
                {
                    toolConfiguration = previous;
                    throw;
                }
                return;
            }
            if (activeConfig != null) ValidateSubscriptionListener(draft.Codex, activeConfig.LocalUri);
            var wasSubscribed = managedRuntimeSnapshot.CodexSubscriptionEnabled;
            if (!RestoreManagedToolConfigurations()) throw new IOException("Cannot restore the previous client configuration.");
            toolConfiguration = Clone(draft);
            try
            {
                foreach (var candidate in toolConfiguration.Codex.Candidates) BindProvider(candidate);
                if (activeConfig != null) ApplyEnabledManagedToolConfigurations(activeConfig.LocalUri);
                SaveSettings();
            }
            catch
            {
                if (!RestoreManagedToolConfigurations())
                    throw new IOException("Client configuration recovery failed. Backups have been retained.");
                toolConfiguration = previous;
                if (activeConfig != null) ApplyEnabledManagedToolConfigurations(activeConfig.LocalUri);
                throw;
            }
            if (wasSubscribed && !managedRuntimeSnapshot.CodexSubscriptionEnabled) CancelSubscriptionRequests();
        }
        finally { lifecycle.Release(); }
    }

    // Editing limits must not restore/reapply both clients or replace an unrelated client draft.
    public async Task UpdateCodexModelAsync(CodexCandidate model)
    {
        var updated = model.Clone();
        updated.Normalize();
        if (updated.MaxOutputTokens >= updated.ContextWindow)
            throw new ArgumentException("The output token limit must be smaller than the context window.");
        await lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            BindProvider(updated);
            var previous = toolConfiguration.Codex;
            var index = previous.Candidates.FindIndex(c => c.ProviderId == updated.ProviderId && c.ModelId == updated.ModelId);
            if (index < 0) throw new InvalidOperationException("This model is no longer registered.");
            var next = previous.Clone();
            next.Candidates[index] = updated;
            next.Normalize();
            var previousRoutes = managedRuntimeSnapshot;
            var refreshSettings = CodexConfiguredEffort(previous, toolConfiguration.ModelIdMode)
                != CodexConfiguredEffort(next, toolConfiguration.ModelIdMode);
            void PublishCatalog()
            {
                if (!previousRoutes.CodexEnabled) return;
                WriteAllBytesAtomically(GetCodexCatalogPath(),
                    BuildCodexCatalogContent(toolConfiguration.Codex, modelIdMode: toolConfiguration.ModelIdMode));
                if (refreshSettings) WriteAllBytesAtomically(GetCodexSettingsPath(), BuildCodexSettings(activeConfig!.LocalUri));
            }
            try
            {
                toolConfiguration.Codex = next;
                if (previousRoutes.CodexEnabled) BuildManagedRuntimeRouteSnapshot();
                PublishCatalog();
                SaveSettings();
            }
            catch
            {
                toolConfiguration.Codex = previous;
                managedRuntimeSnapshot = previousRoutes;
                PublishCatalog();
                throw;
            }
        }
        finally { lifecycle.Release(); }
    }

    public void SavePrices(IEnumerable<ModelCostConfig> prices)
    {
        var updated = prices.Where(p => !string.IsNullOrWhiteSpace(p.ModelName)).Select(CloneModelCost).ToList();
        if (updated.Any(p => p.InputCostPerMillion < 0 || p.OutputCostPerMillion < 0 || p.CacheHitCostPerMillion < 0 || p.CacheCreationCostPerMillion < 0))
            throw new ArgumentException("Prices cannot be negative.");
        updated = updated.DistinctBy(p => p.ModelName, StringComparer.OrdinalIgnoreCase).ToList();
        lock (modelCosts)
        {
            SaveModelCosts(updated);
            modelCosts.Clear();
            modelCosts.AddRange(updated);
        }
    }

    public IReadOnlyList<DateTime> GetRecordDates() => Directory.EnumerateFiles(recordsDirectory, "*.json")
        .Select(p => DateTime.TryParseExact(Path.GetFileNameWithoutExtension(p), "yyyy-MM-dd", null,
            System.Globalization.DateTimeStyles.None, out var date) ? date : (DateTime?)null)
        .Where(d => d.HasValue).Select(d => d!.Value).Append(DateTime.Today).Distinct().OrderDescending().ToList();

    public IReadOnlyList<RequestRecord> GetRecords(DateTime? date) =>
        (date.HasValue ? LoadRecordsForDate(date.Value) : LoadAllRecords()).OrderByDescending(r => r.Timestamp).ToList();

    public void ClearRecords(DateTime? date)
    {
        lock (recordsLock)
        {
            if (date.HasValue) File.Delete(GetRecordPath(date.Value));
            else foreach (var file in Directory.EnumerateFiles(recordsDirectory, "*.json")) File.Delete(file);
        }
    }

    public decimal GetCost(RequestRecord record) => CalculateRecordCost(record);
    public string GetCostDescription(RequestRecord record) => BuildCostFormulaText(record);
    public (decimal Input, decimal Output, decimal CacheHit, decimal CacheCreation) GetUsageCosts(IEnumerable<RequestRecord> records) => CalculateUsageCosts(records);
    public static IReadOnlyList<ModelCostConfig> DefaultPrices() => CreateDefaultModelCosts();
    public static int GetInputTokens(RequestRecord record) => CalculateTotalInputTokens(record);
    public static string ProtocolName(ApiRouteKind protocol) => GetRouteKindDisplayName(protocol);
    public static string ModelListUrl(ApiRouteKind protocol, string url) => BuildModelListUrl(protocol, url);

    private static T Clone<T>(T value) => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value))!;
    private string GetText(TextId id, params object[] args) => AppTexts.GetText(currentLanguage, id, args);
    private void AppendLog(string message, bool includeTime) =>
        LogReceived?.Invoke(includeTime ? $"[{DateTime.Now:HH:mm:ss}] {message}" : message);
    private bool TryBeginInvoke(Action action)
    {
        if (disposed) return false;
        action();
        return true;
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        await StopAsync(false).ConfigureAwait(false);
        disposed = true;
        subscriptionHttpClient.Dispose();
        subscriptionCancellation.Dispose();
        lifecycle.Dispose();
    }
}
