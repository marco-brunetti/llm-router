using LR.Core.Services;

namespace LR.Core.Tests.Services;

public class RerankProtocolTests
{
    [Fact]
    public void JinaRequest_WithStringDocuments_IsValid()
    {
        var body = """
            {
              "model": "qwen3-reranker-0.6b",
              "query": "what is the capital of France?",
              "documents": ["Paris is the capital of France.", "Berlin is the capital of Germany."],
              "top_n": 1
            }
            """;

        var result = RerankRequestValidator.Validate(body);

        Assert.True(result.IsValid);
        Assert.Equal("qwen3-reranker-0.6b", result.Model);
        Assert.Equal(RerankRequestFormat.Jina, result.Format);
        Assert.Equal(2, result.DocumentCount);
    }

    [Fact]
    public void JinaRequest_WithMultimodalQueryAndDocumentObjects_IsValid()
    {
        var body = """
            {
              "model": "reranker",
              "query": {"text": "a red car", "image": "data:image/png;base64,AAAA"},
              "documents": [{"text": "doc one", "image": "data:image/png;base64,BBBB"}, {"text": "doc two"}]
            }
            """;

        var result = RerankRequestValidator.Validate(body);

        Assert.True(result.IsValid);
        Assert.Equal(RerankRequestFormat.Jina, result.Format);
        Assert.Equal(2, result.DocumentCount);
    }

    [Fact]
    public void TeiRequest_WithTextsAndReturnText_IsValid()
    {
        var body = """
            {"model": "reranker", "query": "q", "texts": ["a", "b", "c"], "return_text": true}
            """;

        var result = RerankRequestValidator.Validate(body);

        Assert.True(result.IsValid);
        Assert.Equal(RerankRequestFormat.Tei, result.Format);
        Assert.Equal(3, result.DocumentCount);
    }

    [Theory]
    [InlineData("""{"query": "q", "documents": ["a"]}""", "model")]
    [InlineData("""{"model": "   ", "query": "q", "documents": ["a"]}""", "model")]
    [InlineData("""{"model": 123, "query": "q", "documents": ["a"]}""", "model")]
    [InlineData("""{"model": "m", "documents": ["a"]}""", "query")]
    [InlineData("""{"model": "m", "query": "  ", "documents": ["a"]}""", "query")]
    [InlineData("""{"model": "m", "query": [], "documents": ["a"]}""", "query")]
    [InlineData("""{"model": "m", "query": {}, "documents": ["a"]}""", "query")]
    [InlineData("""{"model": "m", "query": "q"}""", "documents")]
    [InlineData("""{"model": "m", "query": "q", "documents": []}""", "documents")]
    [InlineData("""{"model": "m", "query": "q", "documents": "a"}""", "documents")]
    [InlineData("""{"model": "m", "query": "q", "documents": [123]}""", "documents")]
    [InlineData("""{"model": "m", "query": "q", "documents": [{}]}""", "documents")]
    [InlineData("""{"model": "m", "query": "q", "texts": []}""", "texts")]
    [InlineData("""{"model": "m", "query": "q", "texts": ["a", 2]}""", "texts")]
    [InlineData("""{"model": "m", "query": "q", "documentz": ["a"]}""", "documents")]
    [InlineData("""{"model": "m", "query": "q", "documents": ["a"], "top_n": -1}""", "top_n")]
    [InlineData("""{"model": "m", "query": "q", "documents": ["a"], "top_n": "2"}""", "top_n")]
    [InlineData("""{"model": "m", "query": "q", "documents": ["a"], "return_text": "yes"}""", "return_text")]
    public void InvalidRequests_AreRejectedWith400(string body, string expectedField)
    {
        var result = RerankRequestValidator.Validate(body);

        Assert.False(result.IsValid);
        Assert.Equal(400, result.StatusCode);
        Assert.Contains(expectedField, result.Error);
    }

    [Fact]
    public void TooManyDocuments_AreRejected()
    {
        var docs = string.Join(",", Enumerable.Repeat("\"doc\"", RerankRequestValidator.MaxDocuments + 1));
        var body = $$"""{"model": "m", "query": "q", "documents": [{{docs}}]}""";

        var result = RerankRequestValidator.Validate(body);

        Assert.False(result.IsValid);
        Assert.Equal(400, result.StatusCode);
        Assert.Contains("Too many documents", result.Error);
    }

    [Fact]
    public void InvalidJsonOrWrongRoot_IsRejected()
    {
        Assert.Equal(400, RerankRequestValidator.Validate("{not json").StatusCode);
        Assert.Equal(400, RerankRequestValidator.Validate("[]").StatusCode);
        Assert.Equal(400, RerankRequestValidator.Validate("").StatusCode);
    }

    [Fact]
    public void OversizedBody_IsRejectedWith413()
    {
        var body = new string(' ', RerankRequestValidator.MaxRequestBytes + 1);

        var result = RerankRequestValidator.Validate(body);

        Assert.False(result.IsValid);
        Assert.Equal(413, result.StatusCode);
    }

    [Fact]
    public void ResponseInspector_CountsJinaAndTeiResults()
    {
        var jina = """{"model":"m","object":"list","usage":{"prompt_tokens":12,"total_tokens":12},"results":[{"index":1,"relevance_score":0.9},{"index":0,"relevance_score":0.1}]}""";
        var tei = """[{"index":0,"score":0.5,"text":"a"},{"index":1,"score":0.4}]""";

        Assert.Equal(2, RerankResponseInspector.ResultCount(jina));
        Assert.Equal(2, RerankResponseInspector.ResultCount(tei));
        Assert.Equal(0, RerankResponseInspector.ResultCount("not json"));
        Assert.Equal(0, RerankResponseInspector.ResultCount("{}"));
        Assert.Equal("Rerank: 2 results, 12 prompt tokens",
            RerankResponseInspector.Summarize(jina, 12));
    }
}
