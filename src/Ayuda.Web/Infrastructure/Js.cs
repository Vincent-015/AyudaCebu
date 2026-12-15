using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Ayuda.Infrastructure;

/// <summary>
/// Exact equivalents of the JavaScript primitives the original Node.js server relied on.
/// Response bytes, stored JSON and HMAC inputs must match JSON.stringify, String.prototype.trim,
/// Number.prototype.toString and Date.prototype.toISOString character for character.
/// </summary>
public static class Js
{
    // ---- String.prototype.trim -------------------------------------------------------------
    public static bool IsWhiteSpace(char c) => c is '\t' or '\n' or '\v' or '\f' or '\r' or ' '
        or '\u00A0' or '\u1680' or (>= '\u2000' and <= '\u200A') or '\u2028' or '\u2029'
        or '\u202F' or '\u205F' or '\u3000' or '\uFEFF';

    public static string Trim(string value)
    {
        int start = 0, end = value.Length - 1;
        while (start <= end && IsWhiteSpace(value[start])) start++;
        while (end >= start && IsWhiteSpace(value[end])) end--;
        return value.Substring(start, end - start + 1);
    }

    /// <summary>String.prototype.slice(0, n) on UTF-16 code units.</summary>
    public static string Slice(string value, int length) => value.Length <= length ? value : value[..length];

    /// <summary>String.prototype.toLowerCase (locale independent).</summary>
    public static string ToLower(string value) => value.ToLowerInvariant();

    // ---- Date.prototype.toISOString ----------------------------------------------------------
    public static string IsoString(long epochMilliseconds) =>
        DateTimeOffset.FromUnixTimeMilliseconds(epochMilliseconds).UtcDateTime
            .ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    /// <summary>Date.prototype.toUTCString, e.g. "Thu, 01 Jan 1970 00:00:00 GMT".</summary>
    public static string UtcString(DateTimeOffset value) =>
        value.UtcDateTime.ToString("ddd, dd MMM yyyy HH:mm:ss 'GMT'", CultureInfo.InvariantCulture);

