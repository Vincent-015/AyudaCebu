using System.Text;
using System.Text.Json.Nodes;
using Ayuda.Infrastructure;
using Ayuda.Services;
using Microsoft.AspNetCore.Mvc;

namespace Ayuda.Controllers;

/// <summary>Shared helpers for the MVC controllers (the Express <c>fail</c>, <c>limit</c> and <c>signedIn</c> helpers).</summary>
public abstract class AyudaController(AyudaCore core) : ControllerBase
{
    protected AyudaCore Core { get; } = core;
    protected ApiContext Api => (ApiContext)HttpContext.Items[ApiContext.Key]!;
    protected JsonObject? Actor => Api.Actor;
    protected JsonBody Body => Api.Body;
    protected Services.Notification N(string type, string title, string body, string targetType, string targetId) => new(type, title, body, targetType, targetId);

    protected string ActorStr(string key) => AyudaCore.Str(Actor, key) ?? "";

    protected static JsResult Fail(int status, string message) => Reply.Fail(status, message);

    protected static JsResult Json(int status, JsonNode body) => Reply.Json(status, body);

    protected JsResult Limit(long seconds)
    {
        Response.Headers["Retry-After"] = seconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return Fail(429, "Too many attempts. Please wait before trying again.");
    }

    /// <summary>The <c>signedIn</c> middleware.</summary>
    protected JsResult? RequireSignIn() => Actor is null ? Fail(401, "Please log in to continue.") : null;

    /// <summary>Express decodes route parameters with decodeURIComponent; a malformed escape is a server error.</summary>
    protected static string Param(string raw)
    {
        if (!raw.Contains('%')) return raw;
        var bytes = new List<byte>();
        var output = new StringBuilder();
        void Flush()
        {
            if (bytes.Count == 0) return;
            var decoded = new UTF8Encoding(false, true).GetString(bytes.ToArray());
            output.Append(decoded);
            bytes.Clear();
        }
        for (var i = 0; i < raw.Length; i++)
        {
            if (raw[i] == '%')
            {
                if (i + 2 >= raw.Length || !Uri.IsHexDigit(raw[i + 1]) || !Uri.IsHexDigit(raw[i + 2])) throw new FormatException("URI malformed");
                bytes.Add(Convert.ToByte(raw.Substring(i + 1, 2), 16));
                i += 2;
            }
            else
            {
                Flush();
                output.Append(raw[i]);
            }
        }
        Flush();
        return output.ToString();
    }
}
