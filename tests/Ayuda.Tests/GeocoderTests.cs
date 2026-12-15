using System.Net;
using System.Text;
using Ayuda.Services;
using Xunit;

namespace Ayuda.Tests;

/// <summary>
/// Ports of the module-level tests in tests/geocoding.test.cjs (they called createGeocoder directly).
/// The HTTP-level geocoding tests run unmodified against the server via tests/node-compat.
/// </summary>
public sealed class GeocoderTests
{
    private sealed class Provider(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Calls { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (Calls) Calls.Add(request);
            return respond(request, cancellationToken);
        }
    }

    private static HttpResponseMessage Address(string? address = "Guadalupe, Cebu City, Philippines") => new(HttpStatusCode.OK)
    {
        Content = new StringContent(address is null ? "{\"display_name\":null}" : "{\"display_name\":" + System.Text.Json.JsonSerializer.Serialize(address) + "}", Encoding.UTF8, "application/json"),
    };

    private sealed class Service
    {
        public long Timestamp = 10000;
        public Provider Provider = null!;
        public Geocoder Geocoder = null!;
    }

    private static Service Create(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? respond = null, string? reverseUrl = null, string? userAgent = null)
    {
        var service = new Service();
        service.Provider = new Provider(respond ?? ((_, _) => Task.FromResult(Address())));
        service.Geocoder = new Geocoder(new GeocoderOptions
        {
            AppOrigin = "https://ayuda.example.test",
            Clock = () => service.Timestamp,
            RequestGate = new GeocoderGate(),
            Handler = service.Provider,
            ReverseUrl = reverseUrl,
            UserAgent = userAgent,
        });
        return service;
    }

    [Fact]
    public void ValidCoordinatesMatchesTheOriginalBounds()
    {
        Assert.False(Geocoder.ValidCoordinates(double.PositiveInfinity, 0));
        Assert.False(Geocoder.ValidCoordinates(0, double.NaN));
        Assert.True(Geocoder.ValidCoordinates(-90, 180));
        Assert.True(Geocoder.ValidCoordinates(90, -180));
    }

    [Fact]
    public async Task AddressLengthIsBoundedMissingAddressesRemainUsableAndProviderConfigurationIsSwitchable()
    {
        var geocoder = Create((request, _) =>
        {
            Assert.Equal("/custom/reverse", request.RequestUri!.AbsolutePath);
            Assert.Contains("key=example", request.RequestUri.Query);
            Assert.Equal("AYUDA-Cebu/1.0 (contact: operator@example.test)", request.Headers.UserAgent.ToString());
            return Task.FromResult(Address("  " + new string('A', 600)));
        }, "https://geocoding.example.test/custom/reverse?key=example", "AYUDA-Cebu/1.0 (contact: operator@example.test)");
        Assert.Equal(500, (await geocoder.Geocoder.Reverse(10, 123)).Length);
        var empty = Create((_, _) => Task.FromResult(Address(null)));
        Assert.Equal("", await empty.Geocoder.Reverse(10, 123));
        var absent = Create((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("") }));
        Assert.Equal("", await absent.Geocoder.Reverse(10, 123));
    }

    [Fact]
    public async Task TheProviderCacheExpiresAndRemainsBounded()
    {
        var service = Create();
        Assert.NotEmpty(await service.Geocoder.Reverse(0, 0));
        Assert.NotEmpty(await service.Geocoder.Reverse(0, 0));
        Assert.Single(service.Provider.Calls);
        service.Timestamp += 24 * 60 * 60 * 1000;
        await service.Geocoder.Reverse(0, 0);
        Assert.Equal(2, service.Provider.Calls.Count); // expired cached addresses are fetched again
        for (var index = 1; index <= 500; index++)
        {
            service.Timestamp += 1100;
            await service.Geocoder.Reverse(index / 1000.0, 0);
        }
        service.Timestamp += 1100;
        await service.Geocoder.Reverse(0, 0);
        Assert.Equal(503, service.Provider.Calls.Count); // the oldest entry is evicted when the cache reaches capacity
    }

    [Fact]
    public async Task ClosingTheGeocoderImmediatelyAbortsAnInFlightRequestAndPreventsNewRequests()
    {
        var started = new TaskCompletionSource();
        CancellationToken signal = default;
        var service = Create(async (_, token) =>
        {
            signal = token;
            started.SetResult();
            await Task.Delay(Timeout.Infinite, token);
            throw new InvalidOperationException("unreachable");
        });
        var lookup = service.Geocoder.Reverse(10, 123);
        await started.Task;
        service.Geocoder.Close();
        var error = await Assert.ThrowsAsync<GeocodingException>(() => lookup);
        Assert.Equal(503, error.Status);
        Assert.True(signal.IsCancellationRequested);
        var next = await Assert.ThrowsAsync<GeocodingException>(() => service.Geocoder.Reverse(11, 123));
        Assert.Equal(503, next.Status);
    }

    [Fact]
    public async Task SeparateGeocodersShareTheProcessWideProviderGateIncludingConcurrentLookups()
    {
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 86400000;
        var gate = new GeocoderGate(); // stands in for GeocoderGate.Shared, which every app instance uses by default
        var finish = new TaskCompletionSource<HttpResponseMessage>();
        var first = new Geocoder(new GeocoderOptions { Clock = () => timestamp, RequestGate = gate, Handler = new Provider((_, _) => finish.Task) });
        var second = new Geocoder(new GeocoderOptions { Clock = () => timestamp, RequestGate = gate, Handler = new Provider((_, _) => Task.FromResult(Address())) });
        try
        {
            var lookup = first.Reverse(10, 123);
            timestamp += 1500;
            var busy = await Assert.ThrowsAsync<GeocodingException>(() => second.Reverse(11, 123));
            Assert.Equal(429, busy.Status); // only one provider request may be in flight
            finish.SetResult(Address());
            await lookup;
            Assert.NotEmpty(await second.Reverse(11, 123));
            var spaced = await Assert.ThrowsAsync<GeocodingException>(() => first.Reverse(12, 123));
            Assert.Equal(429, spaced.Status); // instances also share spacing after completion
        }
        finally
        {
            first.Close();
            second.Close();
        }
    }

    [Fact]
    public void AppInstancesShareOneGateByDefault()
    {
        Assert.Same(GeocoderGate.Shared, GeocoderGate.Shared);
        Assert.Throws<InvalidOperationException>(() => new Geocoder(new GeocoderOptions { ReverseUrl = "ftp://example.test/reverse" }));
        Assert.Throws<InvalidOperationException>(() => new Geocoder(new GeocoderOptions { ReverseUrl = "https://user:pass@example.test/reverse" }));
    }
}
