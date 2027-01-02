using System.Text.Json;

using Microsoft.AspNetCore.Http;

using LR.Application.Services.Assistant;
using LR.Core.Services.Development;

namespace LR.Core.Tests.Services;

public class AssistantTests
{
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
}
