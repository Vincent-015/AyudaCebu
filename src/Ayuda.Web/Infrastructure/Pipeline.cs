using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Ayuda.Security;
using Ayuda.Services;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Net.Http.Headers;

namespace Ayuda.Infrastructure;

/// <summary>The Express middleware stack of server/app.cjs, in the same order.</summary>
public static partial class Pipeline
{
    public const string ContentSecurityPolicy = "default-src 'self'; script-src 'self' 'unsafe-inline'; worker-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data: blob: https://tile.openstreetmap.org; connect-src 'self'; object-src 'none'; base-uri 'none'; frame-ancestors 'none'";
    private const int JsonLimit = 5 * 1024 * 1024;
    private const string ServerError = "The server could not complete this request. Please try again.";

    [GeneratedRegex("^[a-f0-9]{32}\\z")]
    private static partial Regex TabIdPattern();

    [GeneratedRegex("^[a-f0-9]{64}\\z")]
    private static partial Regex TokenPattern();

    public static bool IsApi(PathString path) =>
        path.Value is { } value && (value.Equals("/api", StringComparison.OrdinalIgnoreCase) || value.StartsWith("/api/", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Express matches routes against the raw request target. Kestrel normalises "/a/../b" and decodes "%2E";
    /// restoring the raw path keeps such requests from reaching files Express would not have served.
    /// </summary>
    public static Task RawPath(HttpContext context, RequestDelegate next)
    {
        var raw = context.Features.Get<IHttpRequestFeature>()?.RawTarget;
        if (raw is { Length: > 0 } && raw[0] == '/')
        {
            var query = raw.IndexOf('?');
            var path = query >= 0 ? raw[..query] : raw;
            if (path != context.Request.Path.Value) context.Request.Path = new PathString(path);
        }
        return next(context);
    }

    public static Task SecurityHeaders(HttpContext context, RequestDelegate next)
    {
        var headers = context.Response.Headers;
        headers["X-Content-Type-Options"] = "nosniff";
        headers["X-Frame-Options"] = "DENY";
        headers["Referrer-Policy"] = "same-origin";
        headers["Content-Security-Policy"] = ContentSecurityPolicy;
        return next(context);
    }

    /// <summary>The final Express error handler.</summary>
    public static async Task Errors(HttpContext context, RequestDelegate next)
    {
        try
        {
            await next(context);
        }
        catch (Exception) when (!context.Response.HasStarted)
        {
            context.RequestServices.GetRequiredService<IAppLogger>().Error("An AYUDA server request failed.");
            context.Items.Remove(JsResult.Key);
            context.Items.Remove(JsResult.AfterKey);
            await Reply.WriteFail(context, 500, ServerError);
        }
    }

    /// <summary>
    /// The three app.use('/api', …) middlewares: no-store, tab selector, origin and content-type checks,
    /// express.json (5 MB, strict), "Send a JSON object.", then session lookup. Handlers then run while the
    /// event-loop gate is held; the reply is written once it is released.
    /// </summary>
    public static async Task Api(HttpContext context, RequestDelegate next)
    {
        if (!IsApi(context.Request.Path))
        {
            await next(context);
            return;
        }
        var core = context.RequestServices.GetRequiredService<AyudaCore>();
        var request = context.Request;
        context.Response.Headers.CacheControl = "no-store";

        var tabHeader = request.Headers["X-Ayuda-Tab"];
        string cookieName;
        if (tabHeader.Count > 0)
        {
            var tabId = string.Join(", ", tabHeader.ToArray());
            if (!TabIdPattern().IsMatch(tabId))
            {
                await Reply.WriteFail(context, 400, "Invalid browser tab identifier. Reload this tab and try again.");
                return;
            }
            // A selector chooses a cookie name, never an identity. Authentication still
            // requires its random HttpOnly token and an unexpired server-side session.
            cookieName = $"{core.CookieName}_{tabId}";
        }
        else cookieName = core.CookieName;

        var method = request.Method;
        var safeMethod = method is "GET" or "HEAD" or "OPTIONS";
        var isJson = HasBody(request) && IsJsonType(request.ContentType);
        if (!safeMethod)
        {
            var origin = request.Headers.Origin.FirstOrDefault();
            if (request.Headers["Sec-Fetch-Site"].FirstOrDefault() == "cross-site" || (!string.IsNullOrEmpty(origin) && origin != core.AppOrigin))
            {
                await Reply.WriteFail(context, 403, "This request must come from the AYUDA website.");
                return;
            }
            if (!isJson)
            {
                await Reply.WriteFail(context, 415, "Send requests as application/json.");
                return;
            }
        }

        ParsedJson? body = null;
        if (isJson)
        {
            var parsed = await ReadJson(context);
            if (parsed.Error is { } error)
            {
                if (error == 500) context.RequestServices.GetRequiredService<IAppLogger>().Error("An AYUDA server request failed.");
                await Reply.WriteFail(context, error, error switch
                {
                    413 => "Request is too large.",
                    400 => "Invalid JSON request.",
                    _ => ServerError,
                });
                return;
            }
            body = parsed.Body;
        }
        if (!safeMethod && (body is null || !body.IsObject))
        {
            await Reply.WriteFail(context, 400, "Send a JSON object.");
            return;
        }

        var api = new ApiContext { SessionCookieName = cookieName, Body = body?.Object ?? JsonBody.Empty };
        context.Items[ApiContext.Key] = api;
        using (await core.Loop.EnterAsync())
        {
            var token = RequestToken(request, cookieName);
            api.SessionHash = token is null ? null : SecurityUtil.Digest(token);
            if (api.SessionHash is not null)
            {
                var record = core.Db.Get("SELECT user_id FROM sessions WHERE token_hash = ? AND expires_at > ?", api.SessionHash, core.Now());
                var actor = record is null ? null : core.PublicUser(record.Str("user_id"));
                if (AyudaCore.Str(actor, "role") == "HOUSEHOLD" && AyudaCore.Str(actor, "status") == "REJECTED")
                {
                    core.Db.Run("DELETE FROM sessions WHERE user_id = ?", AyudaCore.Str(actor, "id"));
                    api.Actor = null;
                }
                else api.Actor = actor;
            }
            await next(context);
        }

        // Routing answers 405 when only the method differs; Express fell through to its 404 instead.
        if (!context.Items.ContainsKey(JsResult.Key) && !context.Response.HasStarted && context.Response.StatusCode == 405)
        {
            context.Response.StatusCode = 200;
            context.Response.Headers.Remove("Allow");
            context.Items[JsResult.Key] = Reply.Fail(404, "API endpoint not found.");
        }
        if (context.Items[JsResult.Key] is JsResult result) await Reply.Write(context, result);
        if (context.Items[JsResult.AfterKey] is Func<Task> after) core.Jobs.Add(after);
    }

    /// <summary>Requests that matched no route.</summary>
    public static async Task NotFound(HttpContext context)
    {
        if (IsApi(context.Request.Path))
        {
            context.Items[JsResult.Key] = Reply.Fail(404, "API endpoint not found.");
            return;
        }
        if (HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method))
        {
            var file = StaticAssets.Resolve(context.Request.Path.Value ?? "/");
            if (file is not null)
            {
                var environment = context.RequestServices.GetRequiredService<IWebHostEnvironment>();
                await StaticAssets.Send(context, environment.WebRootPath, file, context.RequestServices.GetRequiredService<IAppLogger>());
                return;
            }
        }
        await Reply.WriteFail(context, 404, "Page not found.");
    }

    private static string? RequestToken(HttpRequest request, string cookieName)
    {
        var cookieHeader = string.Join("; ", request.Headers.Cookie.ToArray());
        var item = cookieHeader.Split(';').Select(Js.Trim).FirstOrDefault(part => part.StartsWith(cookieName + "=", StringComparison.Ordinal));
        var token = item?[(cookieName.Length + 1)..];
        return token is not null && TokenPattern().IsMatch(token) ? token : null;
    }

    /// <summary>type-is hasBody: a Transfer-Encoding header or a numeric Content-Length.</summary>
    private static bool HasBody(HttpRequest request) =>
        request.Headers.ContainsKey("Transfer-Encoding") || request.Headers.ContentLength is not null;

    private static bool IsJsonType(string? contentType) =>
        contentType is not null && MediaTypeHeaderValue.TryParse(contentType, out var media)
        && string.Equals(media.MediaType.Value, "application/json", StringComparison.OrdinalIgnoreCase);

    private sealed record ParsedBody(int? Error, ParsedJson? Body = null);

    public sealed class ParsedJson
    {
        public bool IsObject { get; init; }
        public JsonBody? Object { get; init; }
    }

    private static async Task<ParsedBody> ReadJson(HttpContext context)
    {
        var request = context.Request;
        if (request.ContentLength > JsonLimit) return new(413);
        MediaTypeHeaderValue.TryParse(request.ContentType, out var media);
        var charset = media?.Charset.Value?.Trim('"').ToLowerInvariant() ?? "utf-8";
        if (!charset.StartsWith("utf-", StringComparison.Ordinal)) return new(500); // charset.unsupported reached the generic handler
        Encoding encoding;
        try { encoding = charset == "utf-8" ? new UTF8Encoding(false, false) : Encoding.GetEncoding(charset); }
        catch (ArgumentException) { return new(500); }

        Stream source = request.Body;
        var contentEncoding = request.Headers.ContentEncoding.ToString().ToLowerInvariant();
        switch (contentEncoding)
        {
            case "" or "identity": break;
            case "gzip": source = new GZipStream(source, CompressionMode.Decompress); break;
            case "deflate": source = new ZLibStream(source, CompressionMode.Decompress); break;
            case "br": source = new BrotliStream(source, CompressionMode.Decompress); break;
            default: return new(500);
        }
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        try
        {
            while (true)
            {
                var read = await source.ReadAsync(chunk);
                if (read == 0) break;
                buffer.Write(chunk, 0, read);
                if (buffer.Length > JsonLimit) return new(413);
            }
        }
        catch (InvalidDataException) { return new(400); }

        var text = encoding.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
        if (text.Length > 0 && text[0] == '\uFEFF') text = text[1..];
        if (text.Length == 0) return new(null, new ParsedJson { IsObject = true, Object = JsonBody.Empty });
        var first = text.TrimStart(' ', '\t', '\n', '\r');
        if (first.Length == 0 || (first[0] != '{' && first[0] != '[')) return new(400);
        try
        {
            using var document = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 10000 });
            var root = document.RootElement;
            return new(null, new ParsedJson
            {
                IsObject = root.ValueKind == JsonValueKind.Object,
                Object = root.ValueKind == JsonValueKind.Object ? new JsonBody(root) : null,
            });
        }
        catch (JsonException) { return new(400); }
    }
}
