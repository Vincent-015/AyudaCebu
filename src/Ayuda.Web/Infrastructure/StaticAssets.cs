using System.Text.RegularExpressions;

namespace Ayuda.Infrastructure;

/// <summary>
/// The exact public routes of the original server (only these files, nothing else) and Express <c>res.sendFile</c>
/// behaviour: Accept-Ranges, Cache-Control "public, max-age=0", Last-Modified, weak stat ETag, conditional GET,
/// single byte ranges. A send error (412 or 416) went to the app's error handler, which answered 500 JSON while keeping
/// the headers already set; that is reproduced too.
/// </summary>
public static class StaticAssets
{
    private static readonly string[] Assets =
    {
        "index.html", "script.js", "report-pdf.js", "report-worker.js", "styles.css", "auth.css",
        "auth-cebu-waterfront.png", "banner.png", "cebu-skyline.png", "final-icon.png", "main-logo-circle.png", "hero-ayuda.png",
    };

    private static readonly Dictionary<string, string> Routes = BuildRoutes();

    private static Dictionary<string, string> BuildRoutes()
    {
        var routes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["/"] = "index.html" };
        foreach (var asset in Assets) routes["/" + asset] = asset;
        routes["/vendor/jspdf.umd.min.js"] = "vendor/jspdf.umd.min.js";
        routes["/vendor/jspdf.plugin.autotable.min.js"] = "vendor/jspdf.plugin.autotable.min.js";
        routes["/vendor/leaflet/leaflet.js"] = "vendor/leaflet/leaflet.js";
        routes["/vendor/leaflet/leaflet.css"] = "vendor/leaflet/leaflet.css";
        return routes;
    }

    /// <summary>Express matches routes case-insensitively and tolerates one trailing slash.</summary>
    public static string? Resolve(string path)
    {
        if (Routes.TryGetValue(path, out var file)) return file;
        if (path.Length > 1 && path.EndsWith('/') && Routes.TryGetValue(path[..^1], out file) && path[..^1] != "") return file;
        return null;
    }

    private static string ContentType(string file) => Path.GetExtension(file).ToLowerInvariant() switch
    {
        ".html" => "text/html; charset=utf-8",
        ".js" => "text/javascript; charset=utf-8",
        ".css" => "text/css; charset=utf-8",
        ".png" => "image/png",
        _ => "application/octet-stream",
    };

    public static async Task Send(HttpContext context, string webRoot, string file, IAppLogger logger)
    {
        var path = Path.Combine(webRoot, file);
        var info = new FileInfo(path);
        var response = context.Response;
        var request = context.Request;
        if (!info.Exists)
        {
            logger.Error("An AYUDA server request failed.");
            await Reply.WriteFail(context, 500, "The server could not complete this request. Please try again.");
            return;
        }
        var mtime = new DateTimeOffset(info.LastWriteTimeUtc);
        var mtimeMs = mtime.ToUnixTimeMilliseconds();
        response.Headers.AcceptRanges = "bytes";
        response.Headers.CacheControl = "public, max-age=0";
        response.Headers.LastModified = Js.UtcString(mtime);
        response.Headers.ETag = $"W/\"{info.Length:x}-{mtimeMs:x}\"";
        response.Headers.ContentType = ContentType(file);

        var headers = request.Headers;
        var conditional = headers.IfMatch.Count > 0 || headers.IfUnmodifiedSince.Count > 0 || headers.IfNoneMatch.Count > 0 || headers.IfModifiedSince.Count > 0;
        if (conditional)
        {
            if (PreconditionFailure(context))
            {
                await SendError(context, logger);
                return;
            }
            var status = response.StatusCode;
            if (((status >= 200 && status < 300) || status == 304) && Reply.Fresh(request.Headers, response.Headers))
            {
                foreach (var name in new[] { "Content-Encoding", "Content-Language", "Content-Length", "Content-Range", "Content-Type" }) response.Headers.Remove(name);
                response.StatusCode = 304;
                await response.StartAsync();
                return;
            }
        }

        long offset = 0, length = info.Length;
        var rangeHeader = headers.Range.ToString();
        if (rangeHeader.Length > 0 && Regex.IsMatch(rangeHeader, "^ *bytes="))
        {
            var ranges = ParseRange(length, rangeHeader);
            if (!RangeFresh(context)) ranges = null;
            if (ranges is { Count: 0 })
            {
                response.Headers["Content-Range"] = $"bytes */{length}";
                await SendError(context, logger);
                return;
            }
            if (ranges is { Count: 1 })
            {
                response.StatusCode = 206;
                response.Headers["Content-Range"] = $"bytes {ranges[0].Start}-{ranges[0].End}/{length}";
                offset = ranges[0].Start;
                length = ranges[0].End - ranges[0].Start + 1;
            }
        }
        response.ContentLength = length;
        if (HttpMethods.IsHead(request.Method))
        {
            await response.StartAsync();
            return;
        }
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024, useAsync: true);
        stream.Seek(offset, SeekOrigin.Begin);
        var buffer = new byte[64 * 1024];
        var remaining = length;
        while (remaining > 0)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)));
            if (read == 0) break;
            await response.Body.WriteAsync(buffer.AsMemory(0, read));
            remaining -= read;
        }
    }

    /// <summary>res.sendFile errors reached the app error handler: log, then 500 JSON keeping the headers already set.</summary>
    private static Task SendError(HttpContext context, IAppLogger logger)
    {
        logger.Error("An AYUDA server request failed.");
        context.Response.ContentLength = null;
        return Reply.WriteFail(context, 500, "The server could not complete this request. Please try again.");
    }

    private static bool PreconditionFailure(HttpContext context)
    {
        var request = context.Request;
        var match = request.Headers.IfMatch.ToString();
        if (match.Length > 0)
        {
            var etag = context.Response.Headers.ETag.ToString();
            return etag.Length == 0 || (match != "*" && Reply.TokenList(match).All(token => token != etag && token != "W/" + etag && "W/" + token != etag));
        }
        var unmodifiedSince = Reply.ParseHttpDate(request.Headers.IfUnmodifiedSince.ToString());
        if (!double.IsNaN(unmodifiedSince))
        {
            var lastModified = Reply.ParseHttpDate(context.Response.Headers.LastModified.ToString());
            return double.IsNaN(lastModified) || lastModified > unmodifiedSince;
        }
        return false;
    }

    private static bool RangeFresh(HttpContext context)
    {
        var ifRange = context.Request.Headers.IfRange.ToString();
        if (ifRange.Length == 0) return true;
        if (ifRange.Contains('"'))
        {
            var etag = context.Response.Headers.ETag.ToString();
            return etag.Length > 0 && ifRange.Contains(etag, StringComparison.Ordinal);
        }
        return Reply.ParseHttpDate(context.Response.Headers.LastModified.ToString()) <= Reply.ParseHttpDate(ifRange);
    }

    /// <summary>range-parser 1.3 with combine: null = malformed (-2), empty = unsatisfiable (-1).</summary>
    public static List<(long Start, long End)>? ParseRange(long size, string value)
    {
        var index = value.IndexOf('=');
        if (index == -1) return null;
        var ranges = new List<(long Start, long End, int Index)>();
        var parts = value[(index + 1)..].Split(',');
        for (var i = 0; i < parts.Length; i++)
        {
            var dash = parts[i].IndexOf('-');
            if (dash == -1) return null;
            var startText = Js.Trim(parts[i][..dash]);
            var endText = Js.Trim(parts[i][(dash + 1)..]);
            double start = ParsePos(startText), end = ParsePos(endText);
            if (startText.Length == 0) { start = size - end; end = size - 1; }
            else if (endText.Length == 0) end = size - 1;
            if (end > size - 1) end = size - 1;
            if (double.IsNaN(start) || double.IsNaN(end)) return null;
            if (start > end || start < 0) continue;
            ranges.Add(((long)start, (long)end, i));
        }
        if (ranges.Count < 1) return new();
        var ordered = ranges.OrderBy(range => range.Start).ToList();
        var combined = new List<(long Start, long End, int Index)> { ordered[0] };
        for (var i = 1; i < ordered.Count; i++)
        {
            var range = ordered[i];
            var current = combined[^1];
            if (range.Start > current.End + 1) combined.Add(range);
            else if (range.End > current.End) combined[^1] = (current.Start, range.End, Math.Min(current.Index, range.Index));
        }
        return combined.OrderBy(range => range.Index).Select(range => (range.Start, range.End)).ToList();
    }

    private static double ParsePos(string text) =>
        Regex.IsMatch(text, "^[0-9]+\\z") ? double.Parse(text, System.Globalization.CultureInfo.InvariantCulture) : double.NaN;
}
