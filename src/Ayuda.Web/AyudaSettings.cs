namespace Ayuda;

/// <summary>
/// Typed settings. Keys keep the original environment-variable names (HOST, PORT, OTP_SECRET, …) and are read from
/// appsettings.json, User Secrets (development) and environment variables, in increasing order of precedence.
/// An empty value counts as unset, exactly like <c>process.env.X || default</c>.
/// </summary>
public sealed class AyudaSettings
{
    public string? Host { get; init; }
    public string? Port { get; init; }
    public string? AppOrigin { get; init; }
    public string? CookieSecure { get; init; }
    public string? DatabasePath { get; init; }
    public string? OtpSecret { get; init; }
    public string? AdminName { get; init; }
    public string? AdminEmail { get; init; }
    public string? AdminPassword { get; init; }
    public string? MailProvider { get; init; }
    public string? SmtpHost { get; init; }
    public string? SmtpPort { get; init; }
    public string? SmtpSecure { get; init; }
    public string? SmtpUser { get; init; }
    public string? SmtpPass { get; init; }
    public string? MailFrom { get; init; }
    public string? ResendApiKey { get; init; }
    public string? GeocodingReverseUrl { get; init; }
    public string? GeocodingUserAgent { get; init; }
    public string? NodeEnv { get; init; }

    public static AyudaSettings From(IConfiguration configuration)
    {
        string? Read(string key)
        {
            var value = configuration[key];
            return string.IsNullOrEmpty(value) ? null : value;
        }
        return new AyudaSettings
        {
            Host = Read("HOST"),
            Port = Read("PORT"),
            AppOrigin = Read("APP_ORIGIN"),
            CookieSecure = Read("COOKIE_SECURE"),
            DatabasePath = Read("DATABASE_PATH"),
            OtpSecret = Read("OTP_SECRET"),
            AdminName = Read("ADMIN_NAME"),
            AdminEmail = Read("ADMIN_EMAIL"),
            AdminPassword = Read("ADMIN_PASSWORD"),
            MailProvider = Read("MAIL_PROVIDER"),
            SmtpHost = Read("SMTP_HOST"),
            SmtpPort = Read("SMTP_PORT"),
            SmtpSecure = Read("SMTP_SECURE"),
            SmtpUser = Read("SMTP_USER"),
            SmtpPass = Read("SMTP_PASS"),
            MailFrom = Read("MAIL_FROM"),
            ResendApiKey = Read("RESEND_API_KEY"),
            GeocodingReverseUrl = Read("GEOCODING_REVERSE_URL"),
            GeocodingUserAgent = Read("GEOCODING_USER_AGENT"),
            NodeEnv = Read("NODE_ENV"),
        };
    }

    /// <summary>JavaScript Number(value) for the PORT setting.</summary>
    public static double JsNumber(string value)
    {
        var text = Infrastructure.Js.Trim(value);
        if (text.Length == 0) return 0;
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return long.TryParse(text[2..], System.Globalization.NumberStyles.AllowHexSpecifier, null, out var hex) ? hex : double.NaN;
        if (text.StartsWith("0o", StringComparison.OrdinalIgnoreCase))
        {
            try { return Convert.ToInt64(text[2..], 8); } catch { return double.NaN; }
        }
        if (text.StartsWith("0b", StringComparison.OrdinalIgnoreCase))
        {
            try { return Convert.ToInt64(text[2..], 2); } catch { return double.NaN; }
        }
        if (text is "Infinity" or "+Infinity") return double.PositiveInfinity;
        if (text == "-Infinity") return double.NegativeInfinity;
        if (!System.Text.RegularExpressions.Regex.IsMatch(text, @"^[+-]?(?:[0-9]+\.?[0-9]*|\.[0-9]+)(?:[eE][+-]?[0-9]+)?\z")) return double.NaN;
        return double.Parse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture);
    }
}
