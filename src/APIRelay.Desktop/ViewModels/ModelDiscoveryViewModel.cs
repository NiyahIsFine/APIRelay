using System.ComponentModel;
using System.Text.Json;
using System.Windows.Data;
using System.Windows.Input;

namespace APIRelay.Desktop.ViewModels;

internal sealed class ModelDiscoveryViewModel : ObservableObject, IDisposable
{
    private readonly RelayEngine engine;
    private readonly HttpClient metadataClient;
    private readonly Action<int> registered;
    private readonly CancellationTokenSource lifetime;
    private List<DiscoveryRow> rows = [];
    private CancellationTokenSource? pending;
    private ProviderEndpointConfig? provider;
    private string search = "", status = "";
    private bool registering, loading;
    private static TextCatalog T => TextCatalog.Current;

    public ModelDiscoveryViewModel(RelayEngine engine, HttpClient metadataClient, CancellationToken token, Action<int> registered)
    {
        this.engine = engine;
        this.metadataClient = metadataClient;
        this.registered = registered;
        lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        Providers = engine.Providers;
        SetRows([]);
        Status = T[Providers.Count == 0 ? "NoProviders" : "PickProvider"];
        Refresh = new RelayCommand(() => _ = DiscoverAsync(), () => Provider != null && !Busy);
        AddClaude = new AsyncCommand(() => RegisterAsync(false), ShowError, CanRegister);
        AddCodex = new AsyncCommand(() => RegisterAsync(true), ShowError, CanRegister);
    }

    public IReadOnlyList<ProviderEndpointConfig> Providers { get; }
    public ProviderEndpointConfig? Provider
    {
        get => provider;
        set { if (!registering && Set(ref provider, value)) _ = DiscoverAsync(); }
    }
    public string Search { get => search; set { if (Set(ref search, value)) Rows.Refresh(); } }
    public ICollectionView Rows { get; private set; } = null!;
    public string Status { get => status; private set => Set(ref status, value); }
    public bool Busy => loading || registering;
    public bool CanChange => !registering;
    public int SelectionCount => rows.Count(r => r.IsSelected);
    public ICommand Refresh { get; }
    public ICommand AddClaude { get; }
    public ICommand AddCodex { get; }
    private bool CanRegister() => !Busy && Provider != null && SelectionCount != 0;
    private void ShowError(Exception ex) => Status = ex.Message;
    private void RefreshState()
    {
        Raise(nameof(Busy)); Raise(nameof(CanChange)); Raise(nameof(SelectionCount));
        CommandManager.InvalidateRequerySuggested();
    }

    private void SetRows(IEnumerable<ModelListItem> models)
    {
        rows = models.Select(m => new DiscoveryRow(m.Id, m.DisplayName)).ToList();
        foreach (var row in rows)
            row.PropertyChanged += (_, _) => { Raise(nameof(SelectionCount)); CommandManager.InvalidateRequerySuggested(); };
        Rows = CollectionViewSource.GetDefaultView(rows);
        Rows.Filter = o => o is DiscoveryRow row && $"{row.Id} {row.Name}".Contains(Search, StringComparison.OrdinalIgnoreCase);
        Raise(nameof(Rows));
    }

    private async Task DiscoverAsync()
    {
        pending?.Cancel();
        pending = null;
        SetRows([]);
        Search = "";
        if (Provider is not { } selected)
        {
            loading = false;
            Status = T["PickProvider"];
            RefreshState();
            return;
        }
        using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        pending = request;
        request.CancelAfter(TimeSpan.FromSeconds(45));
        loading = true;
        RefreshState();
        Status = T["Discovering"];
        try
        {
            var result = await engine.DiscoverAsync(selected.ProviderId, request.Token);
            if (pending != request || lifetime.IsCancellationRequested) return;
            SetRows(result.Models);
            Status = result.Error.Length == 0 ? $"{T["Discovered"]} · {rows.Count}" : $"{T["FailedDiscovery"]} {result.Error}";
        }
        catch (Exception ex) { if (pending == request) ShowError(ex); }
        finally
        {
            if (pending == request) { pending = null; loading = false; RefreshState(); }
        }
    }

    private async Task RegisterAsync(bool codex)
    {
        if (Provider is not { } selected) return;
        var chosen = rows.Where(r => r.IsSelected).ToList();
        registering = true;
        RefreshState();
        Status = T["Registering"];
        var unavailable = false;
        try
        {
            if (codex)
            {
                var settings = engine.ClientSettings;
                var list = settings.Codex.Candidates;
                chosen.RemoveAll(row => list.Any(c => c.ProviderId == selected.ProviderId && c.ModelId == row.Id));
                if (chosen.Count == 0) { Status = T["AlreadyRegistered"]; return; }
                Dictionary<string, CodexModelMetadata> references = [];
                try
                {
                    references = await ModelsDevMetadata.FetchAsync(metadataClient, selected.ProviderUrl, chosen.Select(m => m.Id), lifetime.Token);
                }
                catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException) { unavailable = true; }
                if (lifetime.IsCancellationRequested) return;
                foreach (var row in chosen)
                {
                    var model = new CodexCandidate { ProviderId = selected.ProviderId, Protocol = selected.RouteKind, ModelId = row.Id, DisplayName = row.Name };
                    model.FillMissingMetadata(references.GetValueOrDefault(row.Id, CodexModelMetadata.Unknown));
                    list.Add(model);
                }
                await engine.SaveClientSettingsAsync(settings);
            }
            else
            {
                var list = engine.RegisteredModels.ToList();
                chosen.RemoveAll(row => list.Any(m => m.ProviderId == selected.ProviderId && m.ModelId == row.Id));
                if (chosen.Count == 0) { Status = T["AlreadyRegistered"]; return; }
                list.AddRange(chosen.Select(row => new RegisteredModelConfig
                {
                    ProviderId = selected.ProviderId, Protocol = selected.RouteKind, ModelId = row.Id,
                    DisplayName = row.Name, RegisteredAtUtc = DateTime.UtcNow
                }));
                await engine.SaveRegisteredModelsAsync(list);
            }
            registered(codex ? 1 : 0);
            Status = unavailable ? T["CapabilityReferenceUnavailable"] : $"{(codex ? "Codex" : "Claude")} · {T["Registered"]} +{chosen.Count}";
        }
        finally { registering = false; RefreshState(); }
    }

    public void Dispose()
    {
        lifetime.Cancel();
        lifetime.Dispose();
    }
}

internal sealed class DiscoveryRow(string id, string name) : ObservableObject
{
    private bool selected;
    public string Id { get; } = id;
    public string Name { get; } = string.IsNullOrWhiteSpace(name) ? id : name;
    public bool IsSelected { get => selected; set => Set(ref selected, value); }
}
