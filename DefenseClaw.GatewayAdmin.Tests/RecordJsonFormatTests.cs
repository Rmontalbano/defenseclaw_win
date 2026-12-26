using System.Reflection;
using System.Text.Json;
using DefenseClaw.GatewayAdmin.Contract;

namespace DefenseClaw.GatewayAdmin.Tests;

/// <summary>
/// The records are on disk on installed machines and are read by helpers and apps of other versions. Helpers before the native one wrote them with the reflection
/// serializer; the generated one must write the same bytes and read the same things.
/// </summary>
public class RecordJsonFormatTests
{
    private static readonly JsonSerializerOptions Reflection = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    private const string Sha = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private const string Awkward = "a \"quoted\" <b>&'+` \\ path C:\\Users\\J\u00fcrgen \u4e2d \ud83d\ude00 \t\r\n \u0001 \u2028 \ud800";

    public static TheoryData<object> Records => new()
    {
        new CopyRecord(1, Sha, "1.0.13", "2026-01-02T03:04:05.0000000Z", Sha, Awkward),
        new CopyRecord(1, Sha, null, "", Sha, ""),
        new HelperRecord(1, Sha, "2026-01-02T03:04:05.0000000Z"),
        new HelperRecord(int.MinValue, Awkward, Awkward),
        new HelperRecord(1, Sha, "x", 3),
        new ReleaseManifest(1, "S-1-5-21-1-2-3-1001", "1.0.13", Sha, Sha, Awkward, "2026-01-02T03:04:05.0000000Z"),
        new ReleaseManifest(1, "S-1-5-21-1-2-3-1001", null, Sha, Sha, "", ""),
        new AdminStatusReport(true, false, true, false, Sha, null, null, null, Array.Empty<string>()),
        new AdminStatusReport(true, true, true, true, Sha, Sha, true, Awkward, new[] { Awkward, "" }, 3),
        new AdminRunResult(1, "restart", -1, "2026-01-02T03:04:05.0000000Z", new List<string> { Awkward, "two" }),
        new AdminRunResult(1, "start", 0, "", Array.Empty<string>()),
    };

    [Theory]
    [MemberData(nameof(Records))]
    public void ToJson_writes_the_bytes_the_reflection_serializer_wrote(object record)
    {
        var expected = JsonSerializer.Serialize(record, record.GetType(), Reflection);

        Assert.Equal(expected, (string)record.GetType().GetMethod("ToJson")!.Invoke(record, null)!);
    }

    [Theory]
    [InlineData(typeof(CopyRecord))]
    [InlineData(typeof(HelperRecord))]
    [InlineData(typeof(ReleaseManifest))]
    [InlineData(typeof(AdminStatusReport))]
    [InlineData(typeof(AdminRunResult))]
    public void TryParse_reads_what_the_reflection_serializer_read(Type type)
    {
        var valid = "\"schema\":1,\"userSid\":\"S-1-5-21-1-2-3-1001\",\"sha256\":\"" + Sha + "\",\"gatewaySha256\":\"" + Sha + "\",\"zipSha256\":\"" + Sha + "\"";
        string[] inputs =
        [
            "{" + valid + "}",                                                       // members missing: they take their defaults
            "{" + valid + ",\"unknown\":{\"a\":[1]},\"version\":null}",              // unknown members are ignored
            "{" + valid + ",\"lines\":[\"a\",null],\"problems\":null}",
            "{" + valid + ",\"schema\":1}",                                          // a repeated member
            "{" + valid.Replace("schema", "Schema", StringComparison.Ordinal) + "}", // names are case-sensitive
            "{" + valid + ",}",                                                      // trailing comma
            "{" + valid + "} x",
            "{\"schema\":\"1\",\"exitCode\":\"0\",\"helperInstalled\":1}",             // wrong types
            "[]", "null", "{}",
        ];

        var parse = type.GetMethod("TryParse", BindingFlags.Public | BindingFlags.Static)!;
        foreach (var json in inputs)
        {
            object? expected;
            try
            {
                expected = JsonSerializer.Deserialize(json, type, Reflection);
            }
            catch (JsonException)
            {
                expected = null;
            }

            var actual = parse.Invoke(null, [json]);

            // The hash-carrying records also refuse a record that parses but is not valid, so null is allowed there and only there.
            if (actual is null && expected is not null)
            {
                Assert.True(type != typeof(AdminStatusReport) && type != typeof(AdminRunResult), json);
                Assert.True(json.StartsWith("{}", StringComparison.Ordinal) || json.Contains("Schema\"", StringComparison.Ordinal), json);
                continue;
            }

            Assert.Equal(JsonSerializer.Serialize(expected, type, Reflection), JsonSerializer.Serialize(actual, type, Reflection));
        }
    }

    [Fact]
    public void A_record_an_installed_helper_wrote_is_still_read()
    {
        var copy = CopyRecord.TryParse("{\r\n  \"schema\": 1,\r\n  \"sha256\": \"" + Sha.ToUpperInvariant() + "\",\r\n  \"version\": \"1.0.13\",\r\n  \"installedUtc\": \"2026-01-02T03:04:05.0000000Z\",\r\n  \"sourceSha256\": \"" + Sha + "\",\r\n  \"signatureState\": \"ok\"\r\n}");
        Assert.Equal(new CopyRecord(1, Sha, "1.0.13", "2026-01-02T03:04:05.0000000Z", Sha, "ok"), copy);

        var helper = HelperRecord.TryParse("{\r\n  \"schema\": 1,\r\n  \"sha256\": \"" + Sha + "\",\r\n  \"installedUtc\": \"x\"\r\n}");
        Assert.Equal(new HelperRecord(1, Sha, "x"), helper);
    }
}
