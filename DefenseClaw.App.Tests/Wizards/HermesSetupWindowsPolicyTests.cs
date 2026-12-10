using DefenseClaw.App.Services.Wizards;
using DefenseClaw.App.Tests.TestSupport;

namespace DefenseClaw.App.Tests.Wizards;

/// <summary>
/// The Setup "Hermes" card on Windows (CUST-506): 1.0.12's <c>setup hermes --profile</c> is refused on Windows (connector_paths.py:1601-1605@1.0.12), so the
/// card does not render it and keeps <c>--no-profiles</c>. Another card's <c>--profile</c> and a 1.0.11 Hermes card are unchanged. Synthetic help screens.
/// </summary>
public sealed class HermesSetupWindowsPolicyTests
{
    private static readonly string Hermes1012Help = LineEndings.Normalize("""
        Usage: defenseclaw setup hermes [OPTIONS]

          Configure the Hermes connector.

        Options:
          --mode [observe|action]  Guardrail mode for this connector.
          --profile NAME[=MODE]    Preview. Also guard the Hermes named profile NAME
                                   (repeat for each; replaces the saved selection).
                                   Linux and macOS.
          --no-profiles            Guard only the default Hermes profile (clears
                                   connectors.hermes.profiles).
          --help                   Show this message and exit.
        """);

    private static readonly string Hermes1011Help = LineEndings.Normalize("""
        Usage: defenseclaw setup hermes [OPTIONS]

          Configure the Hermes connector.

        Options:
          --mode [observe|action]  Guardrail mode for this connector.
          --help                   Show this message and exit.
        """);

    private static readonly string OtherHelp = LineEndings.Normalize("""
        Usage: defenseclaw setup widget [OPTIONS]

          Configure widgets.

        Options:
          --profile TEXT  Widget profile.
          --help          Show this message and exit.
        """);

    private static string[] Flags(string target, string help, bool filtered = true)
    {
        var (steps, _) = WizardStepFactory.Build(target, SetupHelpParser.Parse(help));
        var shown = filtered ? WizardWindowsPolicy.Filter(target, steps) : steps;
        return shown.SelectMany(s => s.Fields).Select(f => f.Flag ?? string.Empty).Where(f => f.Length > 0).ToArray();
    }

    [Fact]
    public void The_hermes_card_on_1_0_12_has_no_profile_field_and_keeps_no_profiles()
    {
        Assert.Contains("--profile", Flags("hermes", Hermes1012Help, filtered: false));

        var flags = Flags("hermes", Hermes1012Help);

        Assert.DoesNotContain("--profile", flags);
        Assert.Contains("--no-profiles", flags);
        Assert.Contains("--mode", flags);
    }

    [Fact]
    public void The_hermes_card_on_1_0_11_is_unchanged()
    {
        Assert.Equal(Flags("hermes", Hermes1011Help, filtered: false), Flags("hermes", Hermes1011Help));
    }

    [Fact]
    public void Another_cards_profile_flag_is_kept()
    {
        Assert.Contains("--profile", Flags("widget", OtherHelp));
        Assert.False(HermesSetupWindowsPolicy.Suppresses("widget", "--profile"));
        Assert.False(HermesSetupWindowsPolicy.Suppresses("hermes", "--no-profiles"));
        Assert.True(HermesSetupWindowsPolicy.Suppresses("hermes", "--profile"));
    }
}
