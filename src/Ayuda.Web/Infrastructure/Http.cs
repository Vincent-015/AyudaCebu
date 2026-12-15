using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc;

namespace Ayuda.Infrastructure;

/// <summary>Per-request state that Express kept on <c>req</c> (sessionCookieName, sessionHash, actor, body).</summary>
public sealed class ApiContext
{
    public const string Key = "ayuda.api";
    public required string SessionCookieName { get; init; }
    public JsonBody Body { get; init; } = JsonBody.Empty;
    public string? SessionHash { get; set; }
    public JsonObject? Actor { get; set; }
}

/// <summary>A JSON reply produced by a controller. It is written after the event-loop gate is released.</summary>
public sealed class JsResult(int status, JsonNode body) : IActionResult
{
    public const string Key = "ayuda.reply";
    public const string AfterKey = "ayuda.after";
    public int Status { get; } = status;
    public JsonNode Body { get; } = body;

    public Task ExecuteResultAsync(ActionContext context)
    {
        context.HttpContext.Items[Key] = this;
        return Task.CompletedTask;
    }
}

public static class Reply
{
    public static JsResult Json(int status, JsonNode body) => new(status, body);

    public static JsResult Fail(int status, string message) => new(status, new JsonObject { ["message"] = message });

    /// <summary>Equivalent of Express <c>res.status(status).json(body)</c>, including ETag and conditional GET handling.</summary>
    public static async Task Write(HttpContext context, int status, JsonNode body)
    {
        var response = context.Response;
        var text = Js.Stringify(body);
        var bytes = Encoding.UTF8.GetBytes(text);
        response.StatusCode = status;
        if (!response.Headers.ContainsKey("Content-Type")) response.Headers.ContentType = "application/json; charset=utf-8";
        if (!response.Headers.ContainsKey("ETag")) response.Headers.ETag = WeakEtag(bytes);
        response.ContentLength = bytes.Length;
        if (IsFresh(context))
        {
            response.StatusCode = 304;
        }
        if (response.StatusCode is 204 or 304)
        {
            response.Headers.Remove("Content-Type");
            response.Headers.Remove("Content-Length");
            response.Headers.Remove("Transfer-Encoding");
            response.ContentLength = null;
            await response.StartAsync();
            return;
        }
        if (HttpMethods.IsHead(context.Request.Method))
        {
            await response.StartAsync();
            return;
        }
        await response.Body.WriteAsync(bytes);
    }

    public static Task Write(HttpContext context, JsResult result) => Write(context, result.Status, result.Body);

    public static Task WriteFail(HttpContext context, int status, string message) => Write(context, status, new JsonObject { ["message"] = message });

    /// <summary>The <c>etag</c> package: W/"&lt;byte length hex&gt;-&lt;first 27 chars of base64 SHA-1&gt;".</summary>
    public static string WeakEtag(byte[] bytes)
    {
        if (bytes.Length == 0) return "W/\"0-2jmj7l5rSw0yVb/vlWAYkK/YBwk\"";
        var hash = Convert.ToBase64String(SHA1.HashData(bytes))[..27];
        return $"W/\"{bytes.Length:x}-{hash}\"";
    }

    /// <summary>Express <c>req.fresh</c> (the <c>fresh</c> package).</summary>
    public static bool IsFresh(HttpContext context)
    {
        var request = context.Request;
        var response = context.Response;
        if (!HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method)) return false;
        var status = response.StatusCode;
        if (!((status >= 200 && status < 300) || status == 304)) return false;
        return Fresh(request.Headers, response.Headers);
    }

    public static bool Fresh(IHeaderDictionary requestHeaders, IHeaderDictionary responseHeaders)
    {
        var modifiedSince = requestHeaders.IfModifiedSince.ToString();
        var noneMatch = requestHeaders.IfNoneMatch.ToString();
        if (modifiedSince.Length == 0 && noneMatch.Length == 0) return false;
        var cacheControl = requestHeaders.CacheControl.ToString();
        if (cacheControl.Length > 0 && System.Text.RegularExpressions.Regex.IsMatch(cacheControl, @"(?:^|,)[ \t]*?no-cache[ \t]*?(?:,|\z)")) return false;
        if (noneMatch.Length > 0 && noneMatch != "*")
        {
            var etag = responseHeaders.ETag.ToString();
            if (etag.Length == 0) return false;
            var stale = true;
            foreach (var match in TokenList(noneMatch))
            {
                if (match == etag || match == "W/" + etag || "W/" + match == etag) { stale = false; break; }
            }
            if (stale) return false;
        }
        if (modifiedSince.Length > 0)
        {
            var lastModified = responseHeaders.LastModified.ToString();
            var last = ParseHttpDate(lastModified);
            var since = ParseHttpDate(modifiedSince);
            if (lastModified.Length == 0 || !(last <= since)) return false;
        }
        return true;
    }

    public static IEnumerable<string> TokenList(string value) =>
        value.Split(',').Select(token => token.Trim(' ')).Where(token => token.Length > 0);

    /// <summary>Date.parse for HTTP dates. NaN when invalid (so every comparison is false).</summary>
    public static double ParseHttpDate(string value)
    {
        if (DateTimeOffset.TryParse(value, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AllowWhiteSpaces, out var parsed))
            return parsed.ToUnixTimeMilliseconds();
        return double.NaN;
    }
}

/// <summary>Set-Cookie text exactly as Express/cookie wrote it.</summary>
public static class SessionCookies
{
    public static void Set(HttpContext context, string name, string value, long maxAgeMilliseconds, bool secure)
    {
        // Express computes Expires from the real wall clock, not the injectable application clock.
        var expires = DateTimeOffset.UtcNow.AddMilliseconds(maxAgeMilliseconds);
        var header = $"{name}={Uri.EscapeDataString(value)}; Max-Age={maxAgeMilliseconds / 1000}; Path=/; Expires={Js.UtcString(expires)}; HttpOnly{(secure ? "; Secure" : "")}; SameSite=Lax";
        context.Response.Headers.Append("Set-Cookie", header);
    }

    public static void Clear(HttpContext context, string name, bool secure)
    {
        var header = $"{name}=; Path=/; Expires=Thu, 01 Jan 1970 00:00:00 GMT; HttpOnly{(secure ? "; Secure" : "")}; SameSite=Lax";
        context.Response.Headers.Append("Set-Cookie", header);
    }
}
