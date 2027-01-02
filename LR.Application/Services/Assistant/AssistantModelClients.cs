using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

using Microsoft.Extensions.Options;

using LR.Core.Models;

namespace LR.Application.Services.Assistant;

public sealed class LocalGatewayAssistantModel
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IOptionsMonitor<AssistantOptions> _options;
    private readonly IOptionsMonitor<GatewaySettings> _gatewaySettings;

    public LocalGatewayAssistantModel(
        IHttpClientFactory httpClientFactory,
        IOptionsMonitor<AssistantOptions> options,
        IOptionsMonitor<GatewaySettings> gatewaySettings)
    {
        _httpClientFactory = httpClientFactory;
        _options = options;
        _gatewaySettings = gatewaySettings;
    }

    public async Task<AssistantModelTurn> StreamChatAsync(
        string model,
        IReadOnlyList<AssistantMessage> history,
        string systemPrompt,
        IReadOnlyList<AssistantToolDefinition> tools,
        Func<string, Task> onDelta,
        CancellationToken ct)
    {
        var opts = _options.CurrentValue;
        var baseUrl = ResolveBaseUrl(opts);
        var url = baseUrl.TrimEnd('/') + "/v1/chat/completions";

        var messages = new List<object> { new Dictionary<string, object?> { ["role"] = "system", ["content"] = systemPrompt } };
        foreach (var m in history)
        {
            if (m.Role == "assistant" && m.ToolCalls is { Count: > 0 })
            {
                var callList = m.ToolCalls.Select(tc => new Dictionary<string, object?>
                {
                    ["id"] = tc.Id,
                    ["type"] = "function",
                    ["function"] = new Dictionary<string, object?> { ["name"] = tc.Name, ["arguments"] = tc.Arguments },
                }).ToList();
                messages.Add(new Dictionary<string, object?>
                {
                    ["role"] = "assistant",
                    ["content"] = string.IsNullOrEmpty(m.Content) ? null : m.Content,
                    ["tool_calls"] = callList,
                });
            }
            else if (m.Role == "tool")
            {
                messages.Add(new Dictionary<string, object?>
                {
                    ["role"] = "tool",
                    ["tool_call_id"] = m.ToolCallId ?? string.Empty,
                    ["content"] = m.Content ?? string.Empty,
                });
            }
            else
            {
                messages.Add(new Dictionary<string, object?> { ["role"] = m.Role, ["content"] = m.Content ?? string.Empty });
            }
        }

        var payload = new Dictionary<string, object?>
        {
            ["model"] = model,
            ["messages"] = messages,
            ["stream"] = true,
            ["user"] = "router-assistant",
        };
        if (tools.Count > 0)
        {
            payload["tools"] = tools.Select(t => new Dictionary<string, object?>
            {
                ["type"] = "function",
                ["function"] = new Dictionary<string, object?>
                {
                    ["name"] = t.Name,
                    ["description"] = t.Description,
                    ["parameters"] = t.ParametersSchema,
                },
            }).ToList();
            payload["tool_choice"] = "auto";
            payload["parallel_tool_calls"] = false;
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Content = new StringContent(JsonSerializer.Serialize(payload, AssistantJson.Compact), Encoding.UTF8, "application/json");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        request.Headers.TryAddWithoutValidation(AssistantInternalRequest.HeaderName, AssistantInternalRequest.HeaderValue);
        if (!string.IsNullOrWhiteSpace(opts.LocalGatewayApiKey))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", opts.LocalGatewayApiKey.Trim());

        var client = _httpClientFactory.CreateClient("AssistantLocal");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
        {
            var body = await ReadLimitedAsync(response.Content, 4096, ct);
            throw new AssistantModelException($"Local gateway returned HTTP {(int)response.StatusCode}: {ExtractError(body)}");
        }

        var turn = new AssistantModelTurn();
        var content = new StringBuilder();
        var calls = new Dictionary<int, AssistantToolCall>();

        var mediaType = response.Content.Headers.ContentType?.MediaType ?? string.Empty;
        if (!mediaType.Contains("event-stream", StringComparison.OrdinalIgnoreCase))
        {
            var body = await ReadLimitedAsync(response.Content, 256 * 1024, ct);
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("choices", out var cs) && cs.ValueKind == JsonValueKind.Array && cs.GetArrayLength() > 0)
            {
                var choice = cs[0];
                if (choice.TryGetProperty("finish_reason", out var fr) && fr.ValueKind == JsonValueKind.String)
                    turn.FinishReason = fr.GetString();
                if (choice.TryGetProperty("message", out var msg) && msg.ValueKind == JsonValueKind.Object)
                {
                    var text = ReadContentString(msg);
                    if (!string.IsNullOrEmpty(text))
                    {
                        content.Append(text);
                        await onDelta(text);
                    }
                    if (msg.TryGetProperty("tool_calls", out var tcs) && tcs.ValueKind == JsonValueKind.Array)
                    {
                        var idx = 0;
                        foreach (var tc in tcs.EnumerateArray())
                        {
                            var call = new AssistantToolCall
                            {
                                Id = tc.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "",
                                Name = tc.TryGetProperty("function", out var f1) && f1.TryGetProperty("name", out var n1) ? n1.GetString() ?? "" : "",
                                Arguments = tc.TryGetProperty("function", out var f2) && f2.TryGetProperty("arguments", out var a1) ? a1.GetString() ?? "{}" : "{}",
                            };
                            if (string.IsNullOrEmpty(call.Id)) call.Id = $"call_{idx}_{Guid.NewGuid():N}";
                            calls[idx++] = call;
                        }
                    }
                }
            }
            turn.Content = content.ToString();
            turn.ToolCalls = calls.OrderBy(kv => kv.Key).Select(kv => kv.Value).ToList();
            return turn;
        }

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        while (!ct.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(ct);
            if (line is null) break;
            if (line.Length == 0 || !line.StartsWith("data:", StringComparison.Ordinal)) continue;
            var data = line[5..].Trim();
            if (data.Length == 0) continue;
            if (data == "[DONE]") break;
            JsonDocument doc;
            try { doc = JsonDocument.Parse(data); }
            catch (JsonException) { continue; }
            using (doc)
            {
                if (!doc.RootElement.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
                    continue;
                var choice = choices[0];
                if (choice.TryGetProperty("finish_reason", out var fr) && fr.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(fr.GetString()))
                    turn.FinishReason = fr.GetString();
                if (!choice.TryGetProperty("delta", out var delta) || delta.ValueKind != JsonValueKind.Object)
                    continue;
                if (delta.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String)
                {
                    var text = c.GetString();
                    if (!string.IsNullOrEmpty(text))
                    {
                        content.Append(text);
                        await onDelta(text);
                    }
                }
                if (delta.TryGetProperty("tool_calls", out var tcs) && tcs.ValueKind == JsonValueKind.Array)
                {
                    foreach (var tc in tcs.EnumerateArray())
                    {
                        var idx = tc.TryGetProperty("index", out var idxEl) && idxEl.TryGetInt32(out var i) ? i : 0;
                        if (!calls.TryGetValue(idx, out var acc))
                        {
                            acc = new AssistantToolCall { Id = string.Empty, Name = string.Empty, Arguments = string.Empty };
                            calls[idx] = acc;
                        }
                        if (tc.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(idEl.GetString()) && string.IsNullOrEmpty(acc.Id))
                            acc.Id = idEl.GetString()!;
                        if (tc.TryGetProperty("function", out var fn) && fn.ValueKind == JsonValueKind.Object)
                        {
                            if (fn.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String)
                                acc.Name += nameEl.GetString() ?? "";
                            if (fn.TryGetProperty("arguments", out var argsEl) && argsEl.ValueKind == JsonValueKind.String)
                                acc.Arguments += argsEl.GetString() ?? "";
                        }
                    }
                }
            }
        }

        turn.Content = content.ToString();
        turn.ToolCalls = calls.OrderBy(kv => kv.Key).Select(kv =>
        {
            var call = kv.Value;
            if (string.IsNullOrEmpty(call.Id)) call.Id = $"call_{kv.Key}_{Guid.NewGuid():N}";
            if (string.IsNullOrWhiteSpace(call.Arguments)) call.Arguments = "{}";
            return call;
        }).ToList();
        return turn;
    }

    private string ResolveBaseUrl(AssistantOptions opts)
    {
        if (!string.IsNullOrWhiteSpace(opts.LocalGatewayBaseUrl)) return opts.LocalGatewayBaseUrl.Trim();
        var gw = _gatewaySettings.CurrentValue;
        var port = gw.RoutingPort > 0 ? gw.RoutingPort : gw.Port;
        if (port <= 0) port = 8080;
        return $"http://127.0.0.1:{port}";
    }

    private static string ReadContentString(JsonElement message)
    {
        if (!message.TryGetProperty("content", out var content)) return string.Empty;
        if (content.ValueKind == JsonValueKind.String) return content.GetString() ?? string.Empty;
        if (content.ValueKind == JsonValueKind.Array)
        {
            var sb = new StringBuilder();
            foreach (var part in content.EnumerateArray())
                if (part.ValueKind == JsonValueKind.Object && part.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String)
                    sb.Append(t.GetString());
            return sb.ToString();
        }
        return string.Empty;
    }

    private static async Task<string> ReadLimitedAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct);
        using var ms = new MemoryStream();
        var buffer = new byte[8192];
        while (ms.Length < maxBytes)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, maxBytes - (int)ms.Length)), ct);
            if (read <= 0) break;
            ms.Write(buffer, 0, read);
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static string ExtractError(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out var err))
            {
                if (err.ValueKind == JsonValueKind.String) return err.GetString() ?? "error";
                if (err.ValueKind == JsonValueKind.Object && err.TryGetProperty("message", out var m)) return m.GetString() ?? "error";
            }
        }
        catch { }
        var trimmed = body.Trim();
        return trimmed.Length > 500 ? trimmed[..500] + "…" : trimmed;
    }
}

