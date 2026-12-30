using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Tomlyn;
using Tomlyn.Model;

namespace APIRelay;

internal sealed partial class RelayEngine
{
    private const string ManagedModelAliasPrefix = "apirelay-v1";
    private const string CodexSubscriptionRoute = "codex-subscription";
    private static readonly byte[] ProviderSecretEntropy = Encoding.UTF8.GetBytes("APIRelay.ProviderSecrets.v1");
    private void LoadProviderApiKeys(bool migrateLegacy)
    {
        providerApiKeys.Clear();
        try
        {
            if (!File.Exists(secretsPath))
            {
                return;
            }

            var secrets = JsonSerializer.Deserialize<List<ProtectedProviderSecret>>(File.ReadAllText(secretsPath)) ?? new();
            foreach (var secret in secrets)
            {
                var protectedBytes = Convert.FromBase64String(secret.ProtectedValue);
                var plainBytes = ProtectedData.Unprotect(protectedBytes, ProviderSecretEntropy, DataProtectionScope.CurrentUser);
                var apiKey = Encoding.UTF8.GetString(plainBytes);
                if (!string.IsNullOrWhiteSpace(apiKey))
                {
                    var id = migrateLegacy && secret.ProviderId == 0 && secret.Protocol is { } legacy && Enum.IsDefined(legacy)
                        ? LegacyProviderId(legacy) : secret.ProviderId;
                    if (IsProviderId(id)) providerApiKeys[id] = apiKey;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or FormatException or CryptographicException)
        {
            AppendInternalException("Failed to load protected provider credentials.", ex);
            providerApiKeys.Clear();
        }
    }

    private void SaveProviderApiKeys(IReadOnlyDictionary<int, string> updated)
    {
        var secrets = updated
            .OrderBy(item => item.Key)
            .Select(item => new ProtectedProviderSecret
            {
                ProviderId = item.Key,
                ProtectedValue = Convert.ToBase64String(ProtectedData.Protect(
                    Encoding.UTF8.GetBytes(item.Value),
                    ProviderSecretEntropy,
                    DataProtectionScope.CurrentUser))
            })
            .ToList();
        WriteAllTextAtomically(secretsPath, JsonSerializer.Serialize(secrets, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static string CreateManagedModelAlias(ApiRouteKind protocol, string modelId, int providerId)
    {
        if (!IsProviderId(providerId)) throw new ArgumentOutOfRangeException(nameof(providerId));
        if (string.IsNullOrWhiteSpace(modelId))
        {
            throw new ArgumentException("Model ID cannot be empty.", nameof(modelId));
        }

        var protocolToken = protocol switch
        {
            ApiRouteKind.Responses => "r",
            ApiRouteKind.ChatCompletions => "c",
            ApiRouteKind.AnthropicMessages => "a",
            _ => throw new ArgumentOutOfRangeException(nameof(protocol))
        };
        var encodedModelId = Convert.ToBase64String(Encoding.UTF8.GetBytes(modelId))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
        return $"{ManagedModelAliasPrefix}:{protocolToken}:{encodedModelId}:{providerId}";
    }

    private static bool TryParseManagedModelAlias(string alias, out ApiRouteKind protocol, out string modelId, out int providerId)
    {
        providerId = 0;
        protocol = default;
        modelId = string.Empty;

        var parts = alias.Split(':');
        if (parts.Length != 4 || !parts[0].Equals(ManagedModelAliasPrefix, StringComparison.Ordinal)
            || !TryParseProviderId(parts[3], out providerId) || providerId == 0)
        {
            return false;
        }

        protocol = parts[1] switch
        {
            "r" => ApiRouteKind.Responses,
            "c" => ApiRouteKind.ChatCompletions,
            "a" => ApiRouteKind.AnthropicMessages,
            _ => default
        };
        if (parts[1] is not ("r" or "c" or "a") || parts[2].Length == 0)
        {
            return false;
        }

        try
        {
            var base64 = parts[2].Replace('-', '+').Replace('_', '/');
            base64 = base64.PadRight(base64.Length + (4 - base64.Length % 4) % 4, '=');
            modelId = Encoding.UTF8.GetString(Convert.FromBase64String(base64));
            return !string.IsNullOrWhiteSpace(modelId) && CreateManagedModelAlias(protocol, modelId, providerId).Equals(alias, StringComparison.Ordinal);
        }
        catch (FormatException)
        {
            modelId = string.Empty;
            return false;
        }
    }

    private static string GetManagedClientModelId(string alias, ManagedModelIdMode modelIdMode) =>
        modelIdMode == ManagedModelIdMode.OriginalId && TryParseManagedModelAlias(alias, out _, out var modelId, out _)
            ? modelId
            : alias;

    private async Task<ModelDiscoveryResult> DiscoverModelsAsync(ProviderEndpointConfig endpoint, string apiKey, CancellationToken cancellationToken)
    {
        try
        {
            var modelListUrl = GetModelListUrl(endpoint);
            using var request = new HttpRequestMessage(HttpMethod.Get, modelListUrl);
            if (endpoint.ProviderType == ProviderType.Anthropic)
            {
                request.Headers.TryAddWithoutValidation("x-api-key", apiKey);
                request.Headers.TryAddWithoutValidation("anthropic-version", string.IsNullOrWhiteSpace(endpoint.AnthropicVersion) ? "2023-06-01" : endpoint.AnthropicVersion);
            }
            else
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            }

            using var response = await HttpClient.SendAsync(request, cancellationToken);
            var body = await response.Content.ReadAsByteArrayAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return new ModelDiscoveryResult(new(), $"HTTP {(int)response.StatusCode}");
            }

            var models = ParseModelListResponse(body, out var emptyList)
                .Where(model => !string.IsNullOrWhiteSpace(model.Id))
                .GroupBy(model => model.Id, StringComparer.Ordinal)
                .Select(group => group.First())
                .OrderBy(model => model.Id, StringComparer.OrdinalIgnoreCase)
                .ToList();
            return models.Count == 0 && !emptyList
                ? new ModelDiscoveryResult(models, "The provider returned no recognizable models.")
                : new ModelDiscoveryResult(models, string.Empty);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or InvalidOperationException or JsonException or FormatException)
        {
            return new ModelDiscoveryResult(new(), "Model list request failed.");
        }
    }

    private static string ReadProviderError(byte[] body)
    {
        if (body.Length == 0)
        {
            return "Empty response";
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.TryGetProperty("error", out var error))
            {
                if (error.ValueKind == JsonValueKind.String)
                {
                    return error.GetString() ?? "Unknown error";
                }

                if (error.ValueKind == JsonValueKind.Object && error.TryGetProperty("message", out var message))
                {
                    return message.GetString() ?? "Unknown error";
                }
            }

            if (root.TryGetProperty("message", out var rootMessage))
            {
                return rootMessage.GetString() ?? "Unknown error";
            }
        }
        catch (JsonException)
        {
        }

        var text = Encoding.UTF8.GetString(body).Trim();
        return text.Length > 500 ? text[..500] : text;
    }

    internal sealed record ModelDiscoveryResult(List<ModelListItem> Models, string Error);

    private void RecoverManagedToolConfigurations()
    {
        RestoreManagedToolConfigurations();
    }

    private void ApplyEnabledManagedToolConfigurations(Uri localUri)
    {
        try
        {
            BuildManagedRuntimeRouteSnapshot();
            if (toolConfiguration.Claude.Enabled)
            {
                ApplyManagedConfiguration(ManagedToolKind.Claude, GetClaudeSettingsPath(), BuildClaudeSettings(localUri));
            }
            if (toolConfiguration.Codex.Enabled)
            {
                ApplyManagedConfiguration(ManagedToolKind.Codex, GetCodexSettingsPath(), BuildCodexSettings(localUri),
                    toolConfiguration.Codex.SubscriptionMode ? null :
                        BuildCodexCatalogContent(toolConfiguration.Codex, modelIdMode: toolConfiguration.ModelIdMode));
            }
        }
        catch
        {
            RestoreManagedToolConfigurations();
            throw;
        }
    }

    private void BuildManagedRuntimeRouteSnapshot()
    {
        var routes = new Dictionary<string, ManagedRuntimeRoute>(StringComparer.Ordinal);
        var selectedTiers = toolConfiguration.Claude.Enabled
            ? new[] { toolConfiguration.Claude.HaikuModelAlias, toolConfiguration.Claude.SonnetModelAlias, toolConfiguration.Claude.OpusModelAlias }
            : Array.Empty<string>();
        var claudeAliases = toolConfiguration.Claude.Enabled
            ? registeredModels.Select(m => m.Alias).ToHashSet(StringComparer.Ordinal) : [];
        if (selectedTiers.Any(alias => !claudeAliases.Contains(alias)))
            throw new InvalidOperationException("Select a registered model for each Claude Code tier.");
        // Saved API-mode candidates are inactive when Codex uses its own subscription.
        var codexApiEnabled = toolConfiguration.Codex.Enabled && !toolConfiguration.Codex.SubscriptionMode;
        var codexCandidates = codexApiEnabled
            ? toolConfiguration.Codex.Candidates.ToDictionary(c => c.Alias, StringComparer.Ordinal)
            : new Dictionary<string, CodexCandidate>(StringComparer.Ordinal);
        var bindings = new Dictionary<int, ManagedProviderBinding>();

        foreach (var alias in claudeAliases.Union(codexCandidates.Keys, StringComparer.Ordinal))
        {
            if (!TryParseManagedModelAlias(alias, out var protocol, out var modelId, out var providerId))
            {
                throw new InvalidOperationException($"Managed model alias is invalid: {alias}");
            }

            var inClaude = claudeAliases.Contains(alias);
            var inCodex = codexCandidates.TryGetValue(alias, out var candidate);
            if (!bindings.TryGetValue(providerId, out var binding))
                bindings[providerId] = binding = BuildManagedProviderBinding(protocol, providerId);
            if (binding.Endpoint == null && !inCodex && !selectedTiers.Contains(alias)) continue;
            var endpoint = binding.Endpoint ?? throw new InvalidOperationException(binding.Error);

            routes[alias] = new ManagedRuntimeRoute(
                alias,
                protocol,
                modelId,
                providerId,
                endpoint.ProviderUri,
                endpoint.ApiKey,
                endpoint.AnthropicVersion)
            {
                ClaudeAllowed = inClaude,
                CodexAllowed = inCodex,
                CodexEfforts = candidate?.SupportedEfforts.ToArray(),
                CodexMaxOutputTokens = candidate?.MaxOutputTokens
            };
        }

        // Original IDs resolve in registration order, independently for each client.
        var claudeModels = new Dictionary<string, ManagedRuntimeRoute>(StringComparer.Ordinal);
        var codexModels = new Dictionary<string, ManagedRuntimeRoute>(StringComparer.Ordinal);
        foreach (var model in registeredModels)
            if (routes.TryGetValue(model.Alias, out var route) && route.ClaudeAllowed)
                AddOriginalModel(claudeModels, route, "Claude Code");
        if (codexApiEnabled)
            foreach (var candidate in toolConfiguration.Codex.Candidates) AddOriginalModel(codexModels, routes[candidate.Alias], "Codex");
        var fallbackProviders = new Dictionary<ApiRouteKind, ManagedProviderBinding>();
        if (toolConfiguration.ModelIdMode == ManagedModelIdMode.OriginalId)
        {
            // Missing fallback credentials must not prevent configured cross-protocol models from working.
            if (toolConfiguration.Claude.Enabled)
                fallbackProviders[ApiRouteKind.AnthropicMessages] = BuildManagedProviderBinding(ApiRouteKind.AnthropicMessages);
            if (codexApiEnabled)
                fallbackProviders[ApiRouteKind.Responses] = BuildManagedProviderBinding(ApiRouteKind.Responses);
        }
        managedRuntimeSnapshot = new ManagedRuntimeSnapshot
        {
            ModelIdMode = toolConfiguration.ModelIdMode,
            ClaudeEnabled = toolConfiguration.Claude.Enabled,
            CodexEnabled = codexApiEnabled,
            CodexSubscriptionEnabled = toolConfiguration.Codex.Enabled && toolConfiguration.Codex.SubscriptionMode,
            AliasRoutes = routes,
            ClaudeModels = claudeModels,
            CodexModels = codexModels,
            FallbackProviders = fallbackProviders
        };
    }

    private void AddOriginalModel(Dictionary<string, ManagedRuntimeRoute> models, ManagedRuntimeRoute route, string client)
    {
        if (!models.TryAdd(route.ModelId, route)
            && toolConfiguration.ModelIdMode == ManagedModelIdMode.OriginalId)
            AppendInternalLog($"{client} model ID conflict: {route.ModelId}; using the first registration.");
    }

    private ManagedProviderBinding BuildManagedProviderBinding(ApiRouteKind protocol, int? providerId = null)
    {
        var config = providerId.HasValue ? providerConfigs.GetValueOrDefault(providerId.Value)
            : providerConfigs.Values.FirstOrDefault(p => p.RouteKind == protocol && !string.IsNullOrWhiteSpace(p.ProviderUrl)
                && providerApiKeys.ContainsKey(p.ProviderId));
        if (config == null || config.RouteKind != protocol || string.IsNullOrWhiteSpace(config.ProviderUrl))
            return new(null, $"Provider URL is not configured for {GetRouteKindDisplayName(protocol)}.");
        if (!providerApiKeys.TryGetValue(config.ProviderId, out var apiKey) || string.IsNullOrWhiteSpace(apiKey))
            return new(null, $"Provider API key is not stored for {GetRouteKindDisplayName(protocol)}.");
        try
        {
            return new(new ManagedProviderEndpoint(config.ProviderId, new Uri(ValidateProviderUrl(protocol, config.ProviderUrl)), apiKey, config.AnthropicVersion), string.Empty);
        }
        catch (InvalidOperationException ex)
        {
            return new(null, ex.Message);
        }
    }

    private bool TryResolveManagedRoute(byte[] requestBody, RelayRoute toolRoute, out RelayRoute resolvedRoute, out string error)
    {
        resolvedRoute = toolRoute;
        error = string.Empty;
        try
        {
            var snapshot = managedRuntimeSnapshot;
            var isCodex = toolRoute.FromProtocol == ApiRouteKind.Responses;
            if (!toolRoute.IsManagedTool || toolRoute.FromProtocol is not (ApiRouteKind.Responses or ApiRouteKind.AnthropicMessages))
            {
                error = "This request does not use a managed client route.";
                return false;
            }
            if (isCodex ? !snapshot.CodexEnabled : !snapshot.ClaudeEnabled)
            {
                error = "The requesting tool is not enabled.";
                return false;
            }
            using var document = JsonDocument.Parse(requestBody);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("model", out var modelElement)
                || modelElement.ValueKind != JsonValueKind.String)
            {
                error = "Managed tool request must contain a model ID.";
                return false;
            }

            var model = modelElement.GetString() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(model))
            {
                error = "Managed tool model ID cannot be empty.";
                return false;
            }
            ManagedRuntimeRoute? managedRoute;
            var originalModels = isCodex ? snapshot.CodexModels : snapshot.ClaudeModels;
            if (snapshot.ModelIdMode == ManagedModelIdMode.OriginalId && originalModels.TryGetValue(model, out managedRoute))
            {
                // Prefer a literal configured model ID, even if its name resembles a relay alias.
            }
            else if (snapshot.ModelIdMode == ManagedModelIdMode.ProtocolAlias || model.StartsWith(ManagedModelAliasPrefix + ":", StringComparison.Ordinal))
            {
                // Original-ID mode also accepts active aliases from sessions created before a switch.
                if (!TryParseManagedModelAlias(model, out _, out _, out _))
                {
                    error = "Managed tool model alias is malformed.";
                    return false;
                }
                if (!snapshot.AliasRoutes.TryGetValue(model, out managedRoute))
                {
                    error = "Managed tool model is not active or registered.";
                    return false;
                }
                if (isCodex ? !managedRoute.CodexAllowed : !managedRoute.ClaudeAllowed)
                {
                    error = "This model is not enabled for the requesting tool.";
                    return false;
                }
            }
            else
            {
                if (!snapshot.FallbackProviders.TryGetValue(toolRoute.FromProtocol, out var binding) || binding.Endpoint == null)
                {
                    error = binding?.Error ?? "Fallback provider is not configured.";
                    return false;
                }
                var endpoint = binding.Endpoint;
                managedRoute = new ManagedRuntimeRoute(model, toolRoute.FromProtocol, model, endpoint.ProviderId,
                    endpoint.ProviderUri, endpoint.ApiKey, endpoint.AnthropicVersion)
                {
                    ClaudeAllowed = !isCodex,
                    CodexAllowed = isCodex
                };
                AppendInternalLog($"Managed model {model} is not configured for {(isCodex ? "Codex" : "Claude Code")}; forwarding with incoming protocol {toolRoute.FromProtocol}.");
            }

            resolvedRoute = new RelayRoute(managedRoute.Protocol, toolRoute.FromProtocol, true, managedRoute, managedRoute.ProviderId);
            return true;
        }
        catch (JsonException ex)
        {
            error = $"Managed tool request JSON is invalid: {ex.Message}";
            return false;
        }
    }

