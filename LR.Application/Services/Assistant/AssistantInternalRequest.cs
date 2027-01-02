using System.Net;

using Microsoft.AspNetCore.Http;

namespace LR.Application.Services.Assistant;

/// <summary>
/// Marks and detects loopback calls made by the in-page assistant to the local gateway so the
/// gateway can exclude them from user-facing request logs and usage statistics. The header is
/// only trusted when the TCP peer is loopback; non-loopback clients sending it are treated as
/// ordinary external requests.
/// </summary>
public static class AssistantInternalRequest
{
    public const string HeaderName = "X-LR-Assistant-Internal";
    public const string HeaderValue = "1";

    public static bool IsInternal(HttpRequest? request)
    {
        if (request is null) return false;
        var header = request.Headers[HeaderName].ToString().Trim();
        if (!string.Equals(header, HeaderValue, StringComparison.Ordinal)) return false;
        return IsLoopback(request.HttpContext?.Connection.RemoteIpAddress);
    }

    public static bool IsLoopback(IPAddress? address)
    {
        if (address is null) return false;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        return IPAddress.IsLoopback(address);
    }
}
