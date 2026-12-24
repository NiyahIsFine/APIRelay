using System.Collections.ObjectModel;
using System.Windows.Input;
using APIRelay.Desktop.Services;

namespace APIRelay.Desktop.ViewModels;

internal sealed partial class ShellViewModel
{
    private ProviderDraft? selectedProvider;
    private ApiRouteKind aggregateProtocol = ApiRouteKind.Responses;
    private int routeClientIndex;
    public ObservableCollection<ProviderDraft> ProviderDrafts { get; } = [new()];
    public string ProviderCount => $"{ProviderDrafts.Count - 1} / {ProviderLimit}";
    public bool CanAddProvider => CanEdit && ProviderDrafts.Count <= ProviderLimit;
    public ProviderDraft? SelectedProvider
    {
        get => selectedProvider;
        set
        {
            if (!Set(ref selectedProvider, value)) return;
            Raise(nameof(RouteServer));
            Raise(nameof(RoutePreview));
            Raise(nameof(AggregateCount));
        }
    }
    public IReadOnlyList<ProtocolOption> Protocols { get; } = Enum.GetValues<ApiRouteKind>().Select(p => new ProtocolOption(p, ProtocolName(p))).ToArray();
    public IReadOnlyList<ProtocolOption> ClientProtocols => new[] { new ProtocolOption(null, T["Direct"]) }.Concat(Protocols).ToArray();
    public ApiRouteKind RouteServer
    {
        get => SelectedProvider?.Protocol ?? aggregateProtocol;
        set
        {
            if (SelectedProvider?.IsAggregate != true || !Set(ref aggregateProtocol, value)) return;
            Raise(nameof(AggregateCount));
            Raise(nameof(RoutePreview));
        }
    }
    public int RouteClientIndex
    {
        get => routeClientIndex;
        set { if (value >= 0 && value <= Protocols.Count && Set(ref routeClientIndex, value)) Raise(nameof(RoutePreview)); }
    }
    public int AggregateCount => ProviderDrafts.Count(p => p.Protocol == RouteServer);
    public string RoutePreview => SelectedProvider == null || !ValidPort ? "" :
        engine.BuildRouteUrl(SelectedProvider.Id, RouteServer, RouteClientIndex == 0 ? null : Protocols[RouteClientIndex - 1].Value);
    public ICommand SaveProviderCommand { get; private set; } = null!;
    public ICommand ReloadProviderCommand { get; private set; } = null!;
    public ICommand DeleteProviderCommand { get; private set; } = null!;

    private void InitializeProviderCommands()
    {
        foreach (var provider in engine.Providers)
            ProviderDrafts.Add(new(provider, engine.GetProviderKey(provider.ProviderId)));
        SelectedProvider = ProviderDrafts[0];
        bool CanUpdate() => CanEdit && SelectedProvider?.IsCustom == true;
        SaveProviderCommand = Command(() =>
        {
            var draft = SelectedProvider!;
            if (string.IsNullOrWhiteSpace(draft.Name)) throw new ArgumentException(T["ProviderName"]);
            var renamed = engine.Providers.First(p => p.ProviderId == draft.Id).Name != draft.Name.Trim();
            engine.SaveProvider(draft.ToConfig(), draft.ApiKey);
            ReloadProvider();
            if (renamed) ReloadModels();
            Notify(T["Saved"]);
        }, CanUpdate);
        ReloadProviderCommand = Command(ReloadProvider, CanUpdate);
        DeleteProviderCommand = Command(() =>
        {
            var draft = SelectedProvider!;
            if (!DialogService.Confirm($"{draft.Name} · #{draft.Id}\n{T["DeleteProviderHint"]}")) return;
            engine.DeleteProvider(draft.Id);
            ProviderDrafts.Remove(draft);
            SelectedProvider = ProviderDrafts[0];
            Raise(nameof(ProviderCount));
            Raise(nameof(CanAddProvider));
            ReloadModels();
            Notify(T["Saved"]);
        }, CanUpdate);
    }

    public void AddProvider(string name, ApiRouteKind protocol)
    {
        if (!CanAddProvider) return;
        var draft = new ProviderDraft(engine.CreateProvider(protocol, name), "");
        ProviderDrafts.Add(draft);
        SelectedProvider = draft;
        Raise(nameof(ProviderCount));
        Raise(nameof(CanAddProvider));
    }

    private void ReloadProvider()
    {
        var previous = SelectedProvider!;
        var draft = new ProviderDraft(engine.Providers.First(p => p.ProviderId == previous.Id), engine.GetProviderKey(previous.Id));
        ProviderDrafts[ProviderDrafts.IndexOf(previous)] = draft;
        SelectedProvider = draft;
    }
}

internal sealed class ProviderDraft : ObservableObject
{
    private string name = "", providerUrl = "", modelListUrl = "", apiKey = "", version = "";
    private bool overrideList;
    private bool dirty;
    public ProviderDraft() { }
    public ProviderDraft(ProviderEndpointConfig config, string key)
    {
        Id = config.ProviderId;
        name = config.Name;
        Protocol = config.RouteKind;
        providerUrl = config.ProviderUrl;
        modelListUrl = config.ModelListUrl;
        overrideList = config.ModelListUrlOverridden;
        apiKey = key;
        version = config.AnthropicVersion;
        PropertyChanged += (_, e) => { if (e.PropertyName != nameof(IsDirty)) IsDirty = true; };
    }
    public int Id { get; }
    public ApiRouteKind? Protocol { get; }
    public string ProtocolLabel => Protocol is { } kind ? ProtocolName(kind) : "";
    public bool IsAggregate => Id == 0;
    public bool IsCustom => !IsAggregate;
    public bool IsDirty { get => dirty; private set => Set(ref dirty, value); }
    public string Name { get => name; set => Set(ref name, value); }
    public string ProviderUrl
    {
        get => providerUrl;
        set { if (Set(ref providerUrl, value) && !OverrideList) Raise(nameof(ModelListUrl)); }
    }
    public bool IsMessages => Protocol == ApiRouteKind.AnthropicMessages;
    public string ApiKey { get => apiKey; set => Set(ref apiKey, value); }
    public string ModelListUrl
    {
        get
        {
            if (OverrideList || Protocol == null) return modelListUrl;
            try { return RelayEngine.ModelListUrl(Protocol.Value, ProviderUrl); } catch (UriFormatException) { return ""; }
        }
        set => Set(ref modelListUrl, value);
    }
    public bool OverrideList
    {
        get => overrideList;
        set { if (value && !overrideList) modelListUrl = ModelListUrl; if (Set(ref overrideList, value)) Raise(nameof(ModelListUrl)); }
    }
    public string Version { get => version; set => Set(ref version, value); }
    public ProviderEndpointConfig ToConfig() => new()
    {
        ProviderId = Id,
        Name = Name,
        RouteKind = Protocol ?? throw new InvalidOperationException(),
        ProviderUrl = ProviderUrl,
        ModelListUrl = ModelListUrl,
        ModelListUrlOverridden = OverrideList,
        AnthropicVersion = Version
    };
}