    private void ApplyManagedConfiguration(ManagedToolKind tool, string targetPath, byte[] managedContent, byte[]? catalogContent = null)
    {
        Directory.CreateDirectory(managedConfigDirectory);
        var markerPath = GetManagedMarkerPath(tool);
        ManagedConfigurationApplyState? state = null;
        if (File.Exists(markerPath))
        {
            state = JsonSerializer.Deserialize<ManagedConfigurationApplyState>(File.ReadAllText(markerPath));
            if (state == null || string.IsNullOrWhiteSpace(state.TargetPath) || string.IsNullOrWhiteSpace(state.BackupPath))
            {
                throw new InvalidOperationException("Managed configuration marker is invalid.");
            }

            if (state.RestoreCompleted)
            {
                File.Delete(markerPath);
                state = null;
            }
            else if (!File.Exists(state.BackupPath) && state.TargetOriginallyExisted)
            {
                throw new InvalidOperationException("Managed configuration backup is missing; refusing to replace it.");
            }
        }

        if (state == null)
        {
            var backupPath = Path.Combine(managedConfigDirectory, $"{tool.ToString().ToLowerInvariant()}.backup");
            var targetExisted = File.Exists(targetPath);
            if (targetExisted)
            {
                File.Copy(targetPath, backupPath, true);
            }
            else if (File.Exists(backupPath))
            {
                File.Delete(backupPath);
            }

            state = new ManagedConfigurationApplyState
            {
                Tool = tool,
                TargetPath = targetPath,
                BackupPath = backupPath,
                TargetOriginallyExisted = targetExisted,
                AppliedAtUtc = DateTime.UtcNow
            };
        }

        if (catalogContent != null && state.CatalogPath == null)
        {
            state.CatalogPath = Path.Combine(Path.GetDirectoryName(targetPath)!, "apirelay-models.json");
            state.CatalogBackupPath = Path.Combine(managedConfigDirectory, "codex-catalog.backup");
            state.CatalogOriginallyExisted = File.Exists(state.CatalogPath);
            if (state.CatalogOriginallyExisted) File.Copy(state.CatalogPath, state.CatalogBackupPath, true);
        }
        WriteAllTextAtomically(markerPath, JsonSerializer.Serialize(state, new JsonSerializerOptions { WriteIndented = true }));
        if (catalogContent != null) WriteAllBytesAtomically(state.CatalogPath!, catalogContent);
        WriteAllBytesAtomically(targetPath, managedContent);
    }

