using System.Globalization;
using System.Text.Json;

namespace Ayuda.Infrastructure;

/// <summary>
/// The parsed JSON request body (Express req.body). Property lookups follow JSON.parse:
/// when a property is repeated, the last value wins. Accessors mirror the JavaScript
/// <c>typeof</c> checks used by the original handlers.
/// </summary>
public sealed class JsonBody
{
    private readonly Dictionary<string, JsonElement> _properties = new(StringComparer.Ordinal);

    public static readonly JsonBody Empty = new();

    private JsonBody() { }

    public JsonBody(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return;
        foreach (var property in root.EnumerateObject()) _properties[property.Name] = property.Value.Clone();
    }

    public bool Has(string name) => _properties.ContainsKey(name);

    public JsonElement? Get(string name) => _properties.TryGetValue(name, out var value) ? value : null;

    /// <summary>The value when <c>typeof body[name] === 'string'</c>, otherwise null.</summary>
    public string? String(string name)
    {
        if (!_properties.TryGetValue(name, out var value) || value.ValueKind != JsonValueKind.String) return null;
        return ReadString(value);
    }

    /// <summary>The value when <c>typeof body[name] === 'number'</c> (any JSON number, possibly infinite), otherwise null.</summary>
    public double? Number(string name)
    {
        if (!_properties.TryGetValue(name, out var value) || value.ValueKind != JsonValueKind.Number) return null;
        return ToDouble(value);
    }

    public static double ToDouble(JsonElement value) =>
        double.Parse(value.GetRawText(), NumberStyles.Float, CultureInfo.InvariantCulture);

    public static string ReadString(JsonElement value)
    {
        try { return value.GetString() ?? ""; }
        catch (InvalidOperationException)
        {
            // A lone surrogate escape (valid for JSON.parse). Decode it manually.
            return DecodeRawString(value.GetRawText());
        }
    }

    private static string DecodeRawString(string raw)
    {
        var builder = new System.Text.StringBuilder();
        for (var i = 1; i < raw.Length - 1; i++)
        {
            var c = raw[i];
            if (c != '\\') { builder.Append(c); continue; }
            var e = raw[++i];
            switch (e)
            {
                case 'b': builder.Append('\b'); break;
                case 'f': builder.Append('\f'); break;
                case 'n': builder.Append('\n'); break;
                case 'r': builder.Append('\r'); break;
                case 't': builder.Append('\t'); break;
                case 'u': builder.Append((char)Convert.ToInt32(raw.Substring(i + 1, 4), 16)); i += 4; break;
                default: builder.Append(e); break;
            }
        }
        return builder.ToString();
    }
}
