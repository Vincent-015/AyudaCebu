using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Text.Json.Nodes;
using Ayuda.Infrastructure;

namespace Ayuda.Services;

/// <summary>Port of server/mailer.cjs: Gmail SMTP (App Password) or Resend, same message, same settings.</summary>
public interface IMailer
{
    bool Configured { get; }
    Task SendRecoveryCode(string email, string code);
    void Close();
}

public static class RecoveryMessage
{
    public const string Subject = "Your AYUDA CEBU password reset code";

    public static string Text(string code) =>
        $"Your AYUDA CEBU verification code is {code}.\n\nThis code expires in 10 minutes and can be used once to reset your password.\nIf you did not request this, you can ignore this email.";

    public static string Html(string code) =>
        $"<div style=\"font-family:Arial,sans-serif;color:#14223f\"><h2>Reset your AYUDA CEBU password</h2><p>Your verification code:</p><p style=\"font-size:32px;font-weight:bold;letter-spacing:6px\">{code}</p><p>This code expires in 10 minutes and can be used once.</p><p>If you did not request this, you can ignore this email.</p></div>";
}

public static class MailerFactory
{
    public static IMailer Create(AyudaSettings settings)
    {
        var provider = settings.MailProvider ?? "smtp";
        var from = settings.MailFrom ?? settings.SmtpUser;
        if (provider == "resend") return new ResendMailer(settings.ResendApiKey, from);
        if (provider != "smtp") throw new InvalidOperationException("MAIL_PROVIDER must be smtp or resend.");
        return new SmtpMailer(settings, from);
    }
}

