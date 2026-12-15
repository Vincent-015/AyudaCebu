using System.Text.Json;
using System.Text.Json.Nodes;
using Ayuda.Data;
using Ayuda.Infrastructure;
using Ayuda.Security;
using Xunit;

namespace Ayuda.Tests;

/// <summary>
/// Pins the C# primitives to values produced by the ORIGINAL server code (server/security.cjs,
/// server/transaction-references.cjs and V8's JSON.stringify/trim). Regenerate TestData/node-vectors.json with
/// TestData/generate-node-vectors.cjs.
/// </summary>
public sealed class NodeParityTests
{
    private static readonly JsonElement Vectors = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "TestData", "node-vectors.json"))).RootElement;

    private static IEnumerable<(JsonElement Input, JsonElement Expected)> Pairs(string name) =>
        Vectors.GetProperty(name).EnumerateArray().Select(pair => (pair[0], pair[1]));

    [Fact]
    public async Task VerifiesPasswordHashesCreatedByTheNodeServer()
    {
        Assert.True(await SecurityUtil.VerifyPassword("Testing-password-938!", Vectors.GetProperty("hash").GetString()));
        Assert.False(await SecurityUtil.VerifyPassword("Testing-password-938?", Vectors.GetProperty("hash").GetString()));
        Assert.True(await SecurityUtil.VerifyPassword("pässwörd-ñ-₱-密码", Vectors.GetProperty("unicodeHash").GetString()));
    }

    [Fact]
    public async Task HashesUseTheSameFormatAndRoundTrip()
    {
        var hash = await SecurityUtil.HashPassword("Changed-password-174!");
        Assert.Matches("^scrypt\\$[a-f0-9]{32}\\$[a-f0-9]{64}$", hash);
        Assert.True(await SecurityUtil.VerifyPassword("Changed-password-174!", hash));
        Assert.False(await SecurityUtil.VerifyPassword("Changed-password-174!", "bcrypt$x$y"));
    }

    [Fact]
    public void DigestsMatchNode()
    {
        Assert.Equal(Vectors.GetProperty("digest").GetString(), SecurityUtil.Digest("hello"));
        Assert.Equal(Vectors.GetProperty("code").GetString(),
            SecurityUtil.CodeDigest("test-only-secret-0123456789abcdef", "user@example.com", "c0ffee00-0000-4000-8000-000000000000", "012345"));
        Assert.Equal(Vectors.GetProperty("codeUnicode").GetString(),
            SecurityUtil.CodeDigest(new string('s', 40), "ñ\"\\\u2028@example.com", "id", "999999"));
    }

    [Fact]
    public void ValidatorsMatchSecurityCjs()
    {
        foreach (var (input, expected) in Pairs("emails")) Assert.Equal(expected.GetBoolean(), SecurityUtil.ValidEmail(input.GetString()));
        foreach (var (input, expected) in Pairs("phones")) Assert.Equal(expected.GetBoolean(), SecurityUtil.ValidPhilippineMobile(input.GetString()));
        foreach (var (input, expected) in Pairs("passwords")) Assert.Equal(expected.GetBoolean(), SecurityUtil.ValidPassword(input.GetString()));
    }

    [Fact]
    public void NumbersSerializeLikeJavaScript()
    {
        foreach (var (input, expected) in Pairs("numbers"))
            Assert.Equal(expected.GetString(), Js.Number(double.Parse(input.GetRawText(), System.Globalization.CultureInfo.InvariantCulture)));
        Assert.Equal("{\"n\":-0.5,\"z\":0}", Js.Stringify(new JsonObject { ["n"] = -0.5, ["z"] = -0.0 }));
    }

    [Fact]
    public void StringsSerializeLikeJsonStringify()
    {
        foreach (var (input, expected) in Pairs("strings"))
            Assert.Equal(expected.GetString(), Js.Stringify(JsonBodyString(input)));
    }

    [Fact]
    public void TrimMatchesStringPrototypeTrim()
    {
        foreach (var (input, expected) in Pairs("trims")) Assert.Equal(expected.GetString(), Js.Trim(input.GetString()!));
    }

    [Fact]
    public void ReferenceCodesUsePhilippineDates()
    {
        foreach (var (input, expected) in Pairs("dates")) Assert.Equal(expected.GetString(), TransactionReferences.ReferenceDate(input.GetString()));
        var refs = Vectors.GetProperty("refs");
        Assert.Equal(refs[0].GetString(), TransactionReferences.Format("REQ", "20260922", 1));
        Assert.Equal(refs[1].GetString(), TransactionReferences.Format("DON", "20260922", 1000));
    }

    [Fact]
    public void IsoTimestampsAlwaysHaveMilliseconds()
    {
        Assert.Equal("2026-09-22T10:00:00.000Z", Js.IsoString(1790071200000));
        Assert.Equal("1970-01-01T00:00:00.001Z", Js.IsoString(1));
    }

    private static string JsonBodyString(JsonElement element) => JsonBody.ReadString(element);
}
