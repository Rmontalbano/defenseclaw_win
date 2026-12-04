using DefenseClaw.App.Tests.TestSupport;
using DefenseClaw.App.ViewModels;

namespace DefenseClaw.App.Tests.Overview;

/// <summary>
/// The doctor's <c>remediation</c> text as the Overview doctor card shows it: copy-only "Next step" text under a warning or failing row, bounded, one line,
/// never for a passing check, and nothing new when the cache has none or doctor was never run. Synthetic cache values.
/// </summary>
public sealed class DoctorRemediationTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly DefenseClaw.App.Services.AppServices _services;

    public DoctorRemediationTests()
    {
        _services = TestServices.Create(_temp);
    }

    public void Dispose()
    {
        _services.Dispose();
        _temp.Dispose();
    }

    private static string Cache(string checks) =>
        "{\"passed\": 1, \"failed\": 1, \"warned\": 1, \"skipped\": 0, \"captured_at\": \"" +
        DateTimeOffset.UtcNow.AddMinutes(-2).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture) +
        "\", \"checks\": " + checks + "}";

    private async Task<OverviewPanelViewModel> LoadAsync(string? json)
    {
        if (json is not null)
        {
            _ = _temp.WriteFile("doctor_cache.json", json);
        }

        var vm = new OverviewPanelViewModel(_services);
        await vm.ReloadDoctorCacheAsync(CancellationToken.None);
        return vm;
    }

    [Fact]
    public async Task A_warn_row_with_a_remediation_shows_it_as_a_next_step()
    {
        var vm = await LoadAsync(Cache("""
            [{"status": "warn", "label": "Codex daemon", "detail": "not running", "remediation": "run 'codex app-server daemon restart'"}]
            """));

        var row = Assert.Single(vm.DoctorChecks);
        Assert.True(row.HasRemediation);
        Assert.Equal("Next step: run 'codex app-server daemon restart'", row.RemediationText);
        Assert.Equal("WARN: Codex daemon. not running", row.ToString());
    }

    [Fact]
    public void A_fail_row_has_one_and_a_pass_or_skip_row_shows_nothing()
    {
        var snapshot = DoctorCacheReader.Parse("""
            {"checks": [
              {"status": "fail", "label": "a", "remediation": "do a"},
              {"status": "pass", "label": "b", "remediation": "do b"},
              {"status": "skip", "label": "c", "remediation": "do c"}
            ]}
            """);

        Assert.Equal(new[] { true, false, false }, snapshot.Checks.Select(c => c.HasRemediation).ToArray());
        Assert.Equal("do b", snapshot.Checks[1].Remediation);
    }

    [Fact]
    public void A_long_remediation_with_line_breaks_is_one_line_of_at_most_243_characters()
    {
        var long600 = string.Join("\r\n", Enumerable.Range(0, 60).Select(i => "step" + i.ToString(System.Globalization.CultureInfo.InvariantCulture) + "\tx"));
        var json = "{\"checks\": [{\"status\": \"warn\", \"label\": \"a\", \"remediation\": " + System.Text.Json.JsonSerializer.Serialize(long600) + "}]}";

        var text = DoctorCacheReader.Parse(json).Checks.Single().Remediation;

        Assert.True(long600.Length >= 600 - 100);
        Assert.InRange(text.Length, 1, 243);
        Assert.EndsWith("...", text, StringComparison.Ordinal);
        Assert.DoesNotContain('\n', text);
        Assert.DoesNotContain('\r', text);
        Assert.DoesNotContain('\t', text);
        Assert.StartsWith("step0 x step1 x", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Invisible_characters_are_written_out_and_the_text_is_trimmed()
    {
        var snapshot = DoctorCacheReader.Parse("{\"checks\": [{\"status\": \"warn\", \"label\": \"a\", \"remediation\": \"  \\u202erun it\\n \"}]}");

        var text = snapshot.Checks.Single().Remediation;
        Assert.DoesNotContain('‮', text);
        Assert.EndsWith("run it", text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_cache_without_remediation_gives_the_rows_it_gave_before()
    {
        var snapshot = DoctorCacheReader.Parse("""{"checks": [{"status": "warn", "label": "Scanner", "detail": "d"}]}""");

        var row = Assert.Single(snapshot.Checks);
        Assert.Equal(new DoctorCheckRow { Label = "Scanner", Detail = "d", Status = "warn" }, row);
        Assert.False(row.HasRemediation);
        Assert.Equal(string.Empty, row.Remediation);
    }

    [Theory]
    [InlineData("42")]
    [InlineData("null")]
    [InlineData("true")]
    [InlineData("[\"run it\"]")]
    [InlineData("{\"a\": 1}")]
    [InlineData("\"\"")]
    [InlineData("\"   \"")]
    public void A_remediation_that_is_not_a_string_or_is_blank_is_ignored(string value)
    {
        var snapshot = DoctorCacheReader.Parse("{\"checks\": [{\"status\": \"fail\", \"label\": \"a\", \"remediation\": " + value + "}]}");

        var row = Assert.Single(snapshot.Checks);
        Assert.Equal(string.Empty, row.Remediation);
        Assert.False(row.HasRemediation);
    }

    [Fact]
    public async Task With_no_doctor_cache_the_card_has_no_rows_and_no_next_step()
    {
        var vm = await LoadAsync(null);

        Assert.True(vm.DoctorIsEmpty);
        Assert.False(vm.DoctorHasProblems);
        Assert.Empty(vm.DoctorChecks);
        Assert.DoesNotContain(vm.DoctorChecks, c => c.HasRemediation);
    }
}
