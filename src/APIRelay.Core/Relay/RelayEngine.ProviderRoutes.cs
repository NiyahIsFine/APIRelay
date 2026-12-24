using System.Net;

namespace APIRelay;

internal sealed partial class RelayEngine
{
    private sealed class InvalidRouteException(string message) : Exception(message);
    private const string AggregateModelAliasMarker = "@apirelay-v1:";

    private static string CreateAggregateModelAlias(ApiRouteKind protocol, string modelId, int providerId)
    {
        if (!Enum.IsDefined(protocol)) throw new ArgumentOutOfRangeException(nameof(protocol));
        if (!IsProviderId(providerId)) throw new ArgumentOutOfRangeException(nameof(providerId));
        if (string.IsNullOrWhiteSpace(modelId)) throw new ArgumentException("Model ID cannot be empty.", nameof(modelId));
        // Some model pickers ignore display_name. Keep the original ID visible while
        // retaining a canonical protocol/provider suffix for unambiguous routing.
        return $"{modelId}{AggregateModelAliasMarker}{GetRoutePathSegment(protocol)}:{providerId}";
    }

    private static bool TryParseRelayModelAlias(string alias, out ApiRouteKind protocol, out string modelId, out int providerId)
    {
        var markerIndex = alias.LastIndexOf(AggregateModelAliasMarker, StringComparison.Ordinal);
        if (markerIndex < 0)
            return TryParseManagedModelAlias(alias, out protocol, out modelId, out providerId);

        protocol = default;
        modelId = string.Empty;
        providerId = 0;
        var suffix = alias[(markerIndex + AggregateModelAliasMarker.Length)..].Split(':');
        if (markerIndex == 0 || suffix.Length != 2 || !TryParseApiRouteKind(suffix[0], out protocol) ||
            !TryParseProviderId(suffix[1], out providerId) || providerId == 0)
            return false;
        modelId = alias[..markerIndex];
        return !string.IsNullOrWhiteSpace(modelId) &&
            CreateAggregateModelAlias(protocol, modelId, providerId).Equals(alias, StringComparison.Ordinal);
    }

    public string BuildRouteUrl(int providerId, ApiRouteKind aggregateProtocol, ApiRouteKind? clientProtocol)
    {
        if (!Uri.TryCreate(NormalizePrefix(LocalUrl), UriKind.Absolute, out var uri)) return "";
        var upstream = providerId == 0 ? aggregateProtocol : providerConfigs[providerId].RouteKind;
        var client = clientProtocol ?? upstream;
        var path = $"{uri.AbsolutePath.TrimEnd('/')}/{providerId}";
        // Keep aggregate protocol segments distinct from API endpoint names so clients
        // do not strip them when deriving their /models or /v1/models URL.
        var protocolPrefix = providerId == 0 ? "_" : "";
        if (providerId == 0 && client != upstream) path += "/_" + GetRoutePathSegment(upstream);
        return new UriBuilder(uri)
        {
            Path = path + "/" + protocolPrefix + GetRoutePathSegment(client), Query = "", Fragment = ""
        }.Uri.AbsoluteUri;
    }

    private static bool TryParseAggregateRouteProtocol(string segment, out ApiRouteKind protocol)
    {
        // Continue accepting existing aggregate URLs, without changing provider routes
        // or the canonical protocol names used in model aliases.
        return TryParseApiRouteKind(segment.StartsWith('_') ? segment[1..] : segment, out protocol);
    }

