using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Ayuda.Infrastructure;

namespace Ayuda.Services;

/// <summary>Port of server/geocoding.cjs.</summary>
public sealed class GeocodingException(int status, string message, int? retryAfter = null) : Exception(message)
{
    public int Status { get; } = status;
    public int? RetryAfter { get; } = retryAfter;
}

/// <summary>Nominatim allows one request per second for the whole application, so this gate is process-wide.</summary>
public sealed class GeocoderGate
{
    public static readonly GeocoderGate Shared = new();
    public long NextAllowedAt;
    public bool Busy;
}

public sealed class GeocoderOptions
{
    public string? ReverseUrl { get; init; }
    public string? UserAgent { get; init; }
    public string? AppOrigin { get; init; }
    public Func<long>? Clock { get; init; }
    public GeocoderGate? RequestGate { get; init; }
    public int TimeoutMs { get; init; } = 7000;
    public HttpMessageHandler? Handler { get; init; }
}

public sealed class Geocoder : IDisposable
{
    public const string DefaultReverseUrl = "https://nominatim.openstreetmap.org/reverse";
    private const long CacheTtl = 24 * 60 * 60 * 1000;
    private const int CacheSize = 500;
    private const string Unavailable = "Address lookup is temporarily unavailable. Your coordinates can still be used.";

    private readonly HttpClient _http;
    private readonly Func<long> _now;
    private readonly GeocoderGate _gate;
    private readonly int _timeoutMs;
    private readonly Uri _endpoint;
    private readonly string _userAgent;
    private readonly OrderedDictionary<string, (string Address, long ExpiresAt)> _cache = new(StringComparer.Ordinal);
    private readonly HashSet<Controller> _controllers = new();
    private readonly object _sync = new();
    private bool _closed;

    public Geocoder(GeocoderOptions options)
    {
        _now = options.Clock ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        _gate = options.RequestGate ?? GeocoderGate.Shared;
        _timeoutMs = options.TimeoutMs;
        if (!Uri.TryCreate(options.ReverseUrl ?? DefaultReverseUrl, UriKind.Absolute, out var endpoint) || endpoint.IsFile || endpoint.IsUnc)
            throw new InvalidOperationException("Invalid URL");
        if (endpoint.Scheme is not ("https" or "http") || endpoint.UserInfo.Length > 0)
            throw new InvalidOperationException("GEOCODING_REVERSE_URL must be an HTTP or HTTPS reverse-geocoding endpoint without URL credentials.");
        _endpoint = endpoint;
        _userAgent = options.UserAgent ?? $"AYUDA-Cebu/1.0 (+{options.AppOrigin ?? "http://localhost:3000"})";
        _http = new HttpClient(options.Handler ?? new SocketsHttpHandler
        {
            AllowAutoRedirect = false, // fetch(..., { redirect: 'error' })
            // fetch() made exactly one provider request per lookup. SocketsHttpHandler retries up to three more
            // times when a connection closes before any response bytes arrive, so every request gets one fresh
            // connection and a second connection attempt for the same request fails instead of retrying.
            PooledConnectionLifetime = TimeSpan.Zero,
            ConnectCallback = ConnectOnce,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
        }) { Timeout = Timeout.InfiniteTimeSpan };
    }

    private static readonly HttpRequestOptionsKey<bool> Connected = new("ayuda.geocoder.connected");