    /// <summary>Date.parse for the ISO 8601 strings this application stores. Returns null when invalid.</summary>
    public static DateTimeOffset? ParseDate(string? value)
    {
        if (string.IsNullOrEmpty(value)) return null;
        var formats = new[]
        {
            "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK", "yyyy-MM-dd'T'HH:mm:ssK", "yyyy-MM-dd'T'HH:mmK",
            "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF", "yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd'T'HH:mm", "yyyy-MM-dd",
        };
        foreach (var format in formats)
        {
            // ECMAScript: date-only forms are UTC, date-time forms without an offset are local time.
            var style = format == "yyyy-MM-dd" || format.EndsWith('K')
                ? DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal
                : DateTimeStyles.AssumeLocal;
            if (DateTimeOffset.TryParseExact(value, format, CultureInfo.InvariantCulture, style, out var parsed)) return parsed;
        }
        if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var loose)) return loose;
        return null;
    }

    // ---- Number.prototype.toString -----------------------------------------------------------
    public static string Number(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value)) return "null"; // JSON.stringify behaviour
        if (value == 0) return "0";
        if (value < 0) return "-" + Number(-value);
        // Shortest round-trip digits, as ECMAScript requires.
        var shortest = value.ToString("R", CultureInfo.InvariantCulture);
        string digits; int exponent;
        ParseDigits(shortest, out digits, out exponent);
        int k = digits.Length, n = exponent + 1; // value = 0.digits * 10^n
        if (k <= n && n <= 21) return digits + new string('0', n - k);
        if (0 < n && n <= 21) return digits[..n] + "." + digits[n..];
        if (-6 < n && n <= 0) return "0." + new string('0', -n) + digits;
        var e = n - 1;
        var sign = e < 0 ? "-" : "+";
        return k == 1 ? $"{digits}e{sign}{Math.Abs(e)}" : $"{digits[0]}.{digits[1..]}e{sign}{Math.Abs(e)}";
    }

    private static void ParseDigits(string roundTrip, out string digits, out int exponent)
    {
        // roundTrip is like "123.45", "1E+21", "1.2345E-07".
        int exp = 0;
        var mantissa = roundTrip;
        var eIndex = roundTrip.IndexOfAny(new[] { 'E', 'e' });
        if (eIndex >= 0)
        {
            exp = int.Parse(roundTrip[(eIndex + 1)..], CultureInfo.InvariantCulture);
            mantissa = roundTrip[..eIndex];
        }
        var dot = mantissa.IndexOf('.');
        string intPart = dot >= 0 ? mantissa[..dot] : mantissa;
        string fracPart = dot >= 0 ? mantissa[(dot + 1)..] : "";
        var all = (intPart + fracPart).TrimStart('0');
        var leadingZeros = (intPart + fracPart).Length - all.Length;
        exponent = exp + intPart.Length - 1 - leadingZeros;
        digits = all.TrimEnd('0');
        if (digits.Length == 0) { digits = "0"; exponent = 0; }
    }

    // ---- JSON.stringify ------------------------------------------------------------------------
    public static string Stringify(JsonNode? node)
    {
        var builder = new StringBuilder();
        Write(builder, node);
        return builder.ToString();
    }

    public static string Stringify(string value)
    {
        var builder = new StringBuilder();
        Quote(builder, value);
        return builder.ToString();
    }

    public static string StringifyStrings(IEnumerable<string> values)
    {
        var builder = new StringBuilder("[");
        var first = true;
        foreach (var value in values)
        {
            if (!first) builder.Append(',');
            first = false;
            Quote(builder, value);
        }
        return builder.Append(']').ToString();
    }

    private static void Write(StringBuilder builder, JsonNode? node)
    {
        switch (node)
        {
            case null:
                builder.Append("null");
                return;
            case JsonObject obj:
                builder.Append('{');
                var firstProperty = true;
                foreach (var (key, value) in obj)
                {
                    if (!firstProperty) builder.Append(',');
                    firstProperty = false;
                    Quote(builder, key);
                    builder.Append(':');
                    Write(builder, value);
                }
                builder.Append('}');
                return;
            case JsonArray array:
                builder.Append('[');
                for (var i = 0; i < array.Count; i++)
                {
                    if (i > 0) builder.Append(',');
                    Write(builder, array[i]);
                }
                builder.Append(']');
                return;
            case JsonValue value:
                switch (value.GetValueKind())
                {
                    case JsonValueKind.String: Quote(builder, value.GetValue<string>()); return;
                    case JsonValueKind.True: builder.Append("true"); return;
                    case JsonValueKind.False: builder.Append("false"); return;
                    case JsonValueKind.Null: builder.Append("null"); return;
                    case JsonValueKind.Number: builder.Append(Number(value.GetValue<double>())); return;
                    default: builder.Append("null"); return;
                }
        }
    }

    private static void Quote(StringBuilder builder, string value)
    {
        builder.Append('"');
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            switch (c)
            {
                case '"': builder.Append("\\\""); break;
                case '\\': builder.Append("\\\\"); break;
                case '\b': builder.Append("\\b"); break;
                case '\f': builder.Append("\\f"); break;
                case '\n': builder.Append("\\n"); break;
                case '\r': builder.Append("\\r"); break;
                case '\t': builder.Append("\\t"); break;
                default:
                    if (c < 0x20) builder.Append("\\u").Append(((int)c).ToString("x4"));
                    else if (char.IsHighSurrogate(c))
                    {
                        if (i + 1 < value.Length && char.IsLowSurrogate(value[i + 1])) { builder.Append(c).Append(value[i + 1]); i++; }
                        else builder.Append("\\u").Append(((int)c).ToString("x4"));
                    }
                    else if (char.IsLowSurrogate(c)) builder.Append("\\u").Append(((int)c).ToString("x4"));
                    else builder.Append(c);
                    break;
            }
        }
        builder.Append('"');
    }

    // ---- JSON.parse --------------------------------------------------------------------------
    /// <summary>Parses stored JSON (profiles, photos) preserving property order like JSON.parse.</summary>
    public static JsonNode? Parse(string json) =>
        JsonNode.Parse(json, new JsonNodeOptions { PropertyNameCaseInsensitive = false },
            new JsonDocumentOptions { AllowDuplicateProperties = true });
}
