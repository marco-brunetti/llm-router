using System.Text;
using System.Text.Json;

namespace LR.Core.Agents;

/// <summary>Self-contained short-lived move code: target URL, target name and one-time secret.</summary>
public sealed record AgentHandoffPayload(string Url, string Name, string Secret);

public static class AgentHandoffCodec
{
    public const string Prefix = "lrh_";

    public static string Encode(string url, string name, string secret)
    {
        var json = JsonSerializer.Serialize(new AgentHandoffPayload(url.TrimEnd('/'), name, secret));
        return Prefix + Convert.ToBase64String(Encoding.UTF8.GetBytes(json))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    public static AgentHandoffPayload? TryDecode(string? code)
    {
        if (string.IsNullOrWhiteSpace(code) || !code.StartsWith(Prefix, StringComparison.Ordinal))
            return null;
        var body = code[Prefix.Length..].Trim();
        var padded = body.Replace('-', '+').Replace('_', '/');
        padded += new string('=', (4 - padded.Length % 4) % 4);
        try
        {
            var json = Encoding.UTF8.GetString(Convert.FromBase64String(padded));
            var payload = JsonSerializer.Deserialize<AgentHandoffPayload>(json);
            if (payload is null
                || string.IsNullOrWhiteSpace(payload.Url)
                || !Uri.TryCreate(payload.Url, UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
                || string.IsNullOrWhiteSpace(payload.Secret))
                return null;
            return payload;
        }
        catch (Exception ex) when (ex is FormatException or JsonException or NotSupportedException)
        {
            return null;
        }
    }
}
