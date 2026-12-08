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
using Tomlyn;
using Tomlyn.Model;

namespace APIRelay;

internal sealed partial class RelayEngine
{
    private const string ManagedModelAliasPrefix = "apirelay-v1";
    private static readonly byte[] ProviderSecretEntropy = Encoding.UTF8.GetBytes("APIRelay.ProviderSecrets.v1");
    private void LoadProviderApiKeys()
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
                    providerApiKeys[secret.Protocol] = apiKey;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or FormatException or CryptographicException)
        {
            AppendInternalException("Failed to load protected provider credentials.", ex);
            providerApiKeys.Clear();
        }
    }

    private void SaveProviderApiKey(ApiRouteKind protocol, string apiKey)
    {
        var updated = new Dictionary<ApiRouteKind, string>(providerApiKeys);
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            updated.Remove(protocol);
        }
        else
        {
            updated[protocol] = apiKey.Trim();
        }
        SaveProviderApiKeys(updated);
    }

    private void SaveProviderApiKeys(IReadOnlyDictionary<ApiRouteKind, string> updated)
    {
        var secrets = updated
            .OrderBy(item => item.Key)
            .Select(item => new ProtectedProviderSecret
            {
                Protocol = item.Key,
                ProtectedValue = Convert.ToBase64String(ProtectedData.Protect(
                    Encoding.UTF8.GetBytes(item.Value),
                    ProviderSecretEntropy,
                    DataProtectionScope.CurrentUser))
            })
            .ToList();
        WriteAllTextAtomically(secretsPath, JsonSerializer.Serialize(secrets, new JsonSerializerOptions { WriteIndented = true }));
        providerApiKeys.Clear();
        foreach (var entry in updated) providerApiKeys[entry.Key] = entry.Value;
    }

    private static string CreateManagedModelAlias(ApiRouteKind protocol, string modelId)
    {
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
        return $"{ManagedModelAliasPrefix}:{protocolToken}:{encodedModelId}";
    }

    private static bool TryParseManagedModelAlias(string alias, out ApiRouteKind protocol, out string modelId)
    {
        protocol = default;
        modelId = string.Empty;

        var parts = alias.Split(':');
        if (parts.Length != 3 || !parts[0].Equals(ManagedModelAliasPrefix, StringComparison.Ordinal))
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
            return !string.IsNullOrWhiteSpace(modelId) && CreateManagedModelAlias(protocol, modelId).Equals(alias, StringComparison.Ordinal);
        }
        catch (FormatException)
        {
            modelId = string.Empty;
            return false;
        }
    }

    private static string GetManagedClientModelId(string alias, ManagedModelIdMode modelIdMode) =>
        modelIdMode == ManagedModelIdMode.OriginalId && TryParseManagedModelAlias(alias, out _, out var modelId)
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

            var models = ParseModelListResponse(body)
                .Where(model => !string.IsNullOrWhiteSpace(model.Id))
                .GroupBy(model => model.Id, StringComparer.Ordinal)
                .Select(group => group.First())
                .OrderBy(model => model.Id, StringComparer.OrdinalIgnoreCase)
                .ToList();
            return models.Count == 0
                ? new ModelDiscoveryResult(models, "The provider returned no recognizable models.")
                : new ModelDiscoveryResult(models, string.Empty);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException or JsonException)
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
        var claudeAliases = toolConfiguration.Claude.Enabled
            ? new[] { toolConfiguration.Claude.HaikuModelAlias, toolConfiguration.Claude.SonnetModelAlias, toolConfiguration.Claude.OpusModelAlias }
            : Array.Empty<string>();
        var codexCandidates = toolConfiguration.Codex.Enabled
            ? toolConfiguration.Codex.Candidates.ToArray()
            : Array.Empty<CodexCandidate>();

        foreach (var alias in claudeAliases.Concat(codexCandidates.Select(c => c.Alias)).Distinct(StringComparer.Ordinal))
        {
            if (!TryParseManagedModelAlias(alias, out var protocol, out var modelId))
            {
                throw new InvalidOperationException($"Managed model alias is invalid: {alias}");
            }

            var inClaude = claudeAliases.Contains(alias, StringComparer.Ordinal);
            var inCodex = codexCandidates.Any(c => c.Alias == alias);
            if (inClaude && !registeredModels.Any(model => model.Protocol == protocol && StringComparer.Ordinal.Equals(model.ModelId, modelId)))
                throw new InvalidOperationException($"Managed model is not registered for Claude Code: {GetRouteKindDisplayName(protocol)} / {modelId}");
            if (!inClaude && !inCodex)
                throw new InvalidOperationException($"Managed model is not configured: {GetRouteKindDisplayName(protocol)} / {modelId}");
            var binding = BuildManagedProviderBinding(protocol);
            var endpoint = binding.Endpoint ?? throw new InvalidOperationException(binding.Error);

            routes[alias] = new ManagedRuntimeRoute(
                alias,
                protocol,
                modelId,
                endpoint.ProviderUri,
                endpoint.ApiKey,
                endpoint.AnthropicVersion)
            {
                ClaudeAllowed = inClaude,
                CodexAllowed = inCodex,
                CodexEfforts = inCodex ? codexCandidates.First(c => c.Alias == alias).SupportedEfforts.ToArray() : null,
                CodexMaxOutputTokens = inCodex ? codexCandidates.First(c => c.Alias == alias).MaxOutputTokens : null
            };
        }

        // Each client's order is independent: Claude tiers, then Codex's candidate order.
        var claudeModels = new Dictionary<string, ManagedRuntimeRoute>(StringComparer.Ordinal);
        var codexModels = new Dictionary<string, ManagedRuntimeRoute>(StringComparer.Ordinal);
        foreach (var alias in claudeAliases) AddOriginalModel(claudeModels, routes[alias], "Claude Code");
        foreach (var candidate in codexCandidates) AddOriginalModel(codexModels, routes[candidate.Alias], "Codex");
        var fallbackProviders = new Dictionary<ApiRouteKind, ManagedProviderBinding>();
        if (toolConfiguration.ModelIdMode == ManagedModelIdMode.OriginalId)
        {
            // Missing fallback credentials must not prevent configured cross-protocol models from working.
            if (toolConfiguration.Claude.Enabled)
                fallbackProviders[ApiRouteKind.AnthropicMessages] = BuildManagedProviderBinding(ApiRouteKind.AnthropicMessages);
            if (toolConfiguration.Codex.Enabled)
                fallbackProviders[ApiRouteKind.Responses] = BuildManagedProviderBinding(ApiRouteKind.Responses);
        }
        managedRuntimeSnapshot = new ManagedRuntimeSnapshot
        {
            ModelIdMode = toolConfiguration.ModelIdMode,
            ClaudeEnabled = toolConfiguration.Claude.Enabled,
            CodexEnabled = toolConfiguration.Codex.Enabled,
            AliasRoutes = routes,
            ClaudeModels = claudeModels,
            CodexModels = codexModels,
            FallbackProviders = fallbackProviders
        };
    }

    private void AddOriginalModel(Dictionary<string, ManagedRuntimeRoute> models, ManagedRuntimeRoute route, string client)
    {
        if (!models.TryAdd(route.ModelId, route) && models[route.ModelId].Protocol != route.Protocol
            && toolConfiguration.ModelIdMode == ManagedModelIdMode.OriginalId)
            AppendInternalLog($"{client} model ID conflict: {route.ModelId}; using first configured protocol {models[route.ModelId].Protocol}.");
    }

    private ManagedProviderBinding BuildManagedProviderBinding(ApiRouteKind protocol)
    {
        if (!providerConfigs.TryGetValue(protocol, out var config) || string.IsNullOrWhiteSpace(config.ProviderUrl))
            return new(null, $"Provider URL is not configured for {GetRouteKindDisplayName(protocol)}.");
        if (!providerApiKeys.TryGetValue(protocol, out var apiKey) || string.IsNullOrWhiteSpace(apiKey))
            return new(null, $"Provider API key is not stored for {GetRouteKindDisplayName(protocol)}.");
        try
        {
            return new(new ManagedProviderEndpoint(new Uri(ValidateProviderUrl(protocol, config.ProviderUrl)), apiKey, config.AnthropicVersion), string.Empty);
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
            else if (snapshot.ModelIdMode == ManagedModelIdMode.ProtocolAlias || TryParseManagedModelAlias(model, out _, out _))
            {
                // Original-ID mode also accepts active aliases from sessions created before a switch.
                if (!TryParseManagedModelAlias(model, out _, out _))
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
                managedRoute = new ManagedRuntimeRoute(model, toolRoute.FromProtocol, model,
                    endpoint.ProviderUri, endpoint.ApiKey, endpoint.AnthropicVersion)
                {
                    ClaudeAllowed = !isCodex,
                    CodexAllowed = isCodex
                };
                AppendInternalLog($"Managed model {model} is not configured for {(isCodex ? "Codex" : "Claude Code")}; forwarding with incoming protocol {toolRoute.FromProtocol}.");
            }

            resolvedRoute = new RelayRoute(managedRoute.Protocol, toolRoute.FromProtocol, true, managedRoute);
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
        return BuildClaudeSettingsContent(existingContent, localUri, toolConfiguration.Claude, toolConfiguration.ModelIdMode);
    }

    internal static byte[] BuildClaudeSettingsContent(string existingContent, Uri localUri, ClaudeToolSettings settings,
        ManagedModelIdMode modelIdMode = ManagedModelIdMode.ProtocolAlias)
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
        SetClaudeModelEnvironment(env, "HAIKU", settings.HaikuModelAlias, modelIdMode);
        SetClaudeModelEnvironment(env, "SONNET", settings.SonnetModelAlias, modelIdMode);
        SetClaudeModelEnvironment(env, "OPUS", settings.OpusModelAlias, modelIdMode);
        env["ENABLE_TOOL_SEARCH"] = settings.EnableToolSearch ? "true" : "false";
        env["CLAUDE_CODE_EFFORT_LEVEL"] = settings.UseMaximumEffort ? "max" : "high";
        return Encoding.UTF8.GetBytes(root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    private byte[] BuildCodexSettings(Uri localUri)
    {
        var path = GetCodexSettingsPath();
        var existingContent = File.Exists(path) ? File.ReadAllText(path) : string.Empty;
        return BuildCodexSettingsContent(existingContent, localUri, toolConfiguration.Codex, toolConfiguration.ModelIdMode);
    }

    internal static byte[] BuildCodexSettingsContent(string existingContent, Uri localUri, CodexToolSettings settings,
        ManagedModelIdMode modelIdMode = ManagedModelIdMode.ProtocolAlias)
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

        root["model_provider"] = "apirelay";
        root["model"] = GetManagedClientModelId(settings.ModelAlias, modelIdMode);
        root["model_reasoning_effort"] = "high";
        SetOptionalTomlInteger(root, "model_context_window", settings.ModelContextWindow);
        SetOptionalTomlInteger(root, "model_auto_compact_token_limit", settings.ModelAutoCompactTokenLimit);
        root["model_catalog_json"] = GetCodexCatalogPath();
        var providers = root.TryGetValue("model_providers", out var providersValue) && providersValue is TomlTable existingProviders
            ? existingProviders
            : new TomlTable();
        root["model_providers"] = providers;
        var relayProvider = new TomlTable();
        providers["apirelay"] = relayProvider;
        relayProvider["name"] = "APIRelay";
        relayProvider["wire_api"] = "responses";
        relayProvider["requires_openai_auth"] = settings.PreserveAccountLogin;
        relayProvider["experimental_bearer_token"] = "APIRELAY";
        relayProvider["base_url"] = BuildLocalToolBaseUrl(localUri, "codex/v1");
        return Encoding.UTF8.GetBytes(TomlSerializer.Serialize(root));
    }

    private static void SetClaudeModelEnvironment(JsonObject env, string tier, string alias, ManagedModelIdMode modelIdMode)
    {
        env[$"ANTHROPIC_DEFAULT_{tier}_MODEL"] = GetManagedClientModelId(alias, modelIdMode);
        env[$"ANTHROPIC_DEFAULT_{tier}_MODEL_NAME"] = TryParseManagedModelAlias(alias, out _, out var modelId) ? modelId : alias;
    }

    private static string BuildLocalToolBaseUrl(Uri localUri, string suffix)
    {
        return localUri.ToString().TrimEnd('/') + "/" + suffix.Trim('/');
    }

    private string GetManagedMarkerPath(ManagedToolKind tool) => Path.Combine(managedConfigDirectory, $"{tool.ToString().ToLowerInvariant()}.applied.json");
    private static string GetClaudeSettingsPath() => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "settings.json");
    private static string GetCodexSettingsPath() => Path.Combine(GetCodexHome(), "config.toml");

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
