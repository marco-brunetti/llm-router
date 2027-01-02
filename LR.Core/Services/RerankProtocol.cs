using System.Text;
using System.Text.Json;

namespace LR.Core.Services;

/// <summary>
/// The request shape accepted by llama.cpp's <c>/v1/rerank</c> — Jina/Cohere style
/// (<c>documents</c>, JSON-object response) or Hugging Face TEI style (<c>texts</c>, bare array
/// response).
/// </summary>
public enum RerankRequestFormat
{
    Jina = 0,
    Tei = 1,
}

public sealed record RerankValidationResult(
    bool IsValid,
    int StatusCode,
    string? Error,
    string? Model,
    RerankRequestFormat Format,
    int DocumentCount)
{
    public static RerankValidationResult Valid(string model, RerankRequestFormat format, int documentCount) =>
        new(true, 200, null, model, format, documentCount);

    public static RerankValidationResult Invalid(int statusCode, string error) =>
        new(false, statusCode, error, null, RerankRequestFormat.Jina, 0);
}

/// <summary>
/// Validates the JSON body of <c>POST /v1/rerank</c> before it is forwarded verbatim to
/// llama.cpp's <c>/v1/rerank</c>. Accepts both llama.cpp formats:
/// <list type="bullet">
/// <item>Jina/Cohere: <c>{model, query, documents: [string | {text?, image?}], top_n?}</c></item>
/// <item>TEI: <c>{model, query, texts: [string], return_text?, top_n?}</c></item>
/// </list>
/// The query may be a non-empty string or a multimodal object. The body is never rewritten.
/// </summary>
public static class RerankRequestValidator
{
    public const int MaxDocuments = 100;
    public const int MaxRequestBytes = 1_048_576;

    public static RerankValidationResult Validate(string? body)
    {
        if (body is null)
            return RerankValidationResult.Invalid(400, "Invalid JSON in request body.");

        if (Encoding.UTF8.GetByteCount(body) > MaxRequestBytes)
            return RerankValidationResult.Invalid(413, $"Request body is too large (max {MaxRequestBytes} bytes).");

        if (string.IsNullOrWhiteSpace(body))
            return RerankValidationResult.Invalid(400, "Invalid JSON in request body.");

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            return RerankValidationResult.Invalid(400, "Invalid JSON in request body.");
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return RerankValidationResult.Invalid(400, "Request body must be a JSON object.");

            if (!root.TryGetProperty("model", out var modelElement)
                || modelElement.ValueKind == JsonValueKind.Null)
                return RerankValidationResult.Invalid(400, "Missing 'model' in request body.");
            if (modelElement.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(modelElement.GetString()))
                return RerankValidationResult.Invalid(400, "Field 'model' must be a non-empty string.");
            var model = modelElement.GetString()!;

            if (!root.TryGetProperty("query", out var queryElement)
                || queryElement.ValueKind == JsonValueKind.Null)
                return RerankValidationResult.Invalid(400, "Missing 'query' in request body.");
            if (!IsValidQuery(queryElement))
                return RerankValidationResult.Invalid(400, "Field 'query' must be a non-empty string or multimodal object.");

            RerankRequestFormat format;
            int documentCount;
            if (root.TryGetProperty("documents", out var documents))
            {
                var error = ValidateDocuments(documents, "documents");
                if (error is not null)
                    return RerankValidationResult.Invalid(400, error);
                format = RerankRequestFormat.Jina;
                documentCount = documents.GetArrayLength();
            }
            else if (root.TryGetProperty("texts", out var texts))
            {
                var error = ValidateTexts(texts);
                if (error is not null)
                    return RerankValidationResult.Invalid(400, error);
                format = RerankRequestFormat.Tei;
                documentCount = texts.GetArrayLength();
            }
            else
            {
                return RerankValidationResult.Invalid(400, "Missing 'documents' or 'texts' in request body.");
            }

            if (root.TryGetProperty("top_n", out var topN))
            {
                if (topN.ValueKind != JsonValueKind.Number || !topN.TryGetInt32(out var topNValue) || topNValue < 0)
                    return RerankValidationResult.Invalid(400, "Field 'top_n' must be a non-negative integer.");
            }

            if (root.TryGetProperty("return_text", out var returnText)
                && returnText.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                return RerankValidationResult.Invalid(400, "Field 'return_text' must be a boolean.");
            }

            return RerankValidationResult.Valid(model, format, documentCount);
        }
    }

    private static bool IsValidQuery(JsonElement query) => query.ValueKind switch
    {
        JsonValueKind.String => !string.IsNullOrWhiteSpace(query.GetString()),
        JsonValueKind.Object => query.EnumerateObject().Any(),
        _ => false,
    };

    private static string? ValidateDocuments(JsonElement documents, string field)
    {
        if (documents.ValueKind != JsonValueKind.Array)
            return $"Field '{field}' must be an array.";
        var count = documents.GetArrayLength();
        if (count == 0)
            return $"Field '{field}' must not be empty.";
        if (count > MaxDocuments)
            return $"Too many documents ({count}); the limit is {MaxDocuments}.";

        foreach (var item in documents.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
                continue;
            if (item.ValueKind == JsonValueKind.Object && item.EnumerateObject().Any())
                continue;
            return $"Each entry of '{field}' must be a string or an object.";
        }
        return null;
    }

    private static string? ValidateTexts(JsonElement texts)
    {
        if (texts.ValueKind != JsonValueKind.Array)
            return "Field 'texts' must be an array.";
        var count = texts.GetArrayLength();
        if (count == 0)
            return "Field 'texts' must not be empty.";
        if (count > MaxDocuments)
            return $"Too many texts ({count}); the limit is {MaxDocuments}.";

        foreach (var item in texts.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
                return "Each entry of 'texts' must be a string.";
        }
        return null;
    }
}

/// <summary>
/// Reads the result count out of a llama.cpp rerank response (Jina object with <c>results</c> or
/// TEI bare array) for the request log summary.
/// </summary>
public static class RerankResponseInspector
{
    public static int ResultCount(string? payload)
    {
        if (string.IsNullOrWhiteSpace(payload))
            return 0;
        try
        {
            using var doc = JsonDocument.Parse(payload);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Array)
                return root.GetArrayLength();
            if (root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("results", out var results)
                && results.ValueKind == JsonValueKind.Array)
                return results.GetArrayLength();
            return 0;
        }
        catch (JsonException)
        {
            return 0;
        }
    }

    public static string Summarize(string? payload, int promptTokens) =>
        $"Rerank: {ResultCount(payload)} results, {promptTokens} prompt tokens";
}
