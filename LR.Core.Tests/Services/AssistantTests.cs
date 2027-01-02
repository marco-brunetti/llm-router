using System.Net;
using System.Text;
using System.Text.Json;

using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

using LR.Application.Services.Assistant;
using LR.Core.Models;
using LR.Core.Services.Development;

namespace LR.Core.Tests.Services;

public class AssistantTests
{
    private sealed class TestOptionsMonitor : IOptionsMonitor<AssistantOptions>
    {
        public TestOptionsMonitor(AssistantOptions value) => CurrentValue = value;
        public AssistantOptions CurrentValue { get; }
        public AssistantOptions Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<AssistantOptions, string?> listener) => null;
    }

    [Fact]
    public void SourceSearch_FindsReadsAndBrowsesWithinConfiguredRoots()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "lr-assistant-source-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(tempDir, "src"));
        Directory.CreateDirectory(Path.Combine(tempDir, "docs"));
        try
        {
            File.WriteAllText(Path.Combine(tempDir, "src", "Example.cs"),
                "namespace Demo;\npublic class PrefixCacheRouter\n{\n    public void UseCache() { }\n}\n");
            File.WriteAllText(Path.Combine(tempDir, "docs", "guide.md"),
                "# Guide\nprefix cache routing documentation\n");
            File.WriteAllBytes(Path.Combine(tempDir, "src", "binary.cs"), [0x00, 0x01, 0x02, 0x03]);
            File.WriteAllText(Path.Combine(tempDir, "src", "skip.dat"), "not an allowed extension PrefixCacheRouter");
            File.WriteAllText(Path.Combine(Path.GetDirectoryName(tempDir)!, "outside-" + Guid.NewGuid().ToString("N") + ".txt"), "outside");

            var opts = new AssistantOptions { SourceRoots = tempDir };
            var svc = new AssistantSourceSearchService(new TestOptionsMonitor(opts));
            var label = new DirectoryInfo(tempDir).Name;
            Assert.Contains(label, svc.GetRootsSummary());

            var search = svc.Search("PrefixCacheRouter", null, false, false, 10);
            Assert.True(search.Ok);
            Assert.Contains($"{label}/src/Example.cs:2:", search.Content);
            Assert.DoesNotContain("skip.dat", search.Content);

            var read = svc.ReadFile($"{label}/src/Example.cs", 1, 3);
            Assert.True(read.Ok);
            Assert.Contains("2: public class PrefixCacheRouter", read.Content);
            Assert.Contains("3: {", read.Content);
            Assert.DoesNotContain("UseCache", read.Content);

            var find = svc.FindFiles("Guide", null, 10);
            Assert.True(find.Ok);
            Assert.Contains($"{label}/docs/guide.md", find.Content);

            var ctx = svc.CollectSourceContextForQuestion("Where is PrefixCacheRouter implemented?", 4000);
            Assert.Contains("src/Example.cs:2", ctx);
            Assert.Contains("PrefixCacheRouter", ctx);
            Assert.Equal(string.Empty, svc.CollectSourceContextForQuestion("what is the", 4000));
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public void SourceSearch_RejectsTraversalAbsolutePathsAndBinaries()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "lr-assistant-source-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            File.WriteAllText(Path.Combine(tempDir, "ok.cs"), "class Ok {}\n");
            File.WriteAllBytes(Path.Combine(tempDir, "binary.cs"), [0x00, 0x41, 0x42]);
            var opts = new AssistantOptions { SourceRoots = tempDir };
            var svc = new AssistantSourceSearchService(new TestOptionsMonitor(opts));
            var label = new DirectoryInfo(tempDir).Name;

            Assert.False(svc.ReadFile($"{label}/../outside.txt", 1, 10).Ok);
            Assert.False(svc.ReadFile("/etc/passwd", 1, 10).Ok);
            Assert.False(svc.ReadFile($"{label}/no-such-file.cs", 1, 10).Ok);
            Assert.False(svc.ReadFile($"{label}/binary.cs", 1, 10).Ok);
            Assert.False(svc.ReadFile($"{label}/ok.cs", 999, 10).Ok);
            Assert.False(svc.Search("", null, false, false, 10).Ok);
            Assert.False(svc.Search("x", "../outside", false, false, 10).Ok);
            Assert.False(svc.Search("[", null, true, false, 10).Ok);
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    [Fact]
    public void SourceSearch_NotConfiguredReturnsEmptyContextAndClearError()
    {
        var opts = new AssistantOptions { SourceRoots = Path.Combine(Path.GetTempPath(), "does-not-exist-" + Guid.NewGuid().ToString("N")) };
        var svc = new AssistantSourceSearchService(new TestOptionsMonitor(opts));
        var search = svc.Search("anything", null, false, false, 5);
        Assert.False(search.Ok);
        Assert.Contains("not configured", search.Content, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(string.Empty, svc.CollectSourceContextForQuestion("where is something implemented", 2000));
    }
    [Fact]
    public void ToolRegistry_ExposesOnlyReadToolsInReadMode()
    {
        var registry = new AssistantToolRegistry();
        var readTools = registry.ForMode("read");
        var writeTools = registry.ForMode("write");

        Assert.NotEmpty(readTools);
        Assert.All(readTools, t => Assert.Equal(AssistantToolRisk.Read, t.Risk));
        Assert.Contains(writeTools, t => t.Risk == AssistantToolRisk.Write);
        Assert.True(writeTools.Count > readTools.Count);
    }

    [Fact]
    public void ToolRegistry_AllToolsHaveValidObjectSchemaAndUniqueNames()
    {
        var registry = new AssistantToolRegistry();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tool in registry.All)
        {
            Assert.True(names.Add(tool.Name), $"Duplicate tool name {tool.Name}");
            Assert.False(string.IsNullOrWhiteSpace(tool.Description));
            Assert.Equal(JsonValueKind.Object, tool.ParametersSchema.ValueKind);
            if (tool.Risk == AssistantToolRisk.Write)
                Assert.NotNull(tool.Prepare);
        }
        Assert.True(names.Contains("get_router_overview"));
        Assert.True(names.Contains("get_server"));
        Assert.True(names.Contains("update_preset_fields"));
        Assert.False(names.Contains("delete_server"));
        Assert.False(names.Contains("run_shell"));
        Assert.Null(registry.Get("does_not_exist"));
    }

    [Fact]
    public void ActionStore_HashesArgsDeterministicallyAndTracksPending()
    {
        var h1 = AssistantActionStore.HashArgs("{\"a\":1}");
        var h2 = AssistantActionStore.HashArgs("{\"a\":1}");
        var h3 = AssistantActionStore.HashArgs("{\"a\":2}");
        Assert.Equal(64, h1.Length);
        Assert.Equal(h1, h2);
        Assert.NotEqual(h1, h3);

        var store = new AssistantActionStore();
        var action = new AssistantPendingAction
        {
            Id = "act_test",
            ConversationId = "ac_test",
            ToolName = "update_preset_fields",
            ToolCallId = "call_1",
            ArgsJson = "{}",
            ArgsHash = h1,
            Summary = "test",
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(1),
        };
        store.Add(action);
        Assert.True(store.HasPendingForConversation("ac_test"));
        Assert.False(store.HasPendingForConversation("other"));
        Assert.NotNull(store.TryGet("act_test"));
        store.RemoveForConversation("ac_test");
        Assert.False(store.HasPendingForConversation("ac_test"));
    }

    [Fact]
    public void ActionStore_PrunesExpiredActions()
    {
        var store = new AssistantActionStore();
        store.Add(new AssistantPendingAction
        {
            Id = "act_expired",
            ConversationId = "ac_expired",
            ToolName = "stop_server",
            ToolCallId = "call_2",
            ArgsJson = "{}",
            ArgsHash = "x",
            Summary = "stop",
            ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(-1),
        });
        Assert.False(store.HasPendingForConversation("ac_expired"));
        Assert.Null(store.TryGet("act_expired"));
    }

    [Fact]
    public void ConversationStore_RemoveAndCreateWork()
    {
        var store = new AssistantConversationStore();
        var conv = store.Create("local");
        Assert.StartsWith("ac_", conv.Id);
        Assert.NotNull(store.TryGet(conv.Id));
        Assert.True(store.Remove(conv.Id));
        Assert.Null(store.TryGet(conv.Id));
    }

    [Fact]
    public void AdminAuth_RoundTripsCookieAndVerifiesToken()
    {
        var tempDb = Path.Combine(Path.GetTempPath(), "lr-assistant-test-" + Guid.NewGuid().ToString("N") + ".db");
        try
        {
            var tokens = new DevelopmentAdminTokenStore(tempDb);
            var expectedToken = tokens.GetOrCreateToken();
            var auth = new AssistantAdminAuth(tokens);
            var opts = new AssistantOptions { RequireAdminForWrite = true };

            var unauth = new DefaultHttpContext();
            Assert.False(auth.IsAuthorized(unauth, opts));

            var signIn = new DefaultHttpContext();
            Assert.True(auth.TryUnlock(signIn, expectedToken));
            var setCookie = signIn.Response.Headers.SetCookie.ToString();
            Assert.Contains(AssistantAdminAuth.CookieName + "=", setCookie);
            var cookieValue = setCookie.Split(';')[0].Split('=', 2)[1];

            var authed = new DefaultHttpContext();
            authed.Request.Headers.Cookie = AssistantAdminAuth.CookieName + "=" + cookieValue;
            Assert.True(auth.IsAuthorized(authed, opts));

            var wrong = new DefaultHttpContext();
            wrong.Request.Headers.Cookie = AssistantAdminAuth.CookieName + "=123.bad";
            Assert.False(auth.IsAuthorized(wrong, opts));

            var wrongTokenContext = new DefaultHttpContext();
            Assert.False(auth.TryUnlock(wrongTokenContext, "not-the-token"));

            // RequireAdminForWrite=false bypasses the cookie for write authorization.
            Assert.True(auth.IsAuthorized(unauth, new AssistantOptions { RequireAdminForWrite = false }));
        }
        finally
        {
            try { if (File.Exists(tempDb + ".guided-admin.token")) File.Delete(tempDb + ".guided-admin.token"); } catch { }
            try { if (File.Exists(tempDb)) File.Delete(tempDb); } catch { }
        }
    }

    [Fact]
    public void InternalRequest_RequiresHeaderAndLoopbackPeer()
    {
        var loopback = new DefaultHttpContext();
        loopback.Connection.RemoteIpAddress = IPAddress.Loopback;
        Assert.False(AssistantInternalRequest.IsInternal(loopback.Request));
        loopback.Request.Headers[AssistantInternalRequest.HeaderName] = "0";
        Assert.False(AssistantInternalRequest.IsInternal(loopback.Request));
        loopback.Request.Headers[AssistantInternalRequest.HeaderName] = "1";
        Assert.True(AssistantInternalRequest.IsInternal(loopback.Request));

        var ipv6 = new DefaultHttpContext();
        ipv6.Connection.RemoteIpAddress = IPAddress.IPv6Loopback;
        ipv6.Request.Headers[AssistantInternalRequest.HeaderName] = "1";
        Assert.True(AssistantInternalRequest.IsInternal(ipv6.Request));

        var mapped = new DefaultHttpContext();
        mapped.Connection.RemoteIpAddress = IPAddress.Parse("::ffff:127.0.0.1");
        mapped.Request.Headers[AssistantInternalRequest.HeaderName] = "1";
        Assert.True(AssistantInternalRequest.IsInternal(mapped.Request));

        var remote = new DefaultHttpContext();
        remote.Connection.RemoteIpAddress = IPAddress.Parse("192.168.50.10");
        remote.Request.Headers[AssistantInternalRequest.HeaderName] = "1";
        Assert.False(AssistantInternalRequest.IsInternal(remote.Request));

        var noPeer = new DefaultHttpContext();
        noPeer.Request.Headers[AssistantInternalRequest.HeaderName] = "1";
        Assert.False(AssistantInternalRequest.IsInternal(noPeer.Request));
        Assert.False(AssistantInternalRequest.IsInternal(null));
    }

    [Fact]
    public async Task LocalGatewayAssistantModel_SendsInternalHeaderAndUserMarker()
    {
        var handler = new CaptureHandler();
        var model = new LocalGatewayAssistantModel(
            new StubHttpClientFactory(handler),
            new TestOptionsMonitor(new AssistantOptions()),
            new TestGatewayOptionsMonitor(new GatewaySettings { Port = 5054 }));

        var turn = await model.StreamChatAsync(
            "test-model",
            [],
            "system",
            [],
            _ => Task.CompletedTask,
            CancellationToken.None);

        Assert.Equal("ok", turn.Content);
        Assert.NotNull(handler.Request);
        Assert.Equal(AssistantInternalRequest.HeaderValue,
            handler.Request!.Headers.GetValues(AssistantInternalRequest.HeaderName).Single());
        Assert.Contains("/v1/chat/completions", handler.Request.RequestUri!.ToString());
        using var doc = JsonDocument.Parse(handler.Body!);
        Assert.Equal("router-assistant", doc.RootElement.GetProperty("user").GetString());
        Assert.Equal("test-model", doc.RootElement.GetProperty("model").GetString());
    }

    [Fact]
    public void SourceRootsSetting_ValidatesLengthAndControlCharacters()
    {
        Assert.True(AssistantSourceRootsSetting.TryNormalize("  a=/tmp/a; b=/tmp/b  ", out var normalized, out var error));
        Assert.Equal("a=/tmp/a; b=/tmp/b", normalized);
        Assert.Null(error);

        Assert.True(AssistantSourceRootsSetting.TryNormalize("", out normalized, out error));
        Assert.Equal(string.Empty, normalized);

        Assert.False(AssistantSourceRootsSetting.TryNormalize(new string('x', AssistantSourceRootsSetting.MaxLength + 1), out _, out error));
        Assert.Contains("characters or fewer", error);

        Assert.False(AssistantSourceRootsSetting.TryNormalize("a=/tmp/a\nb=/tmp/b", out _, out error));
        Assert.Contains("control characters", error);
    }

    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class CaptureHandler : HttpMessageHandler
    {
        public HttpRequestMessage? Request { get; private set; }
        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Request = request;
            Body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"choices\":[{\"message\":{\"content\":\"ok\"}}]}", Encoding.UTF8, "application/json")
            };
        }
    }

    private sealed class TestGatewayOptionsMonitor : IOptionsMonitor<GatewaySettings>
    {
        public TestGatewayOptionsMonitor(GatewaySettings value) => CurrentValue = value;
        public GatewaySettings CurrentValue { get; }
        public GatewaySettings Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<GatewaySettings, string?> listener) => null;
    }
}
