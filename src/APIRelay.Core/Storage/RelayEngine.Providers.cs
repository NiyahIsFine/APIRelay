using System.Globalization;
using System.Security.Cryptography;

namespace APIRelay;

internal sealed partial class RelayEngine
{
    public const int ProviderLimit = 100;
    private static bool IsProviderId(int id) => id is >= 1 and <= 999999;

    // Zero is a route, never an endpoint or a credential. Reject signs, whitespace and padded IDs.
    private static bool TryParseProviderId(string value, out int id) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out id)
        && (id == 0 || IsProviderId(id)) && value == id.ToString(CultureInfo.InvariantCulture);

    private static int LegacyProviderId(ApiRouteKind kind) => (int)kind + 1;
    private static ProviderType TypeFor(ApiRouteKind kind) =>
        kind == ApiRouteKind.AnthropicMessages ? ProviderType.Anthropic : ProviderType.OpenAICompatible;

    private static string FormatModelName(string id, string displayName, string providerName)
    {
        var name = string.IsNullOrWhiteSpace(displayName) ? id : displayName;
        return string.IsNullOrEmpty(providerName) ? name : $"{name} ({providerName})";
    }

    private T BindProvider<T>(T model) where T : ProviderModel
    {
        if (!providerConfigs.TryGetValue(model.ProviderId, out var provider) || provider.RouteKind != model.Protocol)
            throw new InvalidDataException($"Model {model.ModelId} does not match provider #{model.ProviderId}.");
        model.ProviderName = provider.Name;
        return model;
    }

    private void LoadProvidersAndRegistrations(RelaySettings saved)
    {
        var providers = saved.ProviderConfigs ?? [];
        var claude = toolConfiguration.Claude;
        var codex = toolConfiguration.Codex;
        codex.Candidates ??= [];
        var registrations = (saved.RegisteredModels ?? []).Where(m => Enum.IsDefined(m.Protocol)
            && !string.IsNullOrWhiteSpace(m.ModelId)).ToList();
        codex.Candidates.RemoveAll(m => m == null || !Enum.IsDefined(m.Protocol) || string.IsNullOrWhiteSpace(m.ModelId));

        if (saved.ProviderConfigVersion == 0)
        {
            // Old settings and DPAPI files live in different directories. A deterministic mapping
            // keeps both readable even if the app exits between the two atomic file writes.
            var legacy = string.Equals(saved.ProviderType, nameof(ProviderType.Anthropic), StringComparison.OrdinalIgnoreCase)
                ? ApiRouteKind.AnthropicMessages : ApiRouteKind.ChatCompletions;
            if (providers.Count == 0 && !string.IsNullOrWhiteSpace(saved.ProviderUrl))
            {
                var protocol = saved.ProviderUrl.TrimEnd('/').EndsWith("/responses", StringComparison.OrdinalIgnoreCase)
                    ? ApiRouteKind.Responses : legacy;
                providers.Add(new() { RouteKind = protocol, ProviderUrl = saved.ProviderUrl, AnthropicVersion = saved.AnthropicVersion });
                legacy = protocol;
            }
            if (!string.IsNullOrWhiteSpace(saved.ApiKey)) providerApiKeys.TryAdd(LegacyProviderId(legacy), saved.ApiKey.Trim());

            var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var model in registrations.Cast<ProviderModel>().Concat(codex.Candidates))
            {
                model.ProviderId = LegacyProviderId(model.Protocol);
                var alias = model.Alias;
                aliases[alias[..alias.LastIndexOf(':')]] = alias;
            }
            claude.HaikuModelAlias = aliases.GetValueOrDefault(claude.HaikuModelAlias, "");
            claude.SonnetModelAlias = aliases.GetValueOrDefault(claude.SonnetModelAlias, "");
            claude.OpusModelAlias = aliases.GetValueOrDefault(claude.OpusModelAlias, "");
            codex.ModelAlias = aliases.GetValueOrDefault(codex.ModelAlias, "");

            var migrated = new List<ProviderEndpointConfig>();
            foreach (var kind in Enum.GetValues<ApiRouteKind>())
            {
                var provider = providers.LastOrDefault(p => p.RouteKind == kind) ?? new() { RouteKind = kind };
                var id = LegacyProviderId(kind);
                if (string.IsNullOrWhiteSpace(provider.ProviderUrl) && !provider.ModelListUrlOverridden
                    && !providerApiKeys.ContainsKey(id) && !registrations.Any(m => m.ProviderId == id)
                    && !codex.Candidates.Any(m => m.ProviderId == id)) continue;
                provider.ProviderId = id;
                provider.Name = ProtocolName(kind);
                migrated.Add(provider);
            }
            providers = migrated;
        }

        if (providers.Count > ProviderLimit) throw new InvalidDataException("Too many provider configurations.");
        foreach (var provider in providers)
        {
            if (!IsProviderId(provider.ProviderId) || !Enum.IsDefined(provider.RouteKind)
                || !providerConfigs.TryAdd(provider.ProviderId, provider))
                throw new InvalidDataException($"Invalid or duplicate provider #{provider.ProviderId}.");
            provider.ProviderType = TypeFor(provider.RouteKind);
        }
        providerApiKeys = providerApiKeys.Where(p => providerConfigs.ContainsKey(p.Key)).ToDictionary();
        registeredModels = registrations.DistinctBy(m => (m.ProviderId, m.ModelId)).Select(BindProvider).ToList();
        foreach (var candidate in codex.Candidates) BindProvider(candidate);
        codex.Normalize();
        if (saved.ProviderConfigVersion == 0 && providerApiKeys.Count > 0) SaveProviderApiKeys(providerApiKeys);
    }

    public string GetProviderKey(int providerId) => providerApiKeys.GetValueOrDefault(providerId, "");

    public Task<ModelDiscoveryResult> DiscoverAsync(int providerId, CancellationToken cancellationToken) =>
        DiscoverModelsAsync(providerConfigs[providerId], GetProviderKey(providerId), cancellationToken);

    public ProviderEndpointConfig CreateProvider(ApiRouteKind protocol, string name)
    {
        if (!Enum.IsDefined(protocol)) throw new ArgumentOutOfRangeException(nameof(protocol));
        if (providerConfigs.Count >= ProviderLimit) throw new InvalidOperationException("Provider limit reached.");
        int id;
        do { id = RandomNumberGenerator.GetInt32(1, 1_000_000); } while (providerConfigs.ContainsKey(id));
        var provider = new ProviderEndpointConfig
        {
            ProviderId = id, RouteKind = protocol, ProviderType = TypeFor(protocol),
            Name = string.IsNullOrWhiteSpace(name) ? ProtocolName(protocol) : name.Trim()
        };
        CommitProvider(id, provider, "");
        return Clone(provider);
    }

    public void SaveProvider(ProviderEndpointConfig draft, string key)
    {
        if (!providerConfigs.TryGetValue(draft.ProviderId, out var existing) || existing.RouteKind != draft.RouteKind)
            throw new InvalidOperationException("Unknown provider or changed protocol.");
        var config = Clone(draft);
        config.Name = config.Name.Trim();
        if (config.Name.Length == 0) throw new ArgumentException("A provider name is required.");
        config.ProviderType = TypeFor(config.RouteKind);
        config.ProviderUrl = config.ProviderUrl.Trim();
        if (config.ProviderUrl.Length != 0) config.ProviderUrl = ValidateProviderUrl(config.RouteKind, config.ProviderUrl);
        if (config.ModelListUrlOverridden && (!Uri.TryCreate(config.ModelListUrl, UriKind.Absolute, out var list) ||
            list.Scheme is not ("http" or "https")))
            throw new ArgumentException("The model list address must be an HTTP or HTTPS URL.");
        if (!config.ModelListUrlOverridden) config.ModelListUrl = BuildModelListUrl(config.RouteKind, config.ProviderUrl);
        CommitProvider(config.ProviderId, config, key.Trim());
    }

    public void DeleteProvider(int id)
    {
        if (!providerConfigs.ContainsKey(id)) throw new InvalidOperationException("Unknown provider.");
        CommitProvider(id, null, "");
    }

    private void ClearRemovedClaudeSelections()
    {
        var claude = toolConfiguration.Claude;
        var aliases = registeredModels.Select(m => m.Alias).ToHashSet(StringComparer.Ordinal);
        if (!aliases.Contains(claude.HaikuModelAlias)) claude.HaikuModelAlias = "";
        if (!aliases.Contains(claude.SonnetModelAlias)) claude.SonnetModelAlias = "";
        if (!aliases.Contains(claude.OpusModelAlias)) claude.OpusModelAlias = "";
        if (claude.HaikuModelAlias == "" || claude.SonnetModelAlias == "" || claude.OpusModelAlias == "")
            claude.Enabled = false;
    }

    private void CommitProvider(int id, ProviderEndpointConfig? provider, string key)
    {
        if (activeConfig != null) throw new InvalidOperationException("Stop the relay before editing providers.");
        var previous = (providerConfigs, providerApiKeys, registeredModels, toolConfiguration);
        var keyChanged = GetProviderKey(id) != key;
        providerConfigs = new(providerConfigs);
        providerApiKeys = new(providerApiKeys);
        toolConfiguration = Clone(toolConfiguration);
        try
        {
            if (provider == null)
            {
                providerConfigs.Remove(id);
                registeredModels = registeredModels.Where(m => m.ProviderId != id).ToList();
                ClearRemovedClaudeSelections();
                toolConfiguration.Codex.Candidates.RemoveAll(c => c.ProviderId == id);
                toolConfiguration.Codex.Normalize();
            }
            else providerConfigs[id] = provider;
            foreach (var candidate in toolConfiguration.Codex.Candidates) BindProvider(candidate);
            if (key.Length == 0) providerApiKeys.Remove(id);
            else providerApiKeys[id] = key;
            if (keyChanged) SaveProviderApiKeys(providerApiKeys);
            SaveSettings();
        }
        catch
        {
            (providerConfigs, providerApiKeys, registeredModels, toolConfiguration) = previous;
            if (keyChanged) SaveProviderApiKeys(providerApiKeys);
            throw;
        }
    }
}