public sealed record OpenCodeModelOption(
    string ProviderId,
    string ModelId,
    string Name,
    string Status,
    bool IsDefault,
    int? ContextLimit,
    int? OutputLimit);

public sealed record OpenCodeStatus(
    bool Configured,
    bool Healthy,
    string BaseUrl,
    string? Version,
    string? ModelId,
    string? ProviderId,
    string? ModelLabel,
    bool CloudWarning,
    string? Error,
    string? DefaultProviderId = null,
    string? DefaultModelId = null,
    IReadOnlyList<OpenCodeModelOption>? Models = null);

public sealed class OpenCodeApiAssistantModel
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IOptionsMonitor<AssistantOptions> _options;
    private readonly ILogger<OpenCodeApiAssistantModel> _logger;

    public OpenCodeApiAssistantModel(
        IHttpClientFactory httpClientFactory,
        IOptionsMonitor<AssistantOptions> options,
        ILogger<OpenCodeApiAssistantModel> logger)
    {
        _httpClientFactory = httpClientFactory;
        _options = options;
        _logger = logger;
    }

    private static readonly string[] DeniedToolActions =
    [
        "bash", "edit", "write", "read", "glob", "grep", "webfetch", "task", "subagent",
        "browser", "apply_patch", "shell", "patch", "skill", "todowrite", "question", "list", "lsp",
    ];

    private sealed record ResolvedConnection(string BaseUrl, string? Password);

    private ResolvedConnection ResolveConnection(AssistantOptions opts)
    {
        var baseUrl = string.IsNullOrWhiteSpace(opts.OpenCodeBaseUrl) ? "http://127.0.0.1:49374" : opts.OpenCodeBaseUrl.Trim();
        var password = opts.OpenCodePassword;
        if (string.IsNullOrWhiteSpace(password))
            password = Environment.GetEnvironmentVariable("LR_ASSISTANT_OPENCODE_PASSWORD")
                       ?? Environment.GetEnvironmentVariable("OPENCODE_PASSWORD");
        if (string.IsNullOrWhiteSpace(password) && !string.IsNullOrWhiteSpace(opts.OpenCodeServiceFile))
        {
            try
            {
                var path = ExpandHome(opts.OpenCodeServiceFile.Trim());
                if (File.Exists(path))
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(path));
                    if (doc.RootElement.TryGetProperty("password", out var p) && p.ValueKind == JsonValueKind.String)
                        password = p.GetString();
                }
            }
            catch
            {
                // fall through — unconfigured
            }
        }
        return new ResolvedConnection(baseUrl.TrimEnd('/'), string.IsNullOrWhiteSpace(password) ? null : password);
    }

    private static string ExpandHome(string path)
    {
        if (path == "~") return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (path.StartsWith("~/") || path.StartsWith("~\\"))
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path[2..]);
        return path;
    }

    private static AuthenticationHeaderValue? BasicAuth(string? password) =>
        password is null ? null : new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes("opencode:" + password)));

    private HttpClient NewClient() => _httpClientFactory.CreateClient("AssistantOpenCode");

    private static HttpRequestMessage MakeRequest(HttpMethod method, string url, string? password, string? jsonBody = null)
    {
        var req = new HttpRequestMessage(method, url);
        var auth = BasicAuth(password);
        if (auth is not null) req.Headers.Authorization = auth;
        if (jsonBody is not null)
            req.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
        return req;
    }

    public async Task<OpenCodeStatus> GetStatusAsync(CancellationToken ct)
    {
        var opts = _options.CurrentValue;
        var conn = ResolveConnection(opts);
        if (string.IsNullOrWhiteSpace(conn.Password))
            return new OpenCodeStatus(false, false, conn.BaseUrl, null, null, null, null, false, "OpenCode service password not configured (Assistant:OpenCodeServiceFile or LR_ASSISTANT_OPENCODE_PASSWORD).");

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(3));
            using var client = NewClient();
            using var infoReq = MakeRequest(HttpMethod.Get, conn.BaseUrl + "/api/info", conn.Password);
            using var infoResp = await client.SendAsync(infoReq, cts.Token);
            if (!infoResp.IsSuccessStatusCode)
                return new OpenCodeStatus(true, false, conn.BaseUrl, null, null, null, null, false, $"OpenCode API returned HTTP {(int)infoResp.StatusCode}.");
            var infoBody = await infoResp.Content.ReadAsStringAsync(cts.Token);
            string? version = null;
            try
            {
                using var doc = JsonDocument.Parse(infoBody);
                if (doc.RootElement.TryGetProperty("version", out var v)) version = v.GetString();
            }
            catch { }

            string? modelId = null, providerId = null, modelName = null;
            try
            {
                using var modelReq = MakeRequest(HttpMethod.Get, conn.BaseUrl + "/api/model/default", conn.Password);
                using var modelResp = await client.SendAsync(modelReq, cts.Token);
                if (modelResp.IsSuccessStatusCode)
                {
                    var modelBody = await modelResp.Content.ReadAsStringAsync(cts.Token);
                    using var mdoc = JsonDocument.Parse(modelBody);
                    if (mdoc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
                    {
                        if (data.TryGetProperty("modelID", out var mid)) modelId = mid.GetString();
                        if (data.TryGetProperty("id", out var id)) modelId ??= id.GetString();
                        if (data.TryGetProperty("providerID", out var pid)) providerId = pid.GetString();
                        if (data.TryGetProperty("name", out var nm)) modelName = nm.GetString();
                    }
                }
            }
            catch { /* model info optional */ }

            var models = new List<OpenCodeModelOption>();
            try
            {
                using var listReq = MakeRequest(HttpMethod.Get, conn.BaseUrl + "/api/model", conn.Password);
                using var listResp = await client.SendAsync(listReq, cts.Token);
                if (listResp.IsSuccessStatusCode)
                {
                    var listBody = await listResp.Content.ReadAsStringAsync(cts.Token);
                    using var ldoc = JsonDocument.Parse(listBody);
                    if (ldoc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in data.EnumerateArray())
                        {
                            if (item.ValueKind != JsonValueKind.Object) continue;
                            if (item.TryGetProperty("enabled", out var en) && en.ValueKind == JsonValueKind.False) continue;
                            var pid = item.TryGetProperty("providerID", out var pEl) ? pEl.GetString() : null;
                            var mid = item.TryGetProperty("modelID", out var mEl) ? mEl.GetString()
                                : item.TryGetProperty("id", out var iEl) ? iEl.GetString() : null;
                            if (string.IsNullOrWhiteSpace(pid) || string.IsNullOrWhiteSpace(mid)) continue;
                            var nm = item.TryGetProperty("name", out var nEl) ? nEl.GetString() : null;
                            var st = item.TryGetProperty("status", out var sEl) ? sEl.GetString() : null;
                            int? ctxLimit = null, outLimit = null;
                            if (item.TryGetProperty("limit", out var lim) && lim.ValueKind == JsonValueKind.Object)
                            {
                                if (lim.TryGetProperty("context", out var cEl) && cEl.TryGetInt32(out var c)) ctxLimit = c;
                                if (lim.TryGetProperty("output", out var oEl) && oEl.TryGetInt32(out var o)) outLimit = o;
                            }
                            var isDefault = string.Equals(pid, providerId, StringComparison.OrdinalIgnoreCase)
                                            && string.Equals(mid, modelId, StringComparison.OrdinalIgnoreCase);
                            models.Add(new OpenCodeModelOption(pid, mid, nm ?? mid, st ?? "active", isDefault, ctxLimit, outLimit));
                        }
                    }
                }
            }
            catch { /* model list optional; base health still works */ }

            var cloud = !string.IsNullOrWhiteSpace(providerId) && !string.Equals(providerId, "local", StringComparison.OrdinalIgnoreCase);
            var label = modelId is null ? null : $"{modelName ?? modelId} ({providerId ?? "?"})";
            return new OpenCodeStatus(true, true, conn.BaseUrl, version, modelId, providerId, label, cloud, null, providerId, modelId, models);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new OpenCodeStatus(true, false, conn.BaseUrl, null, null, null, null, false, ex.Message, null, null, []);
        }
    }

    public async Task<string> PromptAsync(
        AssistantConversation conversation,
        string promptText,
        Func<string, Task> onDelta,
        CancellationToken ct)
    {
        var opts = _options.CurrentValue;
        var conn = ResolveConnection(opts);
        if (string.IsNullOrWhiteSpace(conn.Password))
            throw new AssistantModelException("OpenCode API is not configured (missing password).");

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (opts.TurnTimeoutSeconds > 0)
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(opts.TurnTimeoutSeconds));
        var token = timeoutCts.Token;

        try
        {
            using var client = NewClient();
            var sessionId = conversation.OpenCodeSessionId;
            if (string.IsNullOrWhiteSpace(sessionId))
                sessionId = await CreateSessionAsync(client, conn, token, conversation.OpenCodeProvider, conversation.OpenCodeModel);
            conversation.OpenCodeSessionId = sessionId;

            var baselineId = await GetLatestAssistantMessageIdAsync(client, conn, sessionId, token);

            var promptBody = JsonSerializer.Serialize(new Dictionary<string, object?> { ["text"] = promptText });
            using var promptReq = MakeRequest(HttpMethod.Post, $"{conn.BaseUrl}/api/session/{sessionId}/prompt", conn.Password, promptBody);
            using var promptResp = await client.SendAsync(promptReq, token);
            if (!promptResp.IsSuccessStatusCode)
            {
                var body = await ReadLimitedAsync(promptResp.Content, 4096, token);
                throw new AssistantModelException($"OpenCode API prompt failed (HTTP {(int)promptResp.StatusCode}): {ExtractOpenCodeError(body)}");
            }

            var lastText = string.Empty;
            var startedAt = DateTimeOffset.UtcNow;
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(250, token);
                using var msgReq = MakeRequest(HttpMethod.Get, $"{conn.BaseUrl}/api/session/{sessionId}/message?type=assistant&order=desc&limit=3", conn.Password);
                using var msgResp = await client.SendAsync(msgReq, token);
                if (!msgResp.IsSuccessStatusCode) continue;
                var msgBody = await msgResp.Content.ReadAsStringAsync(token);
                using var doc = JsonDocument.Parse(msgBody);
                if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array || data.GetArrayLength() == 0)
                    continue;
                var msg = data[0];
                var id = msg.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
                if (id is null || id == baselineId) continue;

                var text = ExtractAssistantText(msg);
                if (text != lastText)
                {
                    var delta = text.StartsWith(lastText, StringComparison.Ordinal) ? text[lastText.Length..] : text;
                    if (delta.Length > 0)
                    {
                        await onDelta(delta);
                        lastText = text;
                    }
                }

                var hasCompleted = msg.TryGetProperty("time", out var timeEl) && timeEl.ValueKind == JsonValueKind.Object &&
                                   timeEl.TryGetProperty("completed", out var compEl) && compEl.ValueKind == JsonValueKind.Number;
                var hasFinish = msg.TryGetProperty("finish", out var finishEl) && finishEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(finishEl.GetString());
                if (hasCompleted || hasFinish)
                {
                    var finish = hasFinish ? finishEl.GetString() : null;
                    if (string.Equals(finish, "error", StringComparison.OrdinalIgnoreCase) || msg.TryGetProperty("error", out var errEl) && errEl.ValueKind is JsonValueKind.Object or JsonValueKind.String)
                    {
                        var errMsg = msg.TryGetProperty("error", out var e2) ? FormatStructuredError(e2) : "OpenCode assistant message finished with error.";
                        throw new AssistantModelException(errMsg);
                    }
                    if (text.Length == 0)
                        return "(OpenCode returned no text response.)";
                    return text;
                }
                if (DateTimeOffset.UtcNow - startedAt > TimeSpan.FromMinutes(15))
                    throw new AssistantModelException("OpenCode API timed out waiting for the session response.");
            }
            throw new AssistantModelException("OpenCode API request was cancelled.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            if (!string.IsNullOrWhiteSpace(conversation.OpenCodeSessionId))
                await TryInterruptAsync(conn, conversation.OpenCodeSessionId);
            throw new AssistantModelException("OpenCode API timed out waiting for a response.");
        }
        catch (OperationCanceledException)
        {
            if (!string.IsNullOrWhiteSpace(conversation.OpenCodeSessionId))
                await TryInterruptAsync(conn, conversation.OpenCodeSessionId);
            throw;
        }
    }

    private async Task<string> CreateSessionAsync(HttpClient client, ResolvedConnection conn, CancellationToken ct, string? providerId, string? modelId)
    {
        var opts = _options.CurrentValue;
        var body = new Dictionary<string, object?>
        {
            ["agent"] = string.IsNullOrWhiteSpace(opts.OpenCodeAgent) ? "plan" : opts.OpenCodeAgent,
            ["title"] = "Router assistant",
            ["permissions"] = DeniedToolActions.Select(a => new Dictionary<string, object?>
            {
                ["action"] = a,
                ["resource"] = "*",
                ["effect"] = "deny",
            }).ToList(),
        };
        if (!string.IsNullOrWhiteSpace(providerId) && !string.IsNullOrWhiteSpace(modelId))
        {
            body["model"] = new Dictionary<string, object?>
            {
                ["providerID"] = providerId,
                ["id"] = modelId,
            };
        }
        using var req = MakeRequest(HttpMethod.Post, conn.BaseUrl + "/api/session", conn.Password, JsonSerializer.Serialize(body));
        using var resp = await client.SendAsync(req, ct);
        var text = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new AssistantModelException($"OpenCode API session create failed (HTTP {(int)resp.StatusCode}): {ExtractOpenCodeError(text)}");
        using var doc = JsonDocument.Parse(text);
        if (doc.RootElement.TryGetProperty("data", out var data) && data.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
            return id.GetString()!;
        if (doc.RootElement.TryGetProperty("id", out var rootId) && rootId.ValueKind == JsonValueKind.String)
            return rootId.GetString()!;
        throw new AssistantModelException("OpenCode API session create returned no session id.");
    }

    private async Task<string?> GetLatestAssistantMessageIdAsync(HttpClient client, ResolvedConnection conn, string sessionId, CancellationToken ct)
    {
        try
        {
            using var req = MakeRequest(HttpMethod.Get, $"{conn.BaseUrl}/api/session/{sessionId}/message?type=assistant&order=desc&limit=1", conn.Password);
            using var resp = await client.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return null;
            var text = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array && data.GetArrayLength() > 0 &&
                data[0].TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
                return id.GetString();
        }
        catch { }
        return null;
    }

    public async Task DeleteSessionAsync(string? sessionId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return;
        var opts = _options.CurrentValue;
        var conn = ResolveConnection(opts);
        if (string.IsNullOrWhiteSpace(conn.Password)) return;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(3));
            using var client = NewClient();
            using var req = MakeRequest(HttpMethod.Delete, $"{conn.BaseUrl}/api/session/{sessionId}", conn.Password);
            using var resp = await client.SendAsync(req, cts.Token);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to delete OpenCode assistant session {SessionId}", sessionId);
        }
    }

    private async Task TryInterruptAsync(ResolvedConnection conn, string sessionId)
    {
        if (string.IsNullOrWhiteSpace(conn.Password)) return;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            using var client = NewClient();
            using var req = MakeRequest(HttpMethod.Post, $"{conn.BaseUrl}/api/session/{sessionId}/interrupt", conn.Password, "{}");
            using var resp = await client.SendAsync(req, cts.Token);
        }
        catch { }
    }

    private static string ExtractAssistantText(JsonElement msg)
    {
        if (!msg.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
            return string.Empty;
        var sb = new StringBuilder();
        foreach (var item in content.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            if (item.TryGetProperty("type", out var type) && type.GetString() == "text" &&
                item.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String)
                sb.Append(text.GetString());
        }
        return sb.ToString();
    }

    private static string FormatStructuredError(JsonElement err)
    {
        if (err.ValueKind == JsonValueKind.String) return err.GetString() ?? "OpenCode error";
        if (err.ValueKind == JsonValueKind.Object)
        {
            if (err.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String) return m.GetString() ?? "OpenCode error";
            if (err.TryGetProperty("_tag", out var tag) && err.TryGetProperty("message", out var m2)) return $"{tag.GetString()}: {m2.GetString()}";
            return err.GetRawText();
        }
        return "OpenCode error";
    }

    private static string ExtractOpenCodeError(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String) return m.GetString() ?? "error";
            if (doc.RootElement.TryGetProperty("_tag", out var tag) && doc.RootElement.TryGetProperty("message", out var m2)) return $"{tag.GetString()}: {m2.GetString()}";
        }
        catch { }
        var s = body.Trim();
        return s.Length > 400 ? s[..400] + "…" : s;
    }

    private static async Task<string> ReadLimitedAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct);
        using var ms = new MemoryStream();
        var buffer = new byte[4096];
        while (ms.Length < maxBytes)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, maxBytes - (int)ms.Length)), ct);
            if (read <= 0) break;
            ms.Write(buffer, 0, read);
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }
}
