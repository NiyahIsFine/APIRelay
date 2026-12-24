using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace APIRelay;

internal sealed partial class RelayEngine
{
    // The mapping is request-local and deterministic, including when old calls appear in history.
    // Reserved prefixes avoid collisions with user-supplied function names.
    private sealed record AnthropicToolBinding(string Name, string? Namespace, string ProviderName, bool IsCustom, bool WrapArguments = false);

    private sealed class ProtocolCompatibilityException(string message) : Exception(message);

    private sealed class AnthropicToolMap
    {
        public JsonArray Tools { get; } = [];
        private readonly Dictionary<string, AnthropicToolBinding> bySource = new(StringComparer.Ordinal);
        private readonly Dictionary<string, AnthropicToolBinding> byProvider = new(StringComparer.Ordinal);

        public AnthropicToolMap(JsonArray? tools)
        {
            if (tools != null) AddTools(tools, null);
        }

        public AnthropicToolBinding ResolveSource(string name, string? ns, bool custom = false)
        {
            if (string.IsNullOrWhiteSpace(name))
                throw new ProtocolCompatibilityException("工具调用缺少工具名称。");
            return bySource.TryGetValue(SourceKey(name, ns), out var binding)
                ? binding : new(name, ns, ProviderToolName(name, ns), custom);
        }

        public AnthropicToolBinding ResolveProvider(string name) =>
            byProvider.TryGetValue(name, out var binding) ? binding : new(name, null, name, false);

        private static string SourceKey(string name, string? ns) => $"{ns}\0{name}";

        private static string ProviderToolName(string name, string? ns)
        {
            if (string.IsNullOrEmpty(ns) && name.Length <= 128 && !name.StartsWith("ar_", StringComparison.Ordinal)
                && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-'))
                return name;
            return "ar_" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(SourceKey(name, ns)))).ToLowerInvariant();
        }

