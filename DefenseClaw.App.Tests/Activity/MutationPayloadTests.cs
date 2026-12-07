using DefenseClaw.App.ViewModels;
using DefenseClaw.Core.Audit;

namespace DefenseClaw.App.Tests.Activity;

/// <summary>
/// The Mutations inspector for a native change row of runtime 1.0.4 and later (CUST-464): its record comes from <c>payload_json</c> (see
/// <c>MutationReaderPayloadTests</c> in the Core suite), and a record too large to load still takes the Recorded section with the reason.
/// </summary>
public sealed class MutationPayloadTests
{
    private static MutationItem Audit(string structured) => new(
        "m-1", MutationSource.Audit, DateTimeOffset.UtcNow, "2026-12-01T10:00:00Z", "cli", "config.change.applied", string.Empty, "config", "change m-1",
        string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, null, "compliance.activity", structured);

    [Fact]
    public void A_record_from_payload_json_is_shown_as_the_recorded_detail()
    {
        var row = new MutationRow(Audit("{\"defenseclaw.admin.operation\":\"update\"}") with { RecordedColumn = "payload_json" });

        Assert.Equal(MutationDiffMode.Recorded, row.Mode);
        Assert.Contains("\"defenseclaw.admin.operation\": \"update\"", row.RecordedText, StringComparison.Ordinal);
    }

    [Fact]
    public void An_oversized_payload_json_still_takes_the_recorded_section_with_the_reason()
    {
        var row = new MutationRow(Audit(string.Empty) with
        {
            RecordedColumn = "payload_json",
            Oversized = new[] { new OversizedValue("payload_json", 300_000, MutationReader.PayloadLimit) },
        });

        Assert.Equal(MutationDiffMode.Recorded, row.Mode);
        Assert.StartsWith("(not shown: payload_json is", row.RecordedText, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("payload_json")]
    [InlineData("structured_json")]
    public void The_recorded_detail_is_shown_masked_with_runtime_placeholders_kept(string column)
    {
        var item = Audit("{\"defenseclaw.admin.operation\":\"update\",\"note\":\"set password=hunter2-synthetic\",\"api_key\":\"sk-synthetic-value\",\"old\":\"<redacted len=8 sha=00ff>\"}") with { RecordedColumn = column };
        var row = new MutationRow(item);

        Assert.DoesNotContain("hunter2-synthetic", row.RecordedText, StringComparison.Ordinal);
        Assert.DoesNotContain("sk-synthetic-value", row.RecordedText, StringComparison.Ordinal);
        Assert.Contains("<redacted len=8 sha=00ff>", row.RecordedText, StringComparison.Ordinal);
        Assert.Contains("\"defenseclaw.admin.operation\": \"update\"", row.RecordedText, StringComparison.Ordinal);
        Assert.Contains("sk-synthetic-value", item.StructuredJson, StringComparison.Ordinal); // what was read is untouched
    }

    [Fact]
    public void A_row_with_no_record_is_still_none()
    {
        Assert.Equal(MutationDiffMode.None, new MutationRow(Audit(string.Empty)).Mode);
    }
}