    private bool RestoreManagedToolConfigurations()
    {
        var restored = true;
        foreach (var tool in Enum.GetValues<ManagedToolKind>())
        {
            var markerPath = GetManagedMarkerPath(tool);
            if (File.Exists(markerPath))
            {
                restored &= RestoreManagedToolConfiguration(markerPath);
            }
        }
        return restored;
    }

    private bool RestoreManagedToolConfiguration(string markerPath)
    {
        try
        {
            var state = JsonSerializer.Deserialize<ManagedConfigurationApplyState>(File.ReadAllText(markerPath));
            if (state == null || string.IsNullOrWhiteSpace(state.TargetPath))
            {
                throw new InvalidOperationException("Managed configuration marker is invalid.");
            }

            if (!state.RestoreCompleted)
            {
                RestoreManagedConfigurationFiles(state);
                state.RestoreCompleted = true;
                WriteAllTextAtomically(markerPath, JsonSerializer.Serialize(state, new JsonSerializerOptions { WriteIndented = true }));
            }

            if (File.Exists(state.BackupPath))
            {
                File.Delete(state.BackupPath);
            }
            if (File.Exists(state.CatalogBackupPath)) File.Delete(state.CatalogBackupPath);
            File.Delete(markerPath);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            AppendInternalException("Failed to restore managed tool configuration.", ex);
            return false;
        }
    }

