using System.IO;
using System.Text.Json;
using DefenseClaw.App.Tests.TestSupport;
using DefenseClaw.App.ViewModels;
using DefenseClaw.Core.Gateway;

namespace DefenseClaw.App.Tests.Overview;

/// <summary>
/// What a closed Overview section's badge counts (CUST-474 review): every failed and warned doctor check as the tiles count them, not the capped
/// list, and a read that failed inside the section (status --json, the effective policy, the agents file, the audit counts). Explanatory notes are
/// not counted. Synthetic files only.
/// </summary>
[Collection(UiCollection.Name)]
public sealed class OverviewSectionBadgeCountTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly DefenseClaw.App.Services.AppServices _services;

    public OverviewSectionBadgeCountTests() => _services = TestServices.Create(_temp);

    public void Dispose()
    {
        _services.Dispose();
        _temp.Dispose();
    }

    private static EffectivePolicyRead Policy(string json)
    {
        using var document = JsonDocument.Parse(json);
        return EffectivePolicyReader.Parse(document.RootElement.Clone());
    }

    [Fact]
    public async Task The_health_badge_counts_every_failed_and_warned_check_not_the_eight_listed()
    {
        var checks = Enumerable.Range(1, 10).Select(i => $"{{\"status\":\"fail\",\"label\":\"F{i}\",\"detail\":\"d\"}}")
            .Concat(Enumerable.Range(1, 3).Select(i => $"{{\"status\":\"warn\",\"label\":\"W{i}\",\"detail\":\"d\"}}"));
        var captured = DateTimeOffset.UtcNow.AddMinutes(-1).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture);
        _ = _temp.WriteFile("doctor_cache.json", $"{{\"passed\":2,\"failed\":10,\"warned\":3,\"skipped\":0,\"captured_at\":\"{captured}\",\"checks\":[{string.Join(",", checks)}]}}");

        var vm = new OverviewPanelViewModel(_services);
        await vm.ReloadDoctorCacheAsync(CancellationToken.None);

        Assert.Equal(8, vm.DoctorChecks.Count);
        Assert.False(vm.DoctorIsStale);
        Assert.Equal(13, vm.HealthSection.WarningCount);
    }

    [Fact]
    public async Task A_failed_status_read_counts_on_the_configuration_header_and_a_good_one_clears_it()
    {
        var vm = new OverviewPanelViewModel(_services);
        vm.Apply(OverviewScene.Snapshot());
        vm.ApplyStatus(DefenseClawStatusReader.Parse(OverviewScene.StatusJson));
        var before = vm.ConfigurationSection.WarningCount; // the fixture's drifted fail mode rows

        // The next read fails (no CLI here): the rows of the earlier read stay, and the failure is one more warning.
        await vm.RefreshStatusAsync(force: true, CancellationToken.None);
        Assert.Contains("was not found", vm.ConfigurationSourceNote, StringComparison.Ordinal);
        Assert.Equal(before + 1, vm.ConfigurationSection.WarningCount);

        vm.ApplyStatus(DefenseClawStatusReader.Parse(OverviewScene.StatusJson));
        Assert.Equal(before, vm.ConfigurationSection.WarningCount);
    }

    [Fact]
    public void An_effective_policy_error_counts_and_the_gateways_own_policy_warnings_do_not()
    {
        var vm = new OverviewPanelViewModel(_services);
        var before = vm.ConfigurationSection.WarningCount;

        vm.ApplyEffectivePolicy(Policy("{\"profiles_configured\":true,\"profile\":\"strict\",\"refused\":true,\"refused_reason\":\"synthetic\",\"refused_paths\":[\"hook\"],\"effective\":{\"mode\":\"action\"}}"), "codex");
        Assert.Equal(EffectivePolicyCardState.Error, vm.EffectivePolicyState);
        Assert.Equal(before + 1, vm.ConfigurationSection.WarningCount);

        vm.ApplyEffectivePolicy(Policy("{\"profiles_configured\":false,\"warnings\":[\"a synthetic note\"],\"effective\":{\"mode\":\"observe\",\"block_at\":\"CRITICAL\"}}"), "codex");
        Assert.NotEmpty(vm.EffectivePolicyNote);
        Assert.Equal(before + vm.EffectivePolicyRows.Count(r => r.ToneKey is "Warn" or "Bad" or "High" or "Critical" or "Error"), vm.ConfigurationSection.WarningCount);
    }

    [Fact]
    public async Task An_unreadable_agents_file_counts_on_the_health_header_and_no_usage_yet_does_not()
    {
        var vm = new OverviewPanelViewModel(_services);
        var before = vm.HealthSection.WarningCount;

        await vm.RefreshAgentsAsync(CancellationToken.None);
        Assert.Equal(before, vm.HealthSection.WarningCount);

        var path = _services.Paths.AiDiscoveryStatePath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "{ not json");
        await vm.RefreshAgentsAsync(CancellationToken.None);

        Assert.Contains("could not be read", vm.AgentsNote, StringComparison.Ordinal);
        Assert.Equal(before + 1, vm.HealthSection.WarningCount);
    }

    [Fact]
    public void Unavailable_audit_counts_count_on_the_activity_header()
    {
        var vm = new OverviewPanelViewModel(_services);
        Assert.Equal(0, vm.ActivitySection.WarningCount);

        vm.AuditSummary = OverviewPanelViewModel.AuditCountsUnavailable;
        Assert.Equal(1, vm.ActivitySection.WarningCount);

        vm.AuditSummary = "0 audit events in the last 24 hours";
        Assert.Equal(0, vm.ActivitySection.WarningCount);
    }
}