    private static async ValueTask<Stream> ConnectOnce(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        if (context.InitialRequestMessage.Options.TryGetValue(Connected, out var used) && used)
            throw new HttpRequestException("The provider connection closed before responding.");
        context.InitialRequestMessage.Options.Set(Connected, true);
        var socket = new System.Net.Sockets.Socket(System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(context.DnsEndPoint, cancellationToken).ConfigureAwait(false);
            return new System.Net.Sockets.NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public static bool ValidCoordinates(double? latitude, double? longitude) =>
        latitude is { } lat && double.IsFinite(lat) && lat >= -90 && lat <= 90
        && longitude is { } lon && double.IsFinite(lon) && lon >= -180 && lon <= 180;

    /// <summary>Number.prototype.toFixed(6).</summary>
    public static string ToFixed6(double value) => value == 0 ? "0.000000" : value.ToString("F6", CultureInfo.InvariantCulture);

    public async Task<string> Reverse(double latitude, double longitude)
    {
        if (!ValidCoordinates(latitude, longitude)) throw new GeocodingException(400, "Enter valid latitude and longitude coordinates.");
        Controller controller;
        string key, lat, lon;
        lock (_sync)
        {
            if (_closed) throw new GeocodingException(503, Unavailable);
            lat = ToFixed6(latitude);
            lon = ToFixed6(longitude);
            key = $"{lat},{lon}";
            if (_cache.TryGetValue(key, out var cached))
            {
                if (cached.ExpiresAt > _now()) return cached.Address;
                _cache.Remove(key);
            }
            var wait = _gate.NextAllowedAt - _now();
            if (_gate.Busy || wait > 0)
                throw new GeocodingException(429, "Address lookup is busy. Your coordinates can still be used.", (int)Math.Max(1, Math.Ceiling(wait / 1000.0)));
            _gate.NextAllowedAt = _now() + 1100;
            _gate.Busy = true;
            controller = new Controller();
            _controllers.Add(controller);
        }
        using var timer = new Timer(_ => controller.Abort(new GeocodingException(504, "Address lookup timed out. Your coordinates can still be used.")), null, _timeoutMs, Timeout.Infinite);
        try
        {
            string address;
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, BuildUrl(lat, lon));
                request.Headers.TryAddWithoutValidation("Accept", "application/json");
                request.Headers.TryAddWithoutValidation("Accept-Language", "en");
                request.Headers.TryAddWithoutValidation("User-Agent", _userAgent);
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, controller.Token).ConfigureAwait(false);
                var status = (int)response.StatusCode;
                if (status == 404) address = "";
                else if (status < 200 || status > 299) throw new InvalidOperationException("Provider unavailable");
                else
                {
                    var text = await response.Content.ReadAsStringAsync(controller.Token).ConfigureAwait(false);
                    using var document = JsonDocument.Parse(text);
                    address = document.RootElement.ValueKind == JsonValueKind.Object
                        && document.RootElement.TryGetProperty("display_name", out var name)
                        && name.ValueKind == JsonValueKind.String
                        ? Js.Slice(Js.Trim(JsonBody.ReadString(name)), 500)
                        : "";
                }
            }
            catch (Exception) when (controller.Reason is not null)
            {
                throw controller.Reason;
            }
            lock (_sync)
            {
                // Bound memory and remove expired entries without persisting household coordinates.
                foreach (var entryKey in _cache.Where(entry => entry.Value.ExpiresAt <= _now()).Select(entry => entry.Key).ToList()) _cache.Remove(entryKey);
                if (_cache.Count >= CacheSize) _cache.RemoveAt(0);
                _cache[key] = (address, _now() + CacheTtl);
            }
            return address;
        }
        catch (GeocodingException) { throw; }
        catch (Exception) { throw new GeocodingException(503, Unavailable); }
        finally
        {
            controller.Abort(null);
            lock (_sync)
            {
                _controllers.Remove(controller);
                _gate.Busy = false;
            }
        }
    }

    private string BuildUrl(string lat, string lon)
    {
        // new URL(endpoint) followed by searchParams.set(...) for each parameter.
        var pairs = ParseQuery(_endpoint.Query);
        foreach (var (name, value) in new[] { ("format", "jsonv2"), ("lat", lat), ("lon", lon), ("addressdetails", "0"), ("zoom", "18") })
        {
            var index = pairs.FindIndex(pair => pair.Name == name);
            if (index < 0) pairs.Add((name, value));
            else
            {
                pairs[index] = (name, value);
                for (var i = pairs.Count - 1; i > index; i--) if (pairs[i].Name == name) pairs.RemoveAt(i);
            }
        }
        var builder = new UriBuilder(_endpoint) { Query = string.Join("&", pairs.Select(pair => FormEncode(pair.Name) + "=" + FormEncode(pair.Value))) };
        return builder.Uri.AbsoluteUri;
    }

    private static List<(string Name, string Value)> ParseQuery(string query)
    {
        var list = new List<(string, string)>();
        foreach (var part in query.TrimStart('?').Split('&'))
        {
            if (part.Length == 0) continue;
            var separator = part.IndexOf('=');
            var name = separator >= 0 ? part[..separator] : part;
            var value = separator >= 0 ? part[(separator + 1)..] : "";
            list.Add((WebUtility.UrlDecode(name), WebUtility.UrlDecode(value)));
        }
        return list;
    }

    private static string FormEncode(string value)
    {
        var builder = new StringBuilder();
        foreach (var b in Encoding.UTF8.GetBytes(value))
        {
            if (b == ' ') builder.Append('+');
            else if ((b >= 'a' && b <= 'z') || (b >= 'A' && b <= 'Z') || (b >= '0' && b <= '9') || b is (byte)'*' or (byte)'-' or (byte)'.' or (byte)'_') builder.Append((char)b);
            else builder.Append('%').Append(b.ToString("X2"));
        }
        return builder.ToString();
    }

    public void Close()
    {
        List<Controller> active;
        lock (_sync)
        {
            _closed = true;
            _cache.Clear();
            active = _controllers.ToList();
        }
        foreach (var controller in active) controller.Abort(new GeocodingException(503, Unavailable));
    }

    public void Dispose()
    {
        Close();
        _http.Dispose();
    }

    private sealed class Controller
    {
        private readonly CancellationTokenSource _source = new();
        public CancellationToken Token => _source.Token;
        public GeocodingException? Reason { get; private set; }

        public void Abort(GeocodingException? reason)
        {
            lock (this)
            {
                if (_source.IsCancellationRequested) return;
                Reason ??= reason;
            }
            try { _source.Cancel(); } catch (ObjectDisposedException) { }
        }
    }
}
