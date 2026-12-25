using DefenseClaw.App.Services;
using DefenseClaw.App.Tests.TestSupport;
using DefenseClaw.App.ViewModels;
using DefenseClaw.Core.Audit;
using Microsoft.Data.Sqlite;

namespace DefenseClaw.App.Tests.Alerts;

/// <summary>An Emergency Stop's audit rows in Alerts (runtime 1.0.14, CUST-540), from synthetic rows.</summary>
[Collection(UiCollection.Name)]
public sealed class EmergencyStopAlertTests : IDisposable
{
    private static readonly DateTimeOffset Base = DateTimeOffset.UtcNow.AddHours(-1);

    private readonly TempDirectory _temp = new();
    private AppServices? _services;
    private AlertQueueDatabase? _database;

    public void Dispose()
    {
        _services?.Dispose();
        SqlitePools.Release(_temp.Path);
        _temp.Dispose();
    }

    private async Task<AlertQueueDatabase> CreateAsync(string version)
    {
        _services = TestServices.Create(_temp, runtimeProbeRunner: FirstRun.FirstRunFailModeTests.Versioned(version));
        _ = await _services.Runtime.RefreshAsync();
        return _database = new AlertQueueDatabase(_services.Paths.AuditDatabasePath);
    }

    private void Add(string id, int minutes, string action, string severity = "HIGH", string bucket = "compliance.activity")
    {
        using var connection = new SqliteConnection($"Data Source={_database!.Path};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO audit_events (id, timestamp, action, target, actor, details, severity, bucket)
            VALUES ($id, $ts, $action, 'es-one', 'defenseclaw', 'reason=drill', $severity, $bucket)
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$ts", AlertQueueDatabase.Format(Base.AddMinutes(minutes)));
        command.Parameters.AddWithValue("$action", action);
        command.Parameters.AddWithValue("$severity", severity);
        command.Parameters.AddWithValue("$bucket", bucket);
        _ = command.ExecuteNonQuery();
    }

    private AlertQueueReader Reader(bool on) => new(_database!.Path, excludeDetectionOnly: () => true, includeEmergencyStops: () => on);

    [Fact]
    public async Task A_started_stop_is_in_the_queue_once_and_a_release_does_not_count()
    {
        var database = await CreateAsync("1.0.14");
        Add("start", 2, "emergency-stop-engage");
        Add("end", 3, "emergency-stop-release", severity: "INFO");
        Add("other", 4, "config-update");
        Add("finding", 1, "emergency-stop-enforced", bucket: "security.finding");
        database.AddFinding("f1", Base, "MEDIUM");

        var off = await Reader(on: false).ReadAsync();
        Assert.DoesNotContain("start", off.Counts.Newest.Select(static i => i.Id));

        var on = await Reader(on: true).ReadAsync();
        Assert.Equal("start", on.Counts.Newest[0].Id);
        Assert.Equal(off.Counts.Total + 1, on.Counts.Total);
        Assert.Equal(on.Counts.Newest.Count, on.Counts.Newest.Select(static i => i.Id).Distinct().Count());
    }

    [Fact]
    public async Task The_arm_uses_the_action_index_and_the_plan_is_unchanged_without_it()
    {
        _ = await CreateAsync("1.0.14");

        Assert.DoesNotContain(await Reader(on: false).ExplainAsync(), static l => l.Contains("idx_audit_action", StringComparison.Ordinal));
        Assert.Contains(await Reader(on: true).ExplainAsync(), static l => l.Contains("idx_audit_action", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("1.0.13", 0)]
    [InlineData("1.0.14", 1)]
    public async Task The_apps_own_queue_asks_for_them_from_1_0_14_on(string version, int expected)
    {
        _ = await CreateAsync(version);
        Add("start", 1, "emergency-stop-engage");

        var read = await _services!.AlertQueue.ReadAsync();

        Assert.Equal(expected, read.Counts.Total);
    }

    [Theory]
    [InlineData("emergency-stop-engage", "Emergency Stop started")]
    [InlineData("emergency-stop-release", "Emergency Stop released")]
    [InlineData("config-update", "reason=drill")]
    public void The_row_says_what_happened_and_keeps_its_details(string action, string headline)
    {
        var row = new RuntimeAlertRow("a1", Base, "HIGH", AuditSeverity.High, action, "es-one", "defenseclaw", null, "reason=drill", Array.Empty<RuntimeAlertFact>());

        var item = AlertItem.FromRuntime(row);

        Assert.Equal(headline, item.Headline);
        Assert.Equal("reason=drill", item.Details);
    }
}
