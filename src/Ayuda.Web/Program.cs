using System.Net;
using Ayuda;
using Ayuda.Data;
using Ayuda.Infrastructure;
using Ayuda.Services;
using Ayuda.Testing;

// Port of server/index.cjs + createApp() in server/app.cjs. Startup checks, their order and their messages are unchanged.
try
{
    return await Run(args);
}
catch (Exception error)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}

static async Task<int> Run(string[] args)
{
    var contentRoot = new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory }
        .FirstOrDefault(path => Directory.Exists(Path.Combine(path, "wwwroot"))) ?? Directory.GetCurrentDirectory();
    var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = args, ContentRootPath = contentRoot });
    builder.Logging.ClearProviders(); // The Node server printed only its own messages.
    var settings = AyudaSettings.From(builder.Configuration);
    var hooks = TestHooks.FromEnvironment();

    if (hooks.MigrateOnly is { } migratePath)
    {
        // Test support: run the schema/migration step on a database file and exit (used by the original migration tests).
        using var migrated = Database.Open(migratePath);
        return 0;
    }

    var port = AyudaSettings.JsNumber(settings.Port ?? "3000");
    var host = settings.Host ?? "127.0.0.1";
    var origin = settings.AppOrigin ?? $"http://localhost:{Js.Number(port)}";
    var secret = settings.OtpSecret;
    if (secret is null || secret.Length < 32) throw new InvalidOperationException("Set OTP_SECRET to a random secret of at least 32 characters in .env. See .env.example.");
    if (double.IsNaN(port) || double.IsInfinity(port) || Math.Floor(port) != port || port < (hooks.Enabled ? 0 : 1) || port > 65535)
        throw new InvalidOperationException("PORT must be between 1 and 65535.");
    var secureCookies = settings.CookieSecure == "true";
    if (settings.NodeEnv == "production" && (!secureCookies || !origin.StartsWith("https://", StringComparison.Ordinal)))
        throw new InvalidOperationException("Production requires an HTTPS APP_ORIGIN and COOKIE_SECURE=true.");
    var originUri = ParseUrl(origin);
    if (originUri.AbsolutePath != "/" || originUri.Query.Length > 1 || originUri.Fragment.Length > 1)
        throw new InvalidOperationException("APP_ORIGIN must be an origin such as http://localhost:3000, without a path.");
    var mailer = hooks.Mailer ?? MailerFactory.Create(settings);

    // createApp()
    var db = Database.Open(Path.GetFullPath(settings.DatabasePath ?? "./data/ayuda.sqlite"));
    var appOrigin = OriginOf(ParseUrl(origin));
    var clock = hooks.Clock ?? new SystemClock();
    var geocoder = new Geocoder(new GeocoderOptions
    {
        AppOrigin = appOrigin,
        ReverseUrl = settings.GeocodingReverseUrl,
        UserAgent = settings.GeocodingUserAgent,
        Clock = hooks.GeocoderUsesAppClock ? clock.Now : new SystemClock().Now,
        TimeoutMs = hooks.GeocodingTimeoutMs ?? 7000,
    });
    var logger = new ConsoleAppLogger();
    var core = new AyudaCore(db, clock, new EventLoop(), mailer, geocoder, logger, secret, appOrigin, secureCookies);
    await core.Initialize(settings.AdminName, settings.AdminEmail, settings.AdminPassword,
        adminConfigured: settings.AdminEmail is not null || settings.AdminPassword is not null);

    builder.Services.AddSingleton(core);
    builder.Services.AddSingleton<IAppLogger>(logger);
    builder.Services.AddHostedService<CleanupService>();
    builder.Services.AddControllers();
    builder.WebHost.ConfigureKestrel(options =>
    {
        options.AddServerHeader = false;
        options.Limits.MaxRequestBodySize = null; // express.json enforces its own 5 MB limit
        var listenPort = (int)port;
        if (host == "localhost") options.ListenLocalhost(listenPort);
        else if (IPAddress.TryParse(host, out var address)) options.Listen(address, listenPort);
        else options.Listen(Dns.GetHostAddresses(host).First(), listenPort);
    });

    if (!mailer.Configured) Console.Error.WriteLine("Email delivery is not configured. Complete the Gmail SMTP settings in .env to enable password recovery.");
    using (await core.Loop.EnterAsync())
    {
        if (db.Get("SELECT id FROM users WHERE role = 'DSWS_ADMIN'") is null)
            Console.Error.WriteLine("No DSWS administrator exists. Set ADMIN_EMAIL and ADMIN_PASSWORD in .env, then restart.");
    }

    var app = builder.Build();
    app.Use(Pipeline.RawPath);
    app.Use(Pipeline.SecurityHeaders);
    app.Use(Pipeline.Errors);
    app.Use(Pipeline.Api);
    app.UseRouting();
    app.UseEndpoints(_ => { });
    app.MapControllers();
    app.Run(Pipeline.NotFound);

    app.Lifetime.ApplicationStopped.Register(() =>
    {
        core.Geocoder.Close();
        core.Jobs.WhenAll().Wait(TimeSpan.FromSeconds(60));
        core.Dispose();
    });

    try
    {
        await app.StartAsync();
    }
    catch (Exception)
    {
        Console.Error.WriteLine("Could not start AYUDA. Check HOST/PORT and whether another server is running.");
        core.Dispose();
        return 1;
    }
    Console.WriteLine($"AYUDA CEBU is running at {origin}");
    if (hooks.Enabled)
    {
        var bound = app.Urls.Select(url => new Uri(url).Port).First();
        Console.WriteLine($"AYUDA_TEST_LISTENING {bound}");
    }
    await app.WaitForShutdownAsync();
    return 0;
}

static Uri ParseUrl(string value)
{
    if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.IsFile || uri.IsUnc) throw new InvalidOperationException("Invalid URL");
    return uri;
}

/// <summary>new URL(value).origin</summary>
static string OriginOf(Uri uri)
{
    if (uri.Scheme is not ("http" or "https" or "ws" or "wss" or "ftp")) return "null";
    var hostName = uri.HostNameType == UriHostNameType.IPv6 ? uri.Host : uri.IdnHost;
    return $"{uri.Scheme}://{hostName}{(uri.IsDefaultPort ? "" : ":" + uri.Port)}";
}

/// <summary>The original setInterval: every 30 minutes remove expired sessions, recovery codes and rate-limit buckets.</summary>
public sealed class CleanupService(AyudaCore core) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(30));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                using (await core.Loop.EnterAsync())
                {
                    core.Db.Run("DELETE FROM sessions WHERE expires_at <= ?", core.Now());
                    core.Db.Run("DELETE FROM password_resets WHERE expires_at <= ?", core.Now());
                    core.Db.Run("DELETE FROM rate_limits WHERE expires_at <= ?", core.Now());
                }
            }
        }
        catch (OperationCanceledException) { }
    }
}