    private RelayRoute ResolveRelayRoute(HttpListenerRequest request)
    {
        var path = request.Url?.AbsolutePath ?? "/";
        var prefix = activeConfig!.LocalUri.AbsolutePath;
        if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) path = path[prefix.Length..];
        if (TryResolveManagedClientProtocol(path, out var managed)) return new(managed, managed, true);

        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 || !TryParseProviderId(parts[0], out var id))
            throw new InvalidRouteException("Expected /{provider ID}/{protocol}.");

        // Model-list clients may append /models or /v1/models directly to a provider URL.
        // Infer only a concrete provider's protocol; all other routes still require it explicitly.
        if (IsModelListRequest(request) &&
            (parts.Length == 2 && parts[1].Equals("models", StringComparison.OrdinalIgnoreCase) ||
             parts.Length == 3 && parts[1].Equals("v1", StringComparison.OrdinalIgnoreCase) &&
             parts[2].Equals("models", StringComparison.OrdinalIgnoreCase)))
        {
            if (id == 0)
                throw new InvalidRouteException("Aggregate model list requests require an explicit protocol.");
            if (!providerConfigs.TryGetValue(id, out var modelProvider))
                throw new InvalidRouteException("Unknown provider ID.");
            return new(modelProvider.RouteKind, modelProvider.RouteKind, ProviderId: id);
        }

        if (id == 0)
        {
            if (!TryParseAggregateRouteProtocol(parts[1], out var upstream))
                throw new InvalidRouteException("Expected /0/_{upstream protocol}[/_{client protocol}].");
            var client = parts.Length > 2 && TryParseAggregateRouteProtocol(parts[2], out var parsed) ? parsed : upstream;
            return new(upstream, client, IsAggregate: true);
        }
        if (!TryParseApiRouteKind(parts[1], out var protocol))
            throw new InvalidRouteException("Expected /{provider ID}/{protocol}.");
        if (!providerConfigs.TryGetValue(id, out var provider))
            throw new InvalidRouteException("Unknown provider ID.");
        return new(provider.RouteKind, protocol, ProviderId: id);
    }

    private RelayRoute ResolveProviderModel(RelayRoute route, byte[] body)
    {
        var model = ExtractRequestModel(body);
        if (!route.IsAggregate && !model.StartsWith(ManagedModelAliasPrefix + ":", StringComparison.Ordinal) &&
            !model.Contains(AggregateModelAliasMarker, StringComparison.Ordinal))
            return route;
        if (!TryParseRelayModelAlias(model, out var protocol, out var original, out var id)
            || protocol != route.ToProtocol || (!route.IsAggregate && route.ProviderId != id)
            || !providerConfigs.TryGetValue(id, out var provider) || provider.RouteKind != protocol)
            throw new InvalidRouteException("A model alias matching this provider and upstream protocol is required.");
        return route with { ProviderId = id, OriginalModelId = original };
    }

    private async Task RespondWithAggregateModelsAsync(HttpListenerResponse response, RelayRoute route,
        CancellationToken cancellationToken)
    {
        var providers = providerConfigs.Values.Where(p => p.RouteKind == route.ToProtocol &&
            (!string.IsNullOrWhiteSpace(p.ProviderUrl) || p.ModelListUrlOverridden)).ToArray();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        // Never broadcast the caller's headers or credentials. Keep configuration order even
        // when a later provider responds first, and keep healthy results on partial failure.
        var results = await Task.WhenAll(providers.Select(p => DiscoverAsync(p.ProviderId, timeout.Token)));
        cancellationToken.ThrowIfCancellationRequested();
        var models = new List<ModelListItem>();
        for (var i = 0; i < providers.Length; i++)
        {
            var provider = providers[i];
            if (results[i].Error.Length != 0)
            {
                AppendInternalLog($"Model discovery failed for #{provider.ProviderId}: {results[i].Error}");
                continue;
            }
            foreach (var model in results[i].Models)
                models.Add(model with
                {
                    Id = CreateAggregateModelAlias(provider.RouteKind, model.Id, provider.ProviderId),
                    DisplayName = FormatModelName(model.Id, model.DisplayName, provider.Name)
                });
        }
        if (providers.Length != 0 && results.All(r => r.Error.Length != 0))
            throw new InvalidOperationException("No matching upstream returned a model list.");
        TryClose(response, 200, FormatModelListResponse(models, route.FromProtocol), "application/json; charset=utf-8");
    }
}