        private void AddTools(JsonArray tools, string? ns)
        {
            foreach (var node in tools)
            {
                if (node is not JsonObject tool)
                    throw new ProtocolCompatibilityException("工具声明必须是对象。");
                var type = NodeString(tool, "type");
                var name = NodeString(tool, "name");
                if (type == "namespace")
                {
                    if (string.IsNullOrWhiteSpace(name) || tool["tools"] is not JsonArray children)
                        throw new ProtocolCompatibilityException("工具命名空间缺少名称或内部工具。");
                    AddTools(children, string.IsNullOrEmpty(ns) ? name : ns + "." + name);
                    continue;
                }
                if (type is "web_search" or "web_search_preview")
                {
                    if (tool["external_web_access"] is JsonValue access && access.TryGetValue<bool>(out var allowed) && !allowed)
                        throw new ProtocolCompatibilityException("Claude 原生搜索不能实现 external_web_access=false，不能擅自启用外网搜索。");
                    if (ns != null)
                        throw new ProtocolCompatibilityException("命名空间中的服务端搜索工具不受支持。");
                    var search = new JsonObject { ["type"] = "web_search_20250305", ["name"] = "web_search" };
                    if (tool["filters"] is JsonObject filters && filters["allowed_domains"] != null)
                        search["allowed_domains"] = filters["allowed_domains"]!.DeepClone();
                    if (tool["user_location"] is JsonObject location)
                    {
                        var converted = (JsonObject)location.DeepClone();
                        converted["type"] = "approximate";
                        search["user_location"] = converted;
                    }
                    if (Tools.OfType<JsonObject>().Any(t => NodeString(t, "name") == "web_search"))
                        throw new ProtocolCompatibilityException("搜索工具名称重复。");
                    Tools.Add(search);
                    continue;
                }
                var definition = tool;
                if (type == "function" && tool["function"] is JsonObject function) definition = function;
                name = NodeString(definition, "name");
                if (type is not ("function" or "custom") && !(type.Length == 0 && tool["input_schema"] != null))
                    throw new ProtocolCompatibilityException($"Claude 协议暂不支持工具类型“{type}”，不能原样转发。");
                if (string.IsNullOrWhiteSpace(name))
                    throw new ProtocolCompatibilityException("工具声明缺少名称。");
                var binding = new AnthropicToolBinding(name, ns, ProviderToolName(name, ns), type == "custom");
                var description = NodeString(definition, "description");
                JsonNode schema;
                if (binding.IsCustom)
                {
                    schema = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject { ["input"] = new JsonObject { ["type"] = "string", ["description"] = "The exact, unmodified custom tool input." } },
                        ["required"] = new JsonArray("input"),
                        ["additionalProperties"] = false
                    };
                    if (tool["format"] != null)
                        description += "\nThe input string must obey this original tool format:\n" + tool["format"]!.ToJsonString();
                }
                else
                {
                    schema = (definition["parameters"] ?? definition["input_schema"]
                        ?? new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() }).DeepClone();
                    if (schema is not JsonObject obj)
                        throw new ProtocolCompatibilityException($"工具“{name}”的输入 schema 必须是 object。");
                    if (obj.ContainsKey("oneOf") || obj.ContainsKey("anyOf") || obj.ContainsKey("allOf") || obj.ContainsKey("$ref"))
                    {
                        schema = WrapAnthropicArgumentsSchema(obj);
                        binding = binding with { WrapArguments = true };
                        description += "\nAnthropic adapter: pass the original tool parameters inside the required arguments object. Do not add other top-level fields.";
                    }
                    else if (NodeString(obj, "type") != "object")
                        throw new ProtocolCompatibilityException($"工具“{name}”的输入 schema 必须是 object。");
                }
                if (!bySource.TryAdd(SourceKey(name, ns), binding) || !byProvider.TryAdd(binding.ProviderName, binding))
                    throw new ProtocolCompatibilityException($"工具名称重复：{ns}.{name}");
                Tools.Add(new JsonObject { ["name"] = binding.ProviderName, ["description"] = description, ["input_schema"] = schema });
            }
            if (Tools.OfType<JsonObject>().Count(t => NodeString(t, "name") == "web_search") > 1)
                throw new ProtocolCompatibilityException("搜索工具与客户端工具名称冲突。");
        }
    }

    private static string NodeString(JsonObject obj, string key) =>
        obj[key] is JsonValue v && v.TryGetValue<string>(out var text) ? text : string.Empty;

    private static JsonObject WrapAnthropicArgumentsSchema(JsonObject original)
    {
        var nested = (JsonObject)original.DeepClone();
        var wrapper = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject { ["arguments"] = nested },
            ["required"] = new JsonArray("arguments"),
            ["additionalProperties"] = false
        };
        // Retain the original resource URI/dialect at the new document root. Local JSON
        // pointers must now address the nested arguments schema, including pointers in $defs.
        foreach (var key in new[] { "$id", "$schema" })
            if (nested.Remove(key, out var metadata)) wrapper[key] = metadata;
        RebaseArgumentsSchemaReferences(nested, isRoot: true);
        return wrapper;
    }

    private static void RebaseArgumentsSchemaReferences(JsonNode? node, bool isRoot = false)
    {
        if (node is JsonArray schemas)
        {
            foreach (var schema in schemas) RebaseArgumentsSchemaReferences(schema);
            return;
        }
        if (node is not JsonObject obj || (!isRoot && obj.ContainsKey("$id"))) return;
        foreach (var key in new[] { "$ref", "$dynamicRef", "$recursiveRef" })
        {
            var reference = NodeString(obj, key);
            if (reference == "#" || reference.StartsWith("#/", StringComparison.Ordinal))
                obj[key] = "#/properties/arguments" + reference[1..];
        }
        // Walk schema locations only: examples/defaults/enum values are user data and
        // may legitimately contain a literal "$ref" that must not be rewritten.
        foreach (var key in new[] { "$defs", "definitions", "properties", "patternProperties", "dependentSchemas", "dependencies" })
            if (obj[key] is JsonObject map)
                foreach (var (_, schema) in map)
                    if (schema is JsonObject) RebaseArgumentsSchemaReferences(schema);
        foreach (var key in new[]
        {
            "allOf", "anyOf", "oneOf", "prefixItems", "items", "additionalItems",
            "additionalProperties", "unevaluatedItems", "unevaluatedProperties",
            "contains", "propertyNames", "not", "if", "then", "else", "contentSchema"
        })
            RebaseArgumentsSchemaReferences(obj[key]);
    }

    private static AnthropicToolMap ReadAnthropicToolMap(byte[] requestBody)
    {
        var root = JsonNode.Parse(requestBody) as JsonObject;
        if (root?["tools"] != null && root["tools"] is not JsonArray)
            throw new ProtocolCompatibilityException("tools 必须是数组。");
        return new(root?["tools"] as JsonArray);
    }

    internal static byte[] BuildAnthropicResponsesRequest(byte[] requestBody)
    {
        var root = JsonNode.Parse(requestBody) as JsonObject
            ?? throw new ProtocolCompatibilityException("Responses 请求必须是 JSON 对象。");
        if (root["tools"] != null && root["tools"] is not JsonArray)
            throw new ProtocolCompatibilityException("tools 必须是数组。");
        var map = new AnthropicToolMap(root["tools"] as JsonArray);
        var result = new JsonObject
        {
            ["model"] = root["model"]?.DeepClone(),
            ["max_tokens"] = root["max_output_tokens"]?.DeepClone() ?? root["max_tokens"]?.DeepClone() ?? JsonValue.Create(DefaultAnthropicMaxTokens)
        };
        if (result["max_tokens"] is JsonValue limit && limit.TryGetValue<int>(out var maxTokens) && maxTokens <= 0)
            result["max_tokens"] = DefaultAnthropicMaxTokens;
        foreach (var property in new[] { "stream", "temperature", "top_p" })
            if (root[property] != null) result[property] = root[property]!.DeepClone();
        var system = new JsonArray();
        AddAnthropicText(system, root["instructions"]);
        var messages = new JsonArray();
        if (root["input"] is JsonValue inputText)
            AddAnthropicMessage(messages, "user", ConvertResponsesContent(inputText));
        else if (root["input"] is JsonArray input)
        {
            foreach (var node in input)
            {
                if (node is not JsonObject item)
                    throw new ProtocolCompatibilityException("Responses input 项必须是对象。");
                var type = NodeString(item, "type");
                switch (type)
                {
                    case "function_call":
                    case "custom_tool_call":
                        var binding = map.ResolveSource(NodeString(item, "name"), NullIfEmpty(NodeString(item, "namespace")), type == "custom_tool_call");
                        JsonNode args = type == "custom_tool_call"
                            ? new JsonObject { ["input"] = NodeString(item, "input") }
                            : ParseToolArguments(NodeString(item, "arguments"));
                        if (binding.WrapArguments) args = new JsonObject { ["arguments"] = args };
                        AddAnthropicMessage(messages, "assistant", new JsonArray(new JsonObject
                        {
                            ["type"] = "tool_use", ["id"] = NodeString(item, "call_id"),
                            ["name"] = binding.ProviderName, ["input"] = args
                        }));
                        break;
                    case "function_call_output":
                    case "custom_tool_call_output":
                        AddAnthropicMessage(messages, "user", new JsonArray(new JsonObject
                        {
                            ["type"] = "tool_result", ["tool_use_id"] = NodeString(item, "call_id"),
                            ["content"] = ConvertResponsesContent(item["output"])
                        }));
                        break;
                    case "reasoning":
                        // Encrypted OpenAI reasoning is not portable to Anthropic.
                        break;
                    case "web_search_call":
                        AddAnthropicMessage(messages, "assistant", new JsonArray(new JsonObject
                        {
                            ["type"] = "text", ["text"] = "Previous web search: " + item["action"]?.ToJsonString()
                        }));
                        break;
                    case "":
                    case "message":
                        var role = NodeString(item, "role");
                        var content = ConvertResponsesContent(item["content"]);
                        if (role is "system" or "developer")
                            foreach (var block in content) system.Add(block?.DeepClone());
                        else
                            AddAnthropicMessage(messages, role == "assistant" ? "assistant" : "user", content);
                        break;
                    default:
                        throw new ProtocolCompatibilityException($"Claude 协议暂不支持 Responses input 类型“{type}”。");
                }
            }
        }
        if (system.Count > 0) result["system"] = system;
        if (messages.Count == 0)
            throw new ProtocolCompatibilityException("Claude 请求至少需要一条非空用户或助手消息。");
        result["messages"] = messages;
        if (map.Tools.Count > 0) result["tools"] = map.Tools;
        if (map.Tools.Count > 0 && root["tool_choice"] is JsonValue choice && choice.TryGetValue<string>(out var mode))
            result["tool_choice"] = new JsonObject { ["type"] = mode switch
            {
                "required" => "any", "none" => "none", "auto" => "auto",
                _ => throw new ProtocolCompatibilityException($"不支持的 tool_choice：{mode}")
            } };
        else if (map.Tools.Count > 0 && root["tool_choice"] is JsonObject selected)
        {
            var name = NodeString(selected, "name");
            if (selected["function"] is JsonObject fn) name = NodeString(fn, "name");
            if (string.IsNullOrEmpty(name))
                throw new ProtocolCompatibilityException("Claude 协议不支持此 tool_choice 结构。");
            result["tool_choice"] = new JsonObject { ["type"] = "tool", ["name"] = map.ResolveSource(name, NullIfEmpty(NodeString(selected, "namespace"))).ProviderName };
        }
        if (map.Tools.Count > 0 && root["parallel_tool_calls"] is JsonValue parallel && parallel.TryGetValue<bool>(out var enabled))
        {
            result["tool_choice"] ??= new JsonObject { ["type"] = "auto" };
            ((JsonObject)result["tool_choice"]!)["disable_parallel_tool_use"] = !enabled;
        }
        return Encoding.UTF8.GetBytes(result.ToJsonString());
    }

    private static string? NullIfEmpty(string text) => string.IsNullOrEmpty(text) ? null : text;

    private static JsonObject ParseToolArguments(string arguments)
    {
        try
        {
            return JsonNode.Parse(string.IsNullOrEmpty(arguments) ? "{}" : arguments) as JsonObject
                ?? throw new ProtocolCompatibilityException("工具参数必须是 JSON 对象。");
        }
        catch (JsonException) { throw new ProtocolCompatibilityException("工具参数不是有效的 JSON 对象。"); }
    }

    private static void AddAnthropicText(JsonArray target, JsonNode? content)
    {
        foreach (var block in ConvertResponsesContent(content)) target.Add(block?.DeepClone());
    }

    private static JsonArray ConvertResponsesContent(JsonNode? content)
    {
        var result = new JsonArray();
        if (content == null) return result;
        if (content is JsonValue value && value.TryGetValue<string>(out var text))
        {
            result.Add(new JsonObject { ["type"] = "text", ["text"] = text });
            return result;
        }
        if (content is not JsonArray parts)
            throw new ProtocolCompatibilityException("消息或工具结果的 content 格式不受支持。");
        foreach (var node in parts)
        {
            if (node is not JsonObject part)
                throw new ProtocolCompatibilityException("消息 content 项必须是对象。");
            var type = NodeString(part, "type");
            if (type is "input_text" or "output_text" or "text")
                result.Add(new JsonObject { ["type"] = "text", ["text"] = NodeString(part, "text") });
            else if (type is "input_image" or "image_url")
            {
                var url = NodeString(part, "image_url");
                if (part["image_url"] is JsonObject imageUrl) url = NodeString(imageUrl, "url");
                JsonObject source;
                if (url.StartsWith("data:", StringComparison.Ordinal) && url.IndexOf(";base64,", StringComparison.Ordinal) is var separator && separator > 5)
                    source = new JsonObject { ["type"] = "base64", ["media_type"] = url[5..separator], ["data"] = url[(separator + 8)..] };
                else if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http")
                    source = new JsonObject { ["type"] = "url", ["url"] = url };
                else
                    throw new ProtocolCompatibilityException("Claude 图片输入必须是 URL 或 base64 data URL，不能转发 OpenAI file_id。");
                result.Add(new JsonObject { ["type"] = "image", ["source"] = source });
            }
            else
                throw new ProtocolCompatibilityException($"Claude 协议暂不支持消息 content 类型“{type}”。");
        }
        return result;
    }

    private static void AddAnthropicMessage(JsonArray messages, string role, JsonArray content)
    {
        if (content.Count == 0) return;
        if (messages.LastOrDefault() is JsonObject previous && NodeString(previous, "role") == role && previous["content"] is JsonArray blocks)
            foreach (var block in content) blocks.Add(block?.DeepClone());
        else
            messages.Add(new JsonObject { ["role"] = role, ["content"] = content });
    }

    private static JsonObject ReadUpstreamError(byte[] body, int statusCode = 200)
    {
        JsonObject? error = null;
        try
        {
            if (JsonNode.Parse(body) is JsonObject root)
            {
                var source = root["error"] ?? (root["response"] as JsonObject)?["error"];
                if (source is JsonObject obj) error = (JsonObject)obj.DeepClone();
                else if (source is JsonValue text) error = new JsonObject { ["message"] = text.ToString() };
            }
        }
        catch (JsonException) { }
        error ??= new JsonObject
        {
            ["message"] = body.Length == 0 ? $"Upstream returned HTTP {statusCode}." : Encoding.UTF8.GetString(body),
            ["type"] = "upstream_error",
            ["code"] = "upstream_http_" + statusCode
        };
        // Some gateways wrap their actual error as JSON inside error.message.
        for (var depth = 0; depth < 4; depth++)
        {
            try
            {
                if (JsonNode.Parse(NodeString(error, "message")) is not JsonObject nested || nested["error"] is not JsonObject inner) break;
                var original = error;
                error = (JsonObject)inner.DeepClone();
                error["upstream_error"] = original;
            }
            catch (JsonException) { break; }
        }
        if (string.IsNullOrWhiteSpace(NodeString(error, "message"))) error["message"] = $"Upstream returned HTTP {statusCode}.";
        error["type"] ??= "upstream_error";
        error["code"] ??= NodeString(error, "type");
        return error;
    }

    private static bool ContainsProtocolError(byte[] body)
    {
        try
        {
            var root = JsonNode.Parse(body) as JsonObject;
            return root?["error"] != null || (root?["response"] as JsonObject)?["error"] != null;
        }
        catch (JsonException) { return false; }
    }

    private static ClientResponseBody BuildProtocolErrorResponse(byte[] body, ApiRouteKind protocol, int statusCode = 200)
    {
        var error = ReadUpstreamError(body, statusCode);
        var result = new JsonObject { ["error"] = error };
        if (protocol == ApiRouteKind.AnthropicMessages) result["type"] = "error";
        return new(Encoding.UTF8.GetBytes(result.ToJsonString()), "application/json; charset=utf-8");
    }

    private static JsonObject BuildResponsesToolItem(AnthropicToolBinding binding, string callId, JsonObject input, string id, string status = "completed")
    {
        var item = new JsonObject
        {
            ["id"] = id, ["type"] = binding.IsCustom ? "custom_tool_call" : "function_call",
            ["call_id"] = callId, ["name"] = binding.Name
        };
        if (binding.Namespace != null) item["namespace"] = binding.Namespace;
        if (binding.IsCustom)
        {
            if (input["input"] is not JsonValue raw || !raw.TryGetValue<string>(out var text))
                throw new ProtocolCompatibilityException("Claude custom 工具调用缺少字符串 input。");
            item["input"] = text;
        }
        else
        {
            item["arguments"] = UnwrapAnthropicToolArguments(binding, input).ToJsonString();
            item["status"] = status;
        }
        return item;
    }

    internal static byte[] ConvertAnthropicResponsesJson(byte[] responseBody, byte[] requestBody)
    {
        if (ContainsProtocolError(responseBody)) return BuildProtocolErrorResponse(responseBody, ApiRouteKind.Responses).Body;
        var root = JsonNode.Parse(responseBody) as JsonObject
            ?? throw new ProtocolCompatibilityException("Claude 响应必须是 JSON 对象。");
        var map = ReadAnthropicToolMap(requestBody);
        var output = new JsonArray();
        var searchCalls = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        if (root["content"] is JsonArray content)
        {
            foreach (var node in content)
            {
                if (node is not JsonObject block) continue;
                var type = NodeString(block, "type");
                if (type == "text")
                {
                    var text = NodeString(block, "text");
                    output.Add(new JsonObject
                    {
                        ["id"] = "msg_" + Guid.NewGuid().ToString("N"), ["type"] = "message", ["role"] = "assistant", ["status"] = "completed",
                        ["content"] = new JsonArray(new JsonObject
                        {
                            ["type"] = "output_text", ["text"] = text, ["annotations"] = ConvertSearchCitations(block["citations"] as JsonArray, 0, text.Length)
                        })
                    });
                }
                else if (type == "tool_use")
                    output.Add(BuildResponsesToolItem(map.ResolveProvider(NodeString(block, "name")), NodeString(block, "id"),
                        block["input"] as JsonObject ?? new JsonObject(), "fc_" + Guid.NewGuid().ToString("N")));
                else if (type == "server_tool_use" && NodeString(block, "name") == "web_search")
                {
                    var search = BuildSearchOutput(NodeString(block, "id"), block["input"] as JsonObject, "in_progress");
                    searchCalls[NodeString(block, "id")] = search;
                    output.Add(search);
                }
                else if (type == "web_search_tool_result" && searchCalls.TryGetValue(NodeString(block, "tool_use_id"), out var search))
                    CompleteSearchOutput(search, block);
            }
        }
        var usage = root["usage"] as JsonObject ?? new JsonObject();
        var cached = usage["cache_read_input_tokens"]?.GetValue<long>() ?? 0;
        var inputTokens = (usage["input_tokens"]?.GetValue<long>() ?? 0) + cached + (usage["cache_creation_input_tokens"]?.GetValue<long>() ?? 0);
        var outputTokens = usage["output_tokens"]?.GetValue<long>() ?? 0;
        var result = new JsonObject
        {
            ["id"] = NodeString(root, "id"), ["object"] = "response", ["created_at"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            ["status"] = NodeString(root, "stop_reason") == "max_tokens" ? "incomplete" : "completed",
            ["model"] = root["model"]?.DeepClone() ?? (JsonNode.Parse(requestBody) as JsonObject)?["model"]?.DeepClone(),
            ["output"] = output, ["usage"] = new JsonObject
            {
                ["input_tokens"] = inputTokens, ["output_tokens"] = outputTokens, ["total_tokens"] = inputTokens + outputTokens,
                ["input_tokens_details"] = new JsonObject { ["cached_tokens"] = cached }
            }
        };
        if (NodeString(result, "id").Length == 0) result["id"] = "resp_" + Guid.NewGuid().ToString("N");
        if (NodeString(result, "status") == "incomplete") result["incomplete_details"] = new JsonObject { ["reason"] = "max_output_tokens" };
        return Encoding.UTF8.GetBytes(result.ToJsonString());
    }

    private static JsonArray ConvertSearchCitations(JsonArray? citations, int start, int end)
    {
        var result = new JsonArray();
        if (citations != null)
            foreach (var citation in citations.OfType<JsonObject>())
                if (!string.IsNullOrEmpty(NodeString(citation, "url")))
                    result.Add(new JsonObject
                    {
                        ["type"] = "url_citation", ["url"] = NodeString(citation, "url"), ["title"] = NodeString(citation, "title"),
                        ["start_index"] = start, ["end_index"] = end
                    });
        return result;
    }

    private static JsonObject BuildSearchOutput(string id, JsonObject? input, string status) => new()
    {
        ["id"] = id, ["type"] = "web_search_call", ["status"] = status,
        ["action"] = new JsonObject { ["type"] = "search", ["query"] = input == null ? "" : NodeString(input, "query") }
    };

    private static void CompleteSearchOutput(JsonObject search, JsonObject block)
    {
        search["status"] = "completed";
        if (block["content"] is JsonObject error && NodeString(error, "type") == "web_search_tool_result_error")
            throw new ProtocolCompatibilityException("上游搜索工具执行失败：" + NodeString(error, "error_code"));
    }

    private static JsonObject BuildResponsesStreamToolItem(ToolCallStreamState call, string status)
    {
        var binding = call.Binding ?? new AnthropicToolBinding(call.Name, null, call.Name, false);
        var item = new JsonObject
        {
            ["id"] = call.ResponsesItemId, ["type"] = binding.IsCustom ? "custom_tool_call" : "function_call",
            ["call_id"] = call.Id, ["name"] = binding.Name
        };
        if (binding.Namespace != null) item["namespace"] = binding.Namespace;
        if (binding.IsCustom) item["input"] = status == "in_progress" ? "" : ReadCustomToolInput(call);
        else
        {
            item["status"] = status;
            item["arguments"] = status == "in_progress" ? "" : ReadFunctionToolArguments(call);
        }
        return item;
    }

    private static JsonObject UnwrapAnthropicToolArguments(AnthropicToolBinding binding, JsonObject input) =>
        !binding.WrapArguments ? input : input["arguments"] as JsonObject
            ?? throw new ProtocolCompatibilityException("Claude 适配工具调用缺少 arguments 对象。");

    private static string ReadFunctionToolArguments(ToolCallStreamState call) =>
        call.Binding?.WrapArguments == true
            ? UnwrapAnthropicToolArguments(call.Binding, ParseToolArguments(call.Arguments.ToString())).ToJsonString()
            : call.Arguments.ToString();

    private static string ReadCustomToolInput(ToolCallStreamState call)
    {
        var input = ParseToolArguments(call.Arguments.ToString());
        if (input["input"] is JsonValue value && value.TryGetValue<string>(out var text)) return text;
        throw new ProtocolCompatibilityException("Claude custom 工具调用缺少字符串 input。");
    }

    private static string BuildStreamingFailureEvent(ApiRouteKind protocol, StreamingProtocolConversionState state, JsonObject error)
    {
        if (state.TerminalSent) return string.Empty;
        state.ErrorObject = error;
        state.ErrorMessage = NodeString(error, "message");
        state.FinishReason = "error";
        state.TerminalSent = true;
        if (protocol == ApiRouteKind.Responses)
        {
            // Do not include incomplete tool arguments in a failed response.
            var response = new JsonObject
            {
                ["id"] = string.IsNullOrEmpty(state.Id) ? "resp_" + Guid.NewGuid().ToString("N") : state.Id,
                ["object"] = "response", ["created_at"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                ["status"] = "failed", ["model"] = state.Model, ["output"] = new JsonArray(),
                ["error"] = error.DeepClone()
            };
            return BuildResponsesSseEvent("response.failed", new { type = "response.failed", response });
        }
        if (protocol == ApiRouteKind.AnthropicMessages)
            return BuildAnthropicSseEvent("error", new { type = "error", error });
        return "data: " + new JsonObject { ["error"] = error.DeepClone() }.ToJsonString() + "\n\n";
    }

    private static string ConvertAnthropicResponsesStreamingEvent(JsonElement rootElement, StreamingProtocolConversionState state)
    {
        var root = JsonNode.Parse(rootElement.GetRawText()) as JsonObject;
        if (root == null) return string.Empty;
        var index = root["index"]?.GetValue<int>() ?? 0;
        var type = NodeString(root, "type");
        try
        {
            switch (type)
            {
                case "message_start":
                    if (root["message"] is JsonObject message)
                    {
                        state.Id = NodeString(message, "id");
                        if (!string.IsNullOrEmpty(NodeString(message, "model"))) state.Model = NodeString(message, "model");
                        if (TryReadUsage(JsonSerializer.SerializeToElement(message), out var usage))
                            state.Usage = MergeUsage(state.Usage, usage);
                    }
                    return BuildStreamingCreatedEvent(ApiRouteKind.Responses, state);
                case "content_block_start":
                    if (root["content_block"] is not JsonObject block) return string.Empty;
                    var blockType = NodeString(block, "type");
                    if (blockType == "tool_use")
                    {
                        var call = state.GetOrCreateToolCall(index, NodeString(block, "id"), NodeString(block, "name"));
                        call.Binding = state.AnthropicTools.ResolveProvider(call.Name);
                        if (block["input"] is JsonObject initial && initial.Count > 0)
                            call.Arguments.Append(initial.ToJsonString());
                        state.FinishReason = "tool_calls";
                        return BuildResponsesToolCallStartEvent(state, call);
                    }
                    if (blockType == "server_tool_use" && NodeString(block, "name") == "web_search")
                    {
                        var search = BuildSearchOutput(NodeString(block, "id"), block["input"] as JsonObject, "in_progress");
                        var outputIndex = state.NextResponsesOutputIndex++;
                        state.ServerOutputs[outputIndex] = search;
                        state.SearchBlocks[index] = search;
                        state.SearchArguments[index] = new StringBuilder();
                        return BuildResponsesSseEvent("response.output_item.added", new { type = "response.output_item.added", output_index = outputIndex, item = search });
                    }
                    if (blockType == "web_search_tool_result")
                    {
                        var search = state.ServerOutputs.Values.FirstOrDefault(s => NodeString(s, "id") == NodeString(block, "tool_use_id"));
                        if (search != null) CompleteSearchOutput(search, block);
                        return string.Empty;
                    }
                    if (blockType == "text")
                    {
                        state.TextBlockStarts[index] = state.ResponsesText.Length;
                        state.TextBlockCitations[index] = (JsonArray?)block["citations"]?.DeepClone() ?? [];
                        return BuildStreamingTextDeltaEvent(ApiRouteKind.Responses, state, NodeString(block, "text"));
                    }
                    if (blockType is "thinking" or "redacted_thinking") return string.Empty;
                    throw new ProtocolCompatibilityException($"Claude 返回了不受支持的内容块“{blockType}”。");
                case "content_block_delta":
                    if (root["delta"] is not JsonObject delta) return string.Empty;
                    var deltaType = NodeString(delta, "type");
                    if (deltaType == "input_json_delta")
                    {
                        var partial = NodeString(delta, "partial_json");
                        if (state.SearchArguments.TryGetValue(index, out var searchArgs))
                        {
                            searchArgs.Append(partial);
                            return string.Empty;
                        }
                        if (!state.TryGetToolCall(index, out var call))
                            throw new ProtocolCompatibilityException("Claude 返回了没有对应 tool_use 的参数分片。");
                        call.HasArgumentsDelta = true;
                        return BuildStreamingToolCallArgumentsDeltaEvent(ApiRouteKind.Responses, state, call, partial);
                    }
                    if (deltaType == "citations_delta" && delta["citation"] is JsonObject citation)
                    {
                        if (state.TextBlockCitations.TryGetValue(index, out var citations)) citations.Add(citation.DeepClone());
                        return string.Empty;
                    }
                    return deltaType == "text_delta"
                        ? BuildStreamingTextDeltaEvent(ApiRouteKind.Responses, state, NodeString(delta, "text")) : string.Empty;
                case "content_block_stop":
                    if (state.TryGetToolCall(index, out var stopped))
                    {
                        if (stopped.Arguments.Length == 0) stopped.Arguments.Append("{}");
                        ParseToolArguments(stopped.Arguments.ToString());
                        stopped.Closed = true;
                        if (stopped.Binding?.WrapArguments == true && !stopped.WrappedArgumentsSent)
                        {
                            var originalArguments = ReadFunctionToolArguments(stopped);
                            stopped.WrappedArgumentsSent = true;
                            return BuildResponsesSseEvent("response.function_call_arguments.delta", new
                            {
                                type = "response.function_call_arguments.delta", item_id = stopped.ResponsesItemId,
                                output_index = stopped.ResponsesOutputIndex, delta = originalArguments
                            });
                        }
                        if (stopped.Binding?.IsCustom == true && !stopped.CustomInputSent)
                        {
                            var text = ReadCustomToolInput(stopped);
                            stopped.CustomInputSent = true;
                            return BuildResponsesSseEvent("response.custom_tool_call_input.delta", new
                            {
                                type = "response.custom_tool_call_input.delta", item_id = stopped.ResponsesItemId,
                                output_index = stopped.ResponsesOutputIndex, delta = text
                            });
                        }
                    }
                    if (state.SearchArguments.TryGetValue(index, out var arguments) && arguments.Length > 0)
                        state.SearchBlocks[index]["action"] = new JsonObject { ["type"] = "search", ["query"] = NodeString(ParseToolArguments(arguments.ToString()), "query") };
                    if (state.TextBlockStarts.TryGetValue(index, out var start) && state.TextBlockCitations.TryGetValue(index, out var blockCitations))
                        foreach (var annotation in ConvertSearchCitations(blockCitations, start, state.ResponsesText.Length))
                            state.ResponseAnnotations.Add(annotation?.DeepClone());
                    return string.Empty;
                case "message_delta":
                    if (root["delta"] is JsonObject messageDelta)
                    {
                        var stop = NodeString(messageDelta, "stop_reason");
                        if (stop.Length > 0) state.FinishReason = ConvertAnthropicStopReasonToOpenAi(stop);
                    }
                    if (TryReadUsage(rootElement, out var deltaUsage))
                        state.Usage = MergeUsage(state.Usage, deltaUsage);
                    state.Usage = state.Usage with
                    {
                        TotalTokens = Math.Max(state.Usage.TotalTokens, state.Usage.PromptTokens + state.Usage.CompletionTokens
                            + (state.Usage.CacheTokensSeparateFromInput ? state.Usage.CacheCreationTokens : 0))
                    };
                    return string.Empty;
                case "message_stop":
                    if (state.ToolCalls.Any(call => !call.Closed))
                        throw new ProtocolCompatibilityException("Claude 流结束时仍有未完成的工具参数。");
                    state.ProviderCompleted = true;
                    return string.Empty;
                default:
                    return string.Empty; // ping and other transport-only events.
            }
        }
        catch (Exception ex) when (ex is ProtocolCompatibilityException or JsonException)
        {
            return BuildStreamingFailureEvent(ApiRouteKind.Responses, state, new JsonObject
            {
                ["message"] = ex.Message, ["code"] = "invalid_upstream_response", ["type"] = "upstream_error"
            });
        }
    }

    private static string AddResponsesSequenceNumbers(string payload, StreamingProtocolConversionState state)
    {
        if (payload.Length == 0) return payload;
        var lines = payload.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            if (!lines[i].StartsWith("data: ", StringComparison.Ordinal)) continue;
            if (JsonNode.Parse(lines[i][6..]) is not JsonObject data) continue;
            data["sequence_number"] = state.NextSequenceNumber++;
            lines[i] = "data: " + data.ToJsonString();
        }
        return string.Join('\n', lines);
    }
}
