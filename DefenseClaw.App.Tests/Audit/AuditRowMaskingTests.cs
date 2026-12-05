using System.Diagnostics;
using System.Globalization;
using DefenseClaw.App.ViewModels;
using DefenseClaw.Core.Audit;

namespace DefenseClaw.App.Tests.Audit;

/// <summary>The Audit inspector masks credentials the way Logs does, in every value it shows or copies (synthetic values only).</summary>
public sealed class AuditRowMaskingTests
{
    private const string FakeSecret = "sk-test-FAKE0000000000000000";
    private const string Assigned = "api_key=" + FakeSecret;

    private static readonly DateTimeOffset Now = new(2026, 5, 1, 12, 0, 0, TimeSpan.Zero);

    private static AuditEvent Event(string? target = "", string? actor = "unit.actor", string? details = "plain details", string? runId = null, string? sessionId = null) => new()
    {
        Id = "mask-1",
        Timestamp = Now,
        RawTimestamp = Now.ToString("O", CultureInfo.InvariantCulture),
        Action = "scan",
        Target = target,
        Actor = actor,
        Details = details,
        Severity = "INFO",
        Bucket = "unit",
        Source = "system",
        RunId = runId,
        SessionId = sessionId,
    };

    private static string FieldValue(AuditRow row, string name) => row.Fields.Single(f => f.Name == name).Value;

    [Fact]
    public void A_placeholder_scan_that_cannot_finish_is_masked_whole_and_does_not_throw()
    {
        var hostile = string.Concat(Enumerable.Repeat("<redacted a=b=c ", 40)) + " " + Assigned;

        var stopwatch = Stopwatch.StartNew();
        var row = new AuditRow(Event(details: hostile));
        var details = row.Details;
        var copy = row.CopyLine;
        stopwatch.Stop();

        Assert.True(stopwatch.ElapsedMilliseconds < 1000, $"took {stopwatch.ElapsedMilliseconds} ms");
        Assert.DoesNotContain(FakeSecret, details, StringComparison.Ordinal);
        Assert.DoesNotContain(FakeSecret, copy, StringComparison.Ordinal);
        Assert.DoesNotContain(FakeSecret, FieldValue(row, "details"), StringComparison.Ordinal);
    }

    [Fact]
    public void A_credential_in_target_actor_and_a_field_is_masked_in_every_place_it_is_shown_or_copied()
    {
        var row = new AuditRow(Event(target: "/tmp/x?" + Assigned, actor: "tester " + Assigned, runId: "token=" + FakeSecret, sessionId: Assigned));

        Assert.DoesNotContain(FakeSecret, row.TargetText, StringComparison.Ordinal);
        Assert.Contains("[redacted]", row.TargetText, StringComparison.Ordinal);
        Assert.DoesNotContain(FakeSecret, row.Actor, StringComparison.Ordinal);
        Assert.DoesNotContain(FakeSecret, row.RunIdText, StringComparison.Ordinal);
        Assert.DoesNotContain(FakeSecret, row.SessionId, StringComparison.Ordinal);
        Assert.DoesNotContain(FakeSecret, row.CopyLine, StringComparison.Ordinal);
        Assert.Contains("[redacted]", row.CopyLine, StringComparison.Ordinal);

        foreach (var name in new[] { "target", "actor", "run_id", "session_id" })
        {
            var value = FieldValue(row, name);
            Assert.DoesNotContain(FakeSecret, value, StringComparison.Ordinal);
            Assert.Contains("[redacted]", value, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void The_raw_target_and_run_id_stay_available_for_the_same_target_and_same_run_searches()
    {
        var row = new AuditRow(Event(target: "/tmp/x?" + Assigned, runId: "run-77"));

        Assert.Equal("/tmp/x?" + Assigned, row.Target);
        Assert.Equal("run-77", row.RunId);
        Assert.Equal("run-77", row.RunIdText);
    }

    [Fact]
    public void A_runtime_placeholder_is_kept_as_it_is()
    {
        const string placeholder = "<redacted len=12 sha=abcd>";
        var row = new AuditRow(Event(target: placeholder, details: "value " + placeholder + " end"));

        Assert.Equal(placeholder, row.TargetText);
        Assert.Contains(placeholder, row.Details, StringComparison.Ordinal);
        Assert.Contains(placeholder, FieldValue(row, "target"), StringComparison.Ordinal);
        Assert.Contains(placeholder, row.CopyLine, StringComparison.Ordinal);
    }
}
