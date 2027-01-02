using LR.Core.Models;
using LR.Core.Services;

namespace LR.Core.Tests.Services;

public class RouterMetricsTests
{
    [Fact]
    public void RequestCompletion_EmitsCounterAndHistograms()
    {
        var metrics = new RouterMetrics();
        metrics.RecordRequestCompletion(
            ApiProtocol.OpenAI, "/v1/chat/completions", "model-a", "LLM-4070",
            statusCode: 200, totalSeconds: 2.5, firstTokenSeconds: 0.4, queueWaitSeconds: 1.2, wasQueued: true);

        var text = metrics.Render();

        Assert.Contains("# TYPE lr_requests_total counter", text);
        Assert.Contains("lr_requests_total{preset=\"model-a\",server=\"LLM-4070\",protocol=\"openai\",endpoint=\"chat_completions\",outcome=\"ok\"} 1", text);
        Assert.Contains("# TYPE lr_request_duration_seconds histogram", text);
        Assert.Contains("lr_request_duration_seconds_bucket{preset=\"model-a\",server=\"LLM-4070\",le=\"2\"} 0", text);
        Assert.Contains("lr_request_duration_seconds_bucket{preset=\"model-a\",server=\"LLM-4070\",le=\"5\"} 1", text);
        Assert.Contains("lr_request_duration_seconds_bucket{preset=\"model-a\",server=\"LLM-4070\",le=\"+Inf\"} 1", text);
        Assert.Contains("lr_request_duration_seconds_count{preset=\"model-a\",server=\"LLM-4070\"} 1", text);
        Assert.Contains("lr_request_duration_seconds_sum{preset=\"model-a\",server=\"LLM-4070\"} 2.5", text);
        Assert.Contains("lr_time_to_first_token_seconds_count{preset=\"model-a\",server=\"LLM-4070\"} 1", text);
        Assert.Contains("lr_queue_wait_seconds_count{preset=\"model-a\",outcome=\"served\"} 1", text);
        Assert.Contains("lr_queue_wait_seconds_sum{preset=\"model-a\",outcome=\"served\"} 1.2", text);
    }

    [Fact]
    public void TokensErrorsQueueFailuresAndColdStart_AreRecorded()
    {
        var metrics = new RouterMetrics();
        metrics.RecordTokens("model-a", "LLM-4070", promptTokens: 100, generatedTokens: 20, cachedTokens: 40);
        metrics.RecordRequestError(ApiProtocol.Claude, "/v1/messages", "model-a", "LLM-4070", 503, "model_unavailable");
        metrics.RecordQueueFailure("timeout", 30.5);
        metrics.RecordColdStart("LLM-4070", "model-a", 42.0, "ok");
        metrics.RecordMemoryAdmissionRejected("LLM-4070", "model-a", "device");

        var text = metrics.Render();

        Assert.Contains("lr_tokens_total{preset=\"model-a\",server=\"LLM-4070\",direction=\"prompt\"} 100", text);
        Assert.Contains("lr_tokens_total{preset=\"model-a\",server=\"LLM-4070\",direction=\"completion\"} 20", text);
        Assert.Contains("lr_tokens_total{preset=\"model-a\",server=\"LLM-4070\",direction=\"cached\"} 40", text);
        Assert.Contains("lr_request_errors_total{preset=\"model-a\",server=\"LLM-4070\",error_type=\"model_unavailable\"} 1", text);
        Assert.Contains("lr_requests_total{preset=\"model-a\",server=\"LLM-4070\",protocol=\"claude\",endpoint=\"messages\",outcome=\"server_error\"} 1", text);
        Assert.Contains("lr_queue_rejected_total{reason=\"timeout\"} 1", text);
        Assert.Contains("lr_queue_wait_seconds_count{preset=\"unresolved\",outcome=\"timeout\"} 1", text);
        Assert.Contains("lr_cold_start_seconds_count{server=\"LLM-4070\",preset=\"model-a\",result=\"ok\"} 1", text);
        Assert.Contains("lr_cold_start_seconds_bucket{server=\"LLM-4070\",preset=\"model-a\",result=\"ok\",le=\"60\"} 1", text);
        Assert.Contains("lr_memory_admission_rejected_total{server=\"LLM-4070\",preset=\"model-a\",reason=\"device\"} 1", text);
    }

    [Fact]
    public void UnknownEndpointsAndUnboundedErrorTypes_AreAllowlisted()
    {
        var metrics = new RouterMetrics();
        metrics.RecordRequestCompletion(
            ApiProtocol.OpenAI, "/v1/weird/custom?secret=1", "a\"b\nc\\d", "srv",
            statusCode: 418, totalSeconds: null, firstTokenSeconds: null, queueWaitSeconds: null, wasQueued: false);
        metrics.RecordRequestError(ApiProtocol.OpenAI, "/v1/chat/completions", null, null, 500,
            RouterMetrics.ErrorTypeLabel(500, "some arbitrary error text that must not become a label"));

        var text = metrics.Render();

        Assert.Contains("endpoint=\"other_v1\"", text);
        Assert.Contains("preset=\"a\\\"b c\\\\d\"", text);
        Assert.Contains("outcome=\"client_error\"", text);
        Assert.Contains("error_type=\"backend_error\"", text);
        Assert.DoesNotContain("secret=1", text);
        Assert.DoesNotContain("some arbitrary error text", text);
    }

    [Fact]
    public void SeriesCountIsBoundedPerFamily()
    {
        var metrics = new RouterMetrics();
        for (int i = 0; i < RouterMetrics.MaxSeriesPerFamily + 50; i++)
            metrics.RecordRequestCompletion(ApiProtocol.OpenAI, "/v1/chat/completions", "preset-" + i, "srv", 200, 1, 0.1, null, false);

        var text = metrics.Render();
        var requestLines = text.Split('\n').Count(l => l.StartsWith("lr_requests_total{", StringComparison.Ordinal));
        Assert.Equal(RouterMetrics.MaxSeriesPerFamily, requestLines);
    }

    [Theory]
    [InlineData("/v1/chat/completions", "chat_completions")]
    [InlineData("/v1/embeddings?x=1", "embeddings")]
    [InlineData("/v1/audio/tasks/run", "audio_tasks")]
    [InlineData("/api/chat", "ollama_chat")]
    [InlineData("/something/else", "other")]
    public void EndpointLabel_MapsToBoundedNames(string path, string expected)
    {
        Assert.Equal(expected, RouterMetrics.EndpointLabel(path));
    }

    [Theory]
    [InlineData(200, "ok")]
    [InlineData(404, "client_error")]
    [InlineData(499, "canceled")]
    [InlineData(502, "server_error")]
    public void OutcomeLabel_MapsStatus(int status, string expected)
    {
        Assert.Equal(expected, RouterMetrics.OutcomeLabel(status));
    }

    [Theory]
    [InlineData(504, "Request timed out", "timeout")]
    [InlineData(429, "Queue is full", "queue_full")]
    [InlineData(504, "Queue timeout", "queue_timeout")]
    [InlineData(400, "context_length_exceeded", "context_exceeded")]
    [InlineData(503, "Model is unavailable", "model_unavailable")]
    [InlineData(502, "kaboom", "backend_error")]
    public void ErrorTypeLabel_ClassifiesBoundedTypes(int status, string message, string expected)
    {
        Assert.Equal(expected, RouterMetrics.ErrorTypeLabel(status, message));
    }
}
