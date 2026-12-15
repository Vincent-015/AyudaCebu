using System.Net.Http.Json;
using Ayuda.Infrastructure;
using Ayuda.Services;

namespace Ayuda.Testing;

/// <summary>
/// Test-only seams, active only when the environment variable AYUDA_TEST_HOOKS=1 is set. They let the original
/// Node.js test suite drive this server the way it drove createApp(): an injected clock, an injected mailer,
/// a shorter geocoder timeout, an ephemeral port and a migrate-only mode. Production never sets the variable.
/// </summary>
public sealed class TestHooks
{
    public bool Enabled { get; private init; }
    public IClock? Clock { get; private init; }
    public IMailer? Mailer { get; private init; }
    public int? GeocodingTimeoutMs { get; private init; }
    public string? MigrateOnly { get; private init; }
    /// <summary>The original geocoder used its own clock (Date.now) unless the test injected one.</summary>
    public bool GeocoderUsesAppClock { get; private init; }

    public static TestHooks FromEnvironment()
    {
        if (Environment.GetEnvironmentVariable("AYUDA_TEST_HOOKS") != "1") return new TestHooks();
        var clockUrl = Environment.GetEnvironmentVariable("AYUDA_TEST_CLOCK_URL");
        var mailerUrl = Environment.GetEnvironmentVariable("AYUDA_TEST_MAILER_URL");
        var timeout = Environment.GetEnvironmentVariable("AYUDA_TEST_GEOCODING_TIMEOUT_MS");
        if (Environment.GetEnvironmentVariable("AYUDA_TEST_DETERMINISTIC_IDS") == "1") Ids.UseSequence();
        return new TestHooks
        {
            Enabled = true,
            Clock = string.IsNullOrEmpty(clockUrl) ? null : new RemoteClock(clockUrl),
            Mailer = string.IsNullOrEmpty(mailerUrl) ? null : new RemoteMailer(mailerUrl, Environment.GetEnvironmentVariable("AYUDA_TEST_MAILER_CONFIGURED") == "1"),
            GeocodingTimeoutMs = int.TryParse(timeout, out var ms) ? ms : null,
            MigrateOnly = Environment.GetEnvironmentVariable("AYUDA_TEST_MIGRATE_ONLY"),
            GeocoderUsesAppClock = Environment.GetEnvironmentVariable("AYUDA_TEST_GEOCODING_APP_CLOCK") == "1",
        };
    }

    private static readonly HttpClient Http = new(new SocketsHttpHandler { UseProxy = false });

    private sealed class RemoteClock(string url) : IClock
    {
        public long Now() => long.Parse(Http.GetStringAsync(url).GetAwaiter().GetResult());
    }

    private sealed class RemoteMailer(string url, bool configured) : IMailer
    {
        public bool Configured => configured;

        public async Task SendRecoveryCode(string email, string code)
        {
            using var response = await Http.PostAsJsonAsync(url, new { email, code });
            if (!response.IsSuccessStatusCode) throw new InvalidOperationException("Test mailer rejected the message.");
        }

        public void Close() { }
    }
}
