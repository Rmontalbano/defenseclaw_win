using DefenseClaw.App.Tests.TestSupport;
using DefenseClaw.App.ViewModels;
using DefenseClaw.Core.Audit;

namespace DefenseClaw.App.Tests.Alerts;

/// <summary>
/// An Alerts row built from an audit finding (CUST-464). On runtime 1.0.4 and later a <c>scan-finding</c> row is native (upstream
/// <c>internal/audit/scan_v8.go</c>, event <c>finding.observed</c>): its attributes are in <c>payload_json</c> and <c>structured_json</c> is NULL, so the row
/// had no rule, title, scanner or evidence. The runtime's read rule now gives them from <c>payload_json</c>; a row with its own <c>structured_json</c>
/// (1.0.0-1.0.3, and every <c>legacy.audit.*</c> row) reads exactly as before.
/// </summary>
public sealed class NativeFindingAlertsTests
{
    private const string Attributes =
        """{"defenseclaw.finding.rule_id":"R-SYN-1","defenseclaw.finding.title":"Synthetic finding","defenseclaw.finding.target_ref":"skill:demo","defenseclaw.guardrail.evidence_summary":"matched a synthetic pattern","defenseclaw.scan.scanner":"skill-scanner"}""";

    private static readonly DateTimeOffset Base = DateTimeOffset.UtcNow.AddHours(-1);

    private static AuditEvent Finding(string eventName, string? structured, string? payload) => new()
    {
        Id = "f-1",
        Timestamp = Base,
        RawTimestamp = AlertQueueDatabase.Format(Base),
        Action = "scan-finding",
        Target = "skill:demo",
        Actor = "defenseclaw",
        Details = "scanner=skill-scanner rule_id=R-SYN-1 category=synthetic",
        Severity = "HIGH",
        Bucket = "security.finding",
        EventName = eventName,
        StructuredJsonRaw = structured,
        PayloadJsonRaw = payload,
    };

    [Fact]
    public void A_native_finding_reads_its_attributes_from_payload_json()
    {
        var item = AlertItem.FromAudit(Finding("finding.observed", structured: null, payload: Attributes));

        Assert.Equal("R-SYN-1", item.RuleId);
        Assert.Equal("Synthetic finding", item.Headline);
        Assert.Equal("skill-scanner", item.Scanner);
        Assert.Equal("matched a synthetic pattern", item.Evidence);
        Assert.Contains("R-SYN-1", item.StructuredText, StringComparison.Ordinal);
        Assert.NotEmpty(item.Fields);
    }

    [Fact]
    public void A_finding_with_its_own_structured_json_is_unchanged_by_the_payload()
    {
        var old = AlertItem.FromAudit(Finding("finding.observed", structured: Attributes, payload: null));
        var both = AlertItem.FromAudit(Finding("finding.observed", structured: Attributes, payload: Attributes.Replace("R-SYN-1", "R-OTHER", StringComparison.Ordinal)));

        Assert.Equal("R-SYN-1", old.RuleId);
        Assert.Equal("R-SYN-1", both.RuleId);
        Assert.Equal(old.StructuredText, both.StructuredText);
    }

    [Fact]
    public void A_legacy_audit_row_and_a_row_read_without_the_payload_read_as_before()
    {
        var compat = AlertItem.FromAudit(Finding("legacy.audit.scan.finding", structured: null, payload: Attributes));
        var unread = AlertItem.FromAudit(Finding("finding.observed", structured: null, payload: null));

        foreach (var item in new[] { compat, unread })
        {
            Assert.Equal(string.Empty, item.RuleId);
            Assert.Equal("scanner=skill-scanner rule_id=R-SYN-1 category=synthetic", item.Headline);
            Assert.Equal("{}", item.StructuredText);
        }
    }

    private const string Leaky =
        """{"defenseclaw.finding.title":"Found password=hunter2-synthetic in a file","defenseclaw.finding.target_ref":"https://user:pa55-synthetic@example.test/x","defenseclaw.guardrail.evidence_summary":"token=abc-synthetic-1 near <redacted len=12 sha=ab12cd34>","defenseclaw.scan.scanner":"skill-scanner"}""";

    [Theory]
    [InlineData("payload")]
    [InlineData("structured")]
    public void Runtime_text_from_either_column_is_shown_masked_with_runtime_placeholders_kept(string column)
    {
        var item = AlertItem.FromAudit(column == "payload"
            ? Finding("finding.observed", structured: null, payload: Leaky)
            : Finding("finding.observed", structured: Leaky, payload: null));

        foreach (var shown in new[] { item.Headline, item.TargetRef, item.Evidence, item.StructuredText }.Concat(item.Fields.Select(f => f.Value)))
        {
            Assert.DoesNotContain("hunter2-synthetic", shown, StringComparison.Ordinal);
            Assert.DoesNotContain("pa55-synthetic", shown, StringComparison.Ordinal);
            Assert.DoesNotContain("abc-synthetic-1", shown, StringComparison.Ordinal);
        }

        Assert.Contains("[redacted]", item.Headline, StringComparison.Ordinal);
        Assert.Contains("<redacted len=12 sha=ab12cd34>", item.Evidence, StringComparison.Ordinal);
        Assert.Equal("skill-scanner", item.Scanner);
    }

    [Fact]
    public void An_oversized_payload_json_says_why_the_attributes_are_missing()
    {
        var row = Finding("finding.observed", structured: null, payload: null);
        var over = new AuditEvent
        {
            Id = row.Id,
            Timestamp = row.Timestamp,
            RawTimestamp = row.RawTimestamp,
            Action = row.Action,
            Details = row.Details,
            Severity = row.Severity,
            EventName = row.EventName,
            Oversized = new[] { new OversizedValue("payload_json", 900_000, AuditReader.PayloadJsonLimitBytes) },
        };

        var item = AlertItem.FromAudit(over);

        Assert.StartsWith("payload_json is", item.StructuredText, StringComparison.Ordinal);
        Assert.Contains("Too large to display", item.OversizedNotice, StringComparison.Ordinal);
    }
}
