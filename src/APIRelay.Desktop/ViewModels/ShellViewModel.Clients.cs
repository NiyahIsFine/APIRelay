using System.Runtime.CompilerServices;
using System.Windows.Input;
using System.Windows.Threading;

namespace APIRelay.Desktop.ViewModels;

internal sealed partial class ShellViewModel
{
    private string haiku = "", sonnet = "", opus = "", codexModel = "", reasoning = "", contextLimit = "", compactLimit = "";
    private bool claudeEnabled, codexEnabled, codexSubscriptionMode, toolSearch, maximumEffort, useOriginalModelIds, preserveLogin = true;
    private ClientDraft? savedClientDraft;
    private bool loadingClients;
    private bool clientSaveQueued;
    private Task clientSaveTask = Task.CompletedTask;
    private sealed record ClientDraft(
        string Haiku, string Sonnet, string Opus, string CodexModel, string Reasoning,
        bool ClaudeEnabled, bool CodexEnabled, bool CodexSubscriptionMode, bool ToolSearch, bool MaximumEffort, bool PreserveLogin, bool UseOriginalModelIds,
        string ContextLimit, string CompactLimit);
    private ClientDraft CaptureClientDraft() => new(
        Haiku ?? "", Sonnet ?? "", Opus ?? "", CodexModel ?? "", Reasoning ?? "",
        ClaudeEnabled, CodexEnabled, CodexSubscriptionMode, ToolSearch, MaximumEffort, PreserveLogin, UseOriginalModelIds,
        ContextLimit ?? "", CompactLimit ?? "");
    public bool HasClientChanges => savedClientDraft != null && CaptureClientDraft() != savedClientDraft;
    private bool SetClientValue<TValue>(ref TValue field, TValue value, [CallerMemberName] string? name = null)
    {
        if (!Set(ref field, value, name)) return false;
        if (!loadingClients)
        {
            RefreshClientChanges();
            QueueClientSave();
        }
        return true;
    }
    private void RefreshClientChanges()
    {
        Raise(nameof(HasClientChanges));
        CommandManager.InvalidateRequerySuggested();
    }
    public IReadOnlyList<Choice> ClaudeModelOptions => new[] { new Choice("", T["SelectModel"]) }.Concat(
        Registrations.Select(m => new Choice(m.Alias, ClientModelLabel(m)))).ToArray();
    public IReadOnlyList<Choice> CodexModelOptions => Candidates.Select(c => new Choice(c.Alias, ClientModelLabel(c))).ToArray();
    private static string ClientModelLabel(ProviderModel model) => $"{model.DisplayLabel} · {model.ProtocolLabel} · #{model.ProviderId}";
    public IReadOnlyList<Choice> EffortOptions => new[] { new Choice("", T["Auto"]) }.Concat(
        (Candidates.FirstOrDefault(c => c.Alias == CodexModel)?.SupportedEfforts ?? [])
        .Select(e => new Choice(e.ToWire(), e.ToWire()))).ToArray();
    public string Haiku { get => haiku; set => SetClientValue(ref haiku, value); }
    public string Sonnet { get => sonnet; set => SetClientValue(ref sonnet, value); }
    public string Opus { get => opus; set => SetClientValue(ref opus, value); }
    public string CodexModel
    {
        get => codexModel;
        set
        {
            if (!SetClientValue(ref codexModel, value)) return;
            var previous = Reasoning;
            Raise(nameof(EffortOptions));
            Reasoning = EffortOptions.Any(e => e.Value == previous) ? previous : "";
        }
    }
    public string Reasoning { get => reasoning; set => SetClientValue(ref reasoning, value); }
    public bool ClaudeEnabled { get => claudeEnabled; set => SetClientValue(ref claudeEnabled, value); }
    public bool CodexEnabled { get => codexEnabled; set => SetClientValue(ref codexEnabled, value); }
    public bool CodexSubscriptionMode
    {
        get => codexSubscriptionMode;
        set
        {
            if (!SetClientValue(ref codexSubscriptionMode, value)) return;
            Raise(nameof(CodexModeIndex));
            Raise(nameof(CodexApiMode));
        }
    }
    public int CodexModeIndex
    {
        get => CodexSubscriptionMode ? 1 : 0;
        set { if (value is 0 or 1) CodexSubscriptionMode = value == 1; }
    }
    public bool CodexApiMode => !CodexSubscriptionMode;
    public bool ToolSearch { get => toolSearch; set => SetClientValue(ref toolSearch, value); }
    public bool MaximumEffort { get => maximumEffort; set => SetClientValue(ref maximumEffort, value); }
    public bool PreserveLogin { get => preserveLogin; set => SetClientValue(ref preserveLogin, value); }
    public bool UseOriginalModelIds { get => useOriginalModelIds; set => SetClientValue(ref useOriginalModelIds, value); }
    public string ContextLimit { get => contextLimit; set => SetClientValue(ref contextLimit, value); }
    public string CompactLimit { get => compactLimit; set => SetClientValue(ref compactLimit, value); }
    public string ClientStatus
    {
        get
        {
            var current = engine.ClientSettings;
            var mode = T[current.ModelIdMode == ManagedModelIdMode.OriginalId ? "OriginalIdMode" : "ProtocolAliasMode"];
            var claude = T[current.Claude.Enabled ? "Managed" : "NotManaged"];
            if (current.Codex.SubscriptionMode)
            {
                if (current.Claude.Enabled) claude += $" · {mode}";
                return $"Claude · {claude}   /   Codex · {T[current.Codex.Enabled ? "CodexSubscription" : "NotManaged"]}";
            }
            return $"Claude · {claude}   /   Codex · {T[current.Codex.Enabled ? "Managed" : "NotManaged"]}   /   {mode}";
        }
    }
    private void QueueClientSave()
    {
        clientSaveQueued = true;
        if (clientSaveTask.IsCompleted)
            clientSaveTask = dispatcher.InvokeAsync(SaveClientChangesAsync, DispatcherPriority.Background).Task.Unwrap();
    }
    private async Task SaveClientChangesAsync()
    {
        while (clientSaveQueued && !lifetime.IsCancellationRequested)
        {
            clientSaveQueued = false;
            var snapshot = CaptureClientDraft();
            ToolConfigurationSettings draft;
            try
            {
                draft = engine.ClientSettings;
                draft.ModelIdMode = snapshot.UseOriginalModelIds ? ManagedModelIdMode.OriginalId : ManagedModelIdMode.ProtocolAlias;
                draft.Claude.HaikuModelAlias = snapshot.Haiku;
                draft.Claude.SonnetModelAlias = snapshot.Sonnet;
                draft.Claude.OpusModelAlias = snapshot.Opus;
                draft.Claude.EnableToolSearch = snapshot.ToolSearch;
                draft.Claude.UseMaximumEffort = snapshot.MaximumEffort;
                draft.Claude.Enabled = snapshot.ClaudeEnabled;
                draft.Codex.Enabled = snapshot.CodexEnabled;
                draft.Codex.SubscriptionMode = snapshot.CodexSubscriptionMode;
                // Keep the last valid API settings while the corresponding fields are hidden.
                if (!draft.Codex.SubscriptionMode)
                {
                    draft.Codex.ModelAlias = snapshot.CodexModel;
                    draft.Codex.ReasoningEffort = snapshot.Reasoning;
                    draft.Codex.PreserveAccountLogin = snapshot.PreserveLogin;
                    draft.Codex.ModelContextWindow = ParsePositive(snapshot.ContextLimit);
                    draft.Codex.ModelAutoCompactTokenLimit = ParsePositive(snapshot.CompactLimit);
                    if (draft.Codex.ModelAutoCompactTokenLimit.HasValue && draft.Codex.ModelContextWindow.HasValue &&
                        draft.Codex.ModelAutoCompactTokenLimit > draft.Codex.ModelContextWindow)
                        throw new ArgumentException(T.Chinese ? "自动压缩阈值不能大于上下文窗口。" : "Auto-compact threshold cannot exceed the context window.");
                }
            }
            catch (Exception ex)
            {
                ShowError(ex);
                continue;
            }
            try
            {
                await engine.SaveClientSettingsAsync(draft);
                // The engine may disable API mode on a switch back without any registered models.
                if (draft.Codex.Enabled != snapshot.CodexEnabled && !clientSaveQueued && CaptureClientDraft() == snapshot)
                {
                    LoadClients();
                    Notify(T["CodexModelRequired"]);
                    continue;
                }
                savedClientDraft = snapshot;
                RefreshClientChanges();
                Raise(nameof(ClientStatus));
                Notify(T["Saved"]);
            }
            catch (Exception ex)
            {
                // Do not overwrite edits made while the previous save was in flight.
                if (CaptureClientDraft() == snapshot && !clientSaveQueued) LoadClients();
                ShowError(ex);
            }
        }
    }
    private void RefreshClaudeModelOptions(string haikuAlias, string sonnetAlias, string opusAlias)
    {
        // Replacing ItemsSource can clear SelectedValue. Restore it before re-enabling auto-save.
        var wasLoading = loadingClients;
        loadingClients = true;
        try
        {
            Raise(nameof(ClaudeModelOptions));
            Haiku = haikuAlias;
            Sonnet = sonnetAlias;
            Opus = opusAlias;
        }
        finally { loadingClients = wasLoading; }
    }
    private void LoadClients()
    {
        var settings = engine.ClientSettings;
        loadingClients = true;
        try
        {
            UseOriginalModelIds = settings.ModelIdMode == ManagedModelIdMode.OriginalId;
            RefreshClaudeModelOptions(settings.Claude.HaikuModelAlias, settings.Claude.SonnetModelAlias, settings.Claude.OpusModelAlias);
            ToolSearch = settings.Claude.EnableToolSearch;
            MaximumEffort = settings.Claude.UseMaximumEffort;
            ClaudeEnabled = settings.Claude.Enabled;
            CodexSubscriptionMode = settings.Codex.SubscriptionMode;
            Raise(nameof(CodexModelOptions));
            CodexModel = settings.Codex.ModelAlias;
            Raise(nameof(EffortOptions));
            Reasoning = settings.Codex.ReasoningEffort;
            PreserveLogin = settings.Codex.PreserveAccountLogin;
            ContextLimit = settings.Codex.ModelContextWindow?.ToString() ?? "";
            CompactLimit = settings.Codex.ModelAutoCompactTokenLimit?.ToString() ?? "";
            CodexEnabled = settings.Codex.Enabled;
            savedClientDraft = CaptureClientDraft();
        }
        finally
        {
            loadingClients = false;
            RefreshClientChanges();
        }
        Raise(nameof(ClientStatus));
    }
    public async Task FlushAutoSavesAsync()
    {
        await clientSaveTask;
        if (priceSaveQueued) SavePriceChanges();
    }
}