    internal static void RestoreManagedConfigurationFiles(ManagedConfigurationApplyState state)
    {
        if (state.CatalogOriginallyExisted && !File.Exists(state.CatalogBackupPath))
            throw new FileNotFoundException("Managed catalog backup is missing.");
        if (state.TargetOriginallyExisted)
        {
            if (!File.Exists(state.BackupPath))
            {
                throw new FileNotFoundException("Managed configuration backup is missing.", state.BackupPath);
            }
            WriteAllBytesAtomically(state.TargetPath, File.ReadAllBytes(state.BackupPath));
        }
        else if (File.Exists(state.TargetPath))
        {
            File.Delete(state.TargetPath);
        }
        if (state.CatalogPath != null)
        {
            if (state.CatalogOriginallyExisted)
            {
                if (!File.Exists(state.CatalogBackupPath)) throw new FileNotFoundException("Managed catalog backup is missing.");
                WriteAllBytesAtomically(state.CatalogPath, File.ReadAllBytes(state.CatalogBackupPath));
            }
            else if (File.Exists(state.CatalogPath)) File.Delete(state.CatalogPath);
        }
    }

    private byte[] BuildClaudeSettings(Uri localUri)
    {
        var path = GetClaudeSettingsPath();
        var existingContent = File.Exists(path) ? File.ReadAllText(path) : string.Empty;
        return BuildClaudeSettingsContent(existingContent, localUri, toolConfiguration.Claude, toolConfiguration.ModelIdMode,
            RegisteredModels.ToDictionary(m => m.Alias, m => m.DisplayLabel, StringComparer.Ordinal));
    }

