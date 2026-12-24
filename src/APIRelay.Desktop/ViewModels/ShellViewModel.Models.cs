using System.Windows.Input;

namespace APIRelay.Desktop.ViewModels;

internal sealed partial class ShellViewModel
{
    private readonly HttpClient metadataClient = new() { Timeout = TimeSpan.FromSeconds(30) };
    private int modelsTab;
    private ProviderModel? selectedModel;
    private IReadOnlyList<RegisteredModelConfig> Registrations { get; set; } = [];
    private IReadOnlyList<CodexCandidate> Candidates { get; set; } = [];
    public IReadOnlyList<ProviderModel> ModelRows => ModelsTab == 0 ? Registrations : Candidates;
    public int ModelsTab
    {
        get => modelsTab;
        set
        {
            if (value is not (0 or 1) || !Set(ref modelsTab, value)) return;
            SelectedModel = null;
            Raise(nameof(ModelRows));
        }
    }
    public ProviderModel? SelectedModel
    {
        get => selectedModel;
        set
        {
            if (!Set(ref selectedModel, value)) return;
            Editor = value is CodexCandidate && Candidates.FirstOrDefault(c => c.Alias == value.Alias) is { } candidate
                ? new CodexModelEditor(candidate, SaveMetadataAsync) : null;
            Raise(nameof(Editor));
            Raise(nameof(HasEditor));
            CommandManager.InvalidateRequerySuggested();
        }
    }
    public CodexModelEditor? Editor { get; private set; }
    public bool HasEditor => Editor != null;
    public ICommand RemoveModelCommand { get; private set; } = null!;
    public ICommand RefreshCandidateMetadataCommand { get; private set; } = null!;

    private void InitializeModelCommands()
    {
        Registrations = engine.RegisteredModels;
        Candidates = engine.ClientSettings.Codex.Candidates;
        RemoveModelCommand = Command(async () =>
        {
            if (SelectedModel is RegisteredModelConfig row)
                await engine.SaveRegisteredModelsAsync(Registrations.Where(m => m.Alias != row.Alias));
            else if (SelectedModel is CodexCandidate candidate)
            {
                var settings = engine.ClientSettings;
                settings.Codex.Candidates.RemoveAll(c => c.Alias == candidate.Alias);
                await engine.SaveClientSettingsAsync(settings);
            }
            ReloadModels();
            Notify(T["Saved"]);
        }, () => SelectedModel != null);
        RefreshCandidateMetadataCommand = Command(async () =>
        {
            if (SelectedModel is not CodexCandidate selected) return;
            var provider = engine.Providers.First(p => p.ProviderId == selected.ProviderId);
            var results = await ModelsDevMetadata.FetchAsync(metadataClient, provider.ProviderUrl, [selected.ModelId], lifetime.Token);
            if (!results.TryGetValue(selected.ModelId, out var reference) || string.IsNullOrEmpty(reference.Source))
            {
                Notify(T["TokenLimitReferenceUnavailable"]);
                return;
            }
            var candidate = engine.ClientSettings.Codex.Candidates.First(c => c.Alias == selected.Alias);
            candidate.FillMissingMetadata(reference);
            if (candidate.MaxOutputTokens >= candidate.ContextWindow) throw new ArgumentException(T["OutputLimitExceedsContext"]);
            await engine.UpdateCodexModelAsync(candidate);
            ReloadModels();
            Notify(T["Saved"]);
        }, () => HasEditor);
    }

    private async Task SaveMetadataAsync(CodexCandidate candidate)
    {
        await engine.UpdateCodexModelAsync(candidate);
        Candidates = engine.ClientSettings.Codex.Candidates;
        Raise(nameof(EffortOptions));
    }

    public ModelDiscoveryViewModel CreateDiscovery() => new(engine, metadataClient, lifetime.Token, tab =>
    {
        ModelsTab = tab;
        ReloadModels();
    });

    private void ReloadModels()
    {
        var alias = SelectedModel?.Alias;
        var dirty = HasClientChanges;
        Registrations = engine.RegisteredModels;
        Candidates = engine.ClientSettings.Codex.Candidates;
        Raise(nameof(ModelRows));
        SelectedModel = ModelRows.FirstOrDefault(m => m.Alias == alias);
        if (!dirty) LoadClients();
        else
        {
            Raise(nameof(ClaudeModelOptions));
            Raise(nameof(CodexModelOptions));
            Raise(nameof(EffortOptions));
        }
    }

    private long? ParsePositive(string value)
    {
        if (!TryOptionalPositive(value, out var number)) throw new ArgumentException(T["InvalidNumber"]);
        return number;
    }
}

internal sealed record Choice(string Value, string Label);