public sealed class ResendMailer(string? apiKey, string? from) : IMailer
{
    private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };

    public bool Configured => !string.IsNullOrEmpty(apiKey) && !string.IsNullOrEmpty(from);

    public async Task SendRecoveryCode(string email, string code)
    {
        var payload = new JsonObject
        {
            ["from"] = from,
            ["to"] = new JsonArray(email),
            ["subject"] = RecoveryMessage.Subject,
            ["text"] = RecoveryMessage.Text(code),
            ["html"] = RecoveryMessage.Html(code),
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.resend.com/emails")
        {
            Content = new StringContent(Js.Stringify(payload), Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(30000));
        using var response = await Http.SendAsync(request, timeout.Token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException("Email provider rejected the message");
    }

    public void Close() { }
}

/// <summary>
/// SMTP delivery with the same transport settings nodemailer used: implicit TLS on 465 unless SMTP_SECURE=false,
/// in which case STARTTLS is required; TLS 1.2 or newer; 10 s connection and greeting timeouts, 30 s socket timeout.
/// </summary>
public sealed class SmtpMailer : IMailer
{
    private readonly string? _host, _user, _pass, _from;
    private readonly int _port;
    private readonly bool _secure;

    public SmtpMailer(AyudaSettings settings, string? from)
    {
        _host = settings.SmtpHost;
        _user = settings.SmtpUser;
        _pass = settings.SmtpPass;
        _from = from;
        var port = AyudaSettings.JsNumber(settings.SmtpPort ?? "465");
        _port = double.IsNaN(port) ? 465 : (int)port;
        _secure = settings.SmtpSecure != "false";
        Configured = !string.IsNullOrEmpty(_host) && !string.IsNullOrEmpty(_user) && !string.IsNullOrEmpty(_pass) && !string.IsNullOrEmpty(from);
    }

    public bool Configured { get; }

    /// <summary>Allows tests to accept a self-signed certificate. Never set in production code.</summary>
    public RemoteCertificateValidationCallback? CertificateValidation { get; init; }

    public async Task SendRecoveryCode(string email, string code)
    {
        if (!Configured) throw new InvalidOperationException("Email is not configured");
        using var client = new TcpClient();
        using (var connect = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
            await client.ConnectAsync(_host!, _port, connect.Token).ConfigureAwait(false);
        Stream stream = client.GetStream();
        if (_secure) stream = await StartTls(stream).ConfigureAwait(false);
        var session = new SmtpSession(stream);
        await session.Expect(220, TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        var hostname = ClientName();
        var capabilities = await session.Command($"EHLO {hostname}", 250).ConfigureAwait(false);
        if (!_secure)
        {
            if (!capabilities.Any(line => line.StartsWith("STARTTLS", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("Server does not support STARTTLS");
            await session.Command("STARTTLS", 220).ConfigureAwait(false);
            session = new SmtpSession(await StartTls(stream).ConfigureAwait(false));
            capabilities = await session.Command($"EHLO {hostname}", 250).ConfigureAwait(false);
        }
        var auth = capabilities.FirstOrDefault(line => line.StartsWith("AUTH", StringComparison.OrdinalIgnoreCase)) ?? "";
        if (auth.Contains("PLAIN", StringComparison.OrdinalIgnoreCase) || !auth.Contains("LOGIN", StringComparison.OrdinalIgnoreCase))
        {
            var token = Convert.ToBase64String(Encoding.UTF8.GetBytes($"\0{_user}\0{_pass}"));
            await session.Command($"AUTH PLAIN {token}", 235).ConfigureAwait(false);
        }
        else
        {
            await session.Command("AUTH LOGIN", 334).ConfigureAwait(false);
            await session.Command(Convert.ToBase64String(Encoding.UTF8.GetBytes(_user!)), 334).ConfigureAwait(false);
            await session.Command(Convert.ToBase64String(Encoding.UTF8.GetBytes(_pass!)), 235).ConfigureAwait(false);
        }
        var fromAddress = Address(_from!);
        await session.Command($"MAIL FROM:<{fromAddress}>", 250).ConfigureAwait(false);
        await session.Command($"RCPT TO:<{email}>", 250, 251).ConfigureAwait(false);
        await session.Command("DATA", 354).ConfigureAwait(false);
        await session.Command(BuildMessage(_from!, email, code) + "\r\n.", 250).ConfigureAwait(false);
        try { await session.Command("QUIT", 221).ConfigureAwait(false); } catch { /* the message was accepted */ }
    }

    private async Task<Stream> StartTls(Stream inner)
    {
        var tls = new SslStream(inner, leaveInnerStreamOpen: false, CertificateValidation);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = _host,
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
        }, timeout.Token).ConfigureAwait(false);
        return tls;
    }

    private static string ClientName()
    {
        var name = System.Net.Dns.GetHostName();
        return name.Contains('.') ? name : "[127.0.0.1]";
    }

    private static string Address(string value)
    {
        var start = value.LastIndexOf('<');
        var end = value.LastIndexOf('>');
        return start >= 0 && end > start ? value[(start + 1)..end].Trim() : value.Trim();
    }

    public static string BuildMessage(string from, string to, string code)
    {
        var boundary = "--_NmP-" + Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(8)) + "-Part_1";
        var domain = Address(from) is var address && address.Contains('@') ? address[(address.IndexOf('@') + 1)..] : "localhost";
        var lines = new StringBuilder();
        lines.Append("Content-Type: multipart/alternative;\r\n boundary=\"").Append(boundary).Append("\"\r\n");
        lines.Append("From: ").Append(from).Append("\r\n");
        lines.Append("To: ").Append(to).Append("\r\n");
        lines.Append("Subject: ").Append(RecoveryMessage.Subject).Append("\r\n");
        lines.Append("Message-ID: <").Append(Guid.NewGuid().ToString()).Append('@').Append(domain).Append(">\r\n");
        lines.Append("Date: ").Append(DateTimeOffset.UtcNow.ToString("ddd, dd MMM yyyy HH:mm:ss +0000", System.Globalization.CultureInfo.InvariantCulture)).Append("\r\n");
        lines.Append("MIME-Version: 1.0\r\n\r\n");
        lines.Append("--").Append(boundary).Append("\r\n");
        lines.Append("Content-Type: text/plain; charset=utf-8\r\nContent-Transfer-Encoding: quoted-printable\r\n\r\n");
        lines.Append(QuotedPrintable(RecoveryMessage.Text(code))).Append("\r\n");
        lines.Append("--").Append(boundary).Append("\r\n");
        lines.Append("Content-Type: text/html; charset=utf-8\r\nContent-Transfer-Encoding: quoted-printable\r\n\r\n");
        lines.Append(QuotedPrintable(RecoveryMessage.Html(code))).Append("\r\n");
        lines.Append("--").Append(boundary).Append("--");
        // Dot-stuffing for the SMTP DATA phase.
        return string.Join("\r\n", lines.ToString().Split("\r\n").Select(line => line.StartsWith('.') ? "." + line : line));
    }

    public static string QuotedPrintable(string text)
    {
        var output = new StringBuilder();
        foreach (var (line, index) in text.Replace("\r\n", "\n").Split('\n').Select((line, index) => (line, index)))
        {
            if (index > 0) output.Append("\r\n");
            var encoded = new StringBuilder();
            var bytes = Encoding.UTF8.GetBytes(line);
            for (var i = 0; i < bytes.Length; i++)
            {
                var b = bytes[i];
                var last = i == bytes.Length - 1;
                var literal = (b >= 33 && b <= 126 && b != (byte)'=') || ((b == (byte)' ' || b == (byte)'\t') && !last);
                encoded.Append(literal ? ((char)b).ToString() : "=" + b.ToString("X2"));
            }
            // Soft line breaks keep every line within 76 characters.
            var current = encoded.ToString();
            while (current.Length > 76)
            {
                var cut = 75;
                if (current[cut - 1] == '=') cut -= 1;
                else if (current[cut - 2] == '=') cut -= 2;
                output.Append(current[..cut]).Append("=\r\n");
                current = current[cut..];
            }
            output.Append(current);
        }
        return output.ToString();
    }

    public void Close() { }

    private sealed class SmtpSession(Stream stream)
    {
        private readonly StreamReader _reader = new(stream, new UTF8Encoding(false), false, 1024, leaveOpen: true);

        public async Task<List<string>> Command(string command, params int[] expected)
        {
            var bytes = Encoding.UTF8.GetBytes(command + "\r\n");
            using (var write = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
                await stream.WriteAsync(bytes, write.Token).ConfigureAwait(false);
            return await Expect(expected, TimeSpan.FromSeconds(30)).ConfigureAwait(false);
        }

        public Task<List<string>> Expect(int code, TimeSpan timeout) => Expect(new[] { code }, timeout);

        private async Task<List<string>> Expect(int[] expected, TimeSpan timeout)
        {
            var lines = new List<string>();
            using var cancel = new CancellationTokenSource(timeout);
            while (true)
            {
                var line = await _reader.ReadLineAsync(cancel.Token).ConfigureAwait(false)
                    ?? throw new IOException("Connection closed by the SMTP server");
                if (line.Length < 3 || !int.TryParse(line[..3], out var status)) throw new IOException("Invalid SMTP response");
                lines.Add(line.Length > 4 ? line[4..] : "");
                if (line.Length > 3 && line[3] == '-') continue;
                if (!expected.Contains(status)) throw new IOException("Unexpected SMTP response");
                return lines;
            }
        }
    }
}