    internal static byte[] BuildClaudeSettingsContent(string existingContent, Uri localUri, ClaudeToolSettings settings,
        ManagedModelIdMode modelIdMode = ManagedModelIdMode.ProtocolAlias, IReadOnlyDictionary<string, string>? names = null)
    {
        JsonObject root;
        try
        {
            root = string.IsNullOrWhiteSpace(existingContent) ? new JsonObject() : JsonNode.Parse(existingContent) as JsonObject ?? new JsonObject();
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"Claude settings JSON is invalid: {ex.Message}", ex);
        }

        var env = root["env"] as JsonObject ?? new JsonObject();
        root["env"] = env;
        env["ANTHROPIC_BASE_URL"] = BuildLocalToolBaseUrl(localUri, "claude");
        env["ANTHROPIC_AUTH_TOKEN"] = "APIRELAY";
        SetClaudeModelEnvironment(env, "HAIKU", settings.HaikuModelAlias, modelIdMode, names);
        SetClaudeModelEnvironment(env, "SONNET", settings.SonnetModelAlias, modelIdMode, names);
        SetClaudeModelEnvironment(env, "OPUS", settings.OpusModelAlias, modelIdMode, names);
        env["ENABLE_TOOL_SEARCH"] = settings.EnableToolSearch ? "true" : "false";
        env["CLAUDE_CODE_EFFORT_LEVEL"] = settings.UseMaximumEffort ? "max" : "high";
        return Encoding.UTF8.GetBytes(root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    private byte[] BuildCodexSettings(Uri localUri)
    {
        var path = GetCodexSettingsPath();
        var existingContent = File.Exists(path) ? File.ReadAllText(path) : string.Empty;
        return BuildCodexSettingsContent(existingContent, localUri, toolConfiguration.Codex, toolConfiguration.ModelIdMode, GetCodexCatalogPath());
    }

    private static string? CodexConfiguredEffort(CodexToolSettings settings, ManagedModelIdMode mode)
    {
        var selected = settings.Candidates.FirstOrDefault(c => c.Alias == settings.ModelAlias);
        if (selected == null) return null;
        if (mode == ManagedModelIdMode.OriginalId)
            selected = settings.Candidates.First(c => c.ModelId == selected.ModelId);
        return ReasoningEfforts.TryParse(settings.ReasoningEffort, out var effort) && selected.SupportedEfforts.Contains(effort)
            ? effort.ToWire() : selected.ResolveDefaultEffort()?.ToWire();
    }

    // Check the original string: Uri silently normalizes alternate IP spellings, slashes and dot segments.
    private static bool IsSubscriptionListener(Uri uri) =>
        uri.IsAbsoluteUri && uri.IsLoopback && uri.Port > 0 && Regex.IsMatch(uri.OriginalString,
            @"\Ahttp://(?:127\.0\.0\.1|\[::1\]|localhost)(?::[0-9]{1,5})?(?:/(?!\.{1,2}(?:/|\z))[a-z0-9._~-]+)*/?\z",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static byte[] BuildCodexSettingsContent(string existingContent, Uri localUri, CodexToolSettings settings,
        ManagedModelIdMode modelIdMode = ManagedModelIdMode.ProtocolAlias, string? catalogPath = null)
    {
        TomlTable root;
        if (!string.IsNullOrWhiteSpace(existingContent))
        {
            root = TomlSerializer.Deserialize<TomlTable>(existingContent) ?? new TomlTable();
        }
        else
        {
            root = new TomlTable();
        }

        var providers = root.TryGetValue("model_providers", out var providersValue) && providersValue is TomlTable existingProviders
            ? existingProviders
            : new TomlTable();
        root["model_providers"] = providers;
        if (settings.SubscriptionMode)
        {
            if (!IsSubscriptionListener(localUri))
                throw new ArgumentException("Codex subscription mode requires a local loopback URL.", nameof(localUri));
            const string provider = "apirelay-subscription";
            root["model_provider"] = provider;
            // A local catalog overrides native model discovery. The original TOML is restored on stop.
            root.Remove("model_catalog_json");
            providers[provider] = new TomlTable
            {
                ["name"] = "APIRelay Subscription",
                ["wire_api"] = "responses",
                ["requires_openai_auth"] = true,
                ["supports_websockets"] = true,
                ["base_url"] = BuildLocalToolBaseUrl(localUri, CodexSubscriptionRoute)
            };
            return Encoding.UTF8.GetBytes(TomlSerializer.Serialize(root));
        }

        root["model_provider"] = "apirelay";
        root["model"] = GetManagedClientModelId(settings.ModelAlias, modelIdMode);
        var effort = CodexConfiguredEffort(settings, modelIdMode);
        if (string.IsNullOrEmpty(effort)) root.Remove("model_reasoning_effort");
        else root["model_reasoning_effort"] = effort;
        SetOptionalTomlInteger(root, "model_context_window", settings.ModelContextWindow);
        SetOptionalTomlInteger(root, "model_auto_compact_token_limit", settings.ModelAutoCompactTokenLimit);
        root["model_catalog_json"] = catalogPath ?? Path.Combine(GetCodexHome(), "apirelay-models.json");
        var relayProvider = new TomlTable();
        providers["apirelay"] = relayProvider;
        relayProvider["name"] = "APIRelay";
        relayProvider["wire_api"] = "responses";
        relayProvider["requires_openai_auth"] = settings.PreserveAccountLogin;
        relayProvider["experimental_bearer_token"] = "APIRELAY";
        relayProvider["base_url"] = BuildLocalToolBaseUrl(localUri, "codex/v1");
        return Encoding.UTF8.GetBytes(TomlSerializer.Serialize(root));
    }

    private static void SetClaudeModelEnvironment(JsonObject env, string tier, string alias, ManagedModelIdMode modelIdMode, IReadOnlyDictionary<string, string>? names)
    {
        env[$"ANTHROPIC_DEFAULT_{tier}_MODEL"] = GetManagedClientModelId(alias, modelIdMode);
        env[$"ANTHROPIC_DEFAULT_{tier}_MODEL_NAME"] = names?.GetValueOrDefault(alias)
            ?? (TryParseManagedModelAlias(alias, out _, out var modelId, out _) ? modelId : alias);
    }

    private static string BuildLocalToolBaseUrl(Uri localUri, string suffix)
    {
        return localUri.ToString().TrimEnd('/') + "/" + suffix.Trim('/');
    }

    private string GetManagedMarkerPath(ManagedToolKind tool) => Path.Combine(managedConfigDirectory, $"{tool.ToString().ToLowerInvariant()}.applied.json");
    private string GetClaudeSettingsPath() => Path.Combine(claudeHome, "settings.json");
    private string GetCodexSettingsPath() => Path.Combine(codexHome, "config.toml");

    private static void WriteAllBytesAtomically(string path, byte[] content)
    {
        var directory = Path.GetDirectoryName(path) ?? throw new InvalidOperationException("A storage directory is required.");
        Directory.CreateDirectory(directory);
        var temporaryPath = Path.Combine(directory, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllBytes(temporaryPath, content);
            File.Move(temporaryPath, path, true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }
}
