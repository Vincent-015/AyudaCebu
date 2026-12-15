using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using Ayuda.Services;
using Xunit;

namespace Ayuda.Tests;

/// <summary>
/// The recovery e-mail against an in-process SMTP server: implicit TLS (SMTP_SECURE=true, Gmail port 465) and
/// required STARTTLS (SMTP_SECURE=false), App Password authentication, envelope and the exact subject and bodies.
/// </summary>
public sealed class SmtpMailerTests
{
    private sealed class FakeSmtp : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly X509Certificate2 _certificate;
        private readonly bool _implicitTls;
        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
        public List<string> Commands { get; } = new();
        public string Data { get; private set; } = "";
        public bool UsedTls { get; private set; }
        public Task Session { get; }

        public FakeSmtp(bool implicitTls)
        {
            _implicitTls = implicitTls;
            using var key = RSA.Create(2048);
            var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var names = new SubjectAlternativeNameBuilder();
            names.AddDnsName("localhost");
            request.CertificateExtensions.Add(names.Build());
            using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
            _certificate = X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pfx), null);
            _listener.Start();
            Session = Task.Run(Serve);
        }

        private async Task Serve()
        {
            using var client = await _listener.AcceptTcpClientAsync();
            Stream stream = client.GetStream();
            if (_implicitTls) stream = await Upgrade(stream);
            var reader = new StreamReader(stream, Encoding.UTF8, false, 1024, leaveOpen: true);
            async Task Send(string line) { var bytes = Encoding.UTF8.GetBytes(line + "\r\n"); await stream.WriteAsync(bytes); await stream.FlushAsync(); }
            await Send("220 fake.smtp ready");
            while (await reader.ReadLineAsync() is { } line)
            {
                Commands.Add(line);
                if (line.StartsWith("EHLO")) await Send(UsedTls ? "250-fake.smtp\r\n250-AUTH LOGIN PLAIN\r\n250 SMTPUTF8" : "250-fake.smtp\r\n250-STARTTLS\r\n250 SMTPUTF8");
                else if (line == "STARTTLS")
                {
                    await Send("220 go ahead");
                    stream = await Upgrade(stream);
                    reader = new StreamReader(stream, Encoding.UTF8, false, 1024, leaveOpen: true);
                }
                else if (line.StartsWith("AUTH")) await Send("235 accepted");
                else if (line.StartsWith("MAIL FROM") || line.StartsWith("RCPT TO")) await Send("250 ok");
                else if (line == "DATA")
                {
                    await Send("354 end with .");
                    var data = new StringBuilder();
                    while (await reader.ReadLineAsync() is { } dataLine && dataLine != ".") data.Append(dataLine).Append("\r\n");
                    Data = data.ToString();
                    await Send("250 queued");
                }
                else if (line == "QUIT") { await Send("221 bye"); break; }
            }
        }

        private async Task<Stream> Upgrade(Stream stream)
        {
            var tls = new SslStream(stream, false);
            await tls.AuthenticateAsServerAsync(_certificate);
            UsedTls = true;
            return tls;
        }

        public void Dispose() { _listener.Stop(); _certificate.Dispose(); }
    }

    private static SmtpMailer Mailer(FakeSmtp server, bool secure) => new(new AyudaSettings
    {
        SmtpHost = "localhost",
        SmtpPort = server.Port.ToString(),
        SmtpSecure = secure ? "true" : "false",
        SmtpUser = "sender@example.com",
        SmtpPass = "abcd efgh ijkl mnop",
    }, "sender@example.com") { CertificateValidation = (_, _, _, _) => true };

    private static string DecodeQuotedPrintable(string value) =>
        Encoding.UTF8.GetString(Regex.Replace(value.Replace("=\r\n", ""), "=([0-9A-F]{2})", match => ((char)Convert.ToByte(match.Groups[1].Value, 16)).ToString())
            .Select(c => (byte)c).ToArray());

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SendsTheRecoveryCodeOverTls(bool implicitTls)
    {
        using var server = new FakeSmtp(implicitTls);
        await Mailer(server, implicitTls).SendRecoveryCode("user@example.com", "012345");
        await server.Session;
        Assert.True(server.UsedTls);
        var auth = server.Commands.Single(command => command.StartsWith("AUTH PLAIN "));
        Assert.Equal("\0sender@example.com\0abcd efgh ijkl mnop", Encoding.UTF8.GetString(Convert.FromBase64String(auth["AUTH PLAIN ".Length..])));
        Assert.Contains("MAIL FROM:<sender@example.com>", server.Commands);
        Assert.Contains("RCPT TO:<user@example.com>", server.Commands);
        Assert.Contains("Subject: Your AYUDA CEBU password reset code\r\n", server.Data);
        var decoded = DecodeQuotedPrintable(server.Data);
        Assert.Contains(RecoveryMessage.Text("012345").Replace("\n", "\r\n"), decoded);
        Assert.Contains(RecoveryMessage.Html("012345"), decoded);
    }

    [Fact]
    public void ConfigurationRulesMatchMailerCjs()
    {
        Assert.False(new SmtpMailer(new AyudaSettings { SmtpHost = "smtp.gmail.com", SmtpUser = "a@gmail.com" }, "a@gmail.com").Configured);
        Assert.True(new SmtpMailer(new AyudaSettings { SmtpHost = "smtp.gmail.com", SmtpUser = "a@gmail.com", SmtpPass = "x" }, "a@gmail.com").Configured);
        Assert.False(new ResendMailer(null, "a@example.com").Configured);
        Assert.True(new ResendMailer("re_key", "a@example.com").Configured);
        var error = Assert.Throws<InvalidOperationException>(() => MailerFactory.Create(new AyudaSettings { MailProvider = "console" }));
        Assert.Equal("MAIL_PROVIDER must be smtp or resend.", error.Message);
    }
}
