namespace DefenseClaw.App.Services.Wizards;

/// <summary>
/// The Setup "Hermes" card (<c>defenseclaw setup hermes</c>) on Windows. 1.0.12 adds <c>--profile NAME[=MODE]</c> (Preview, Linux and macOS only;
/// cli/defenseclaw/commands/cmd_setup.py:12877-12900@1.0.12), and the CLI refuses any selected profile on Windows ("Hermes named profiles are not supported on
/// Windows yet", cli/defenseclaw/connector_paths.py:1601-1605@1.0.12). Like every other flag the CLI refuses here, it is not rendered
/// (<see cref="WizardWindowsPolicy"/>); <c>--no-profiles</c>, the CLI's own advice on Windows, stays. Older runtimes have no such flag, so there is nothing to gate.
/// </summary>
public static class HermesSetupWindowsPolicy
{
    /// <summary>The card's target, the word after <c>setup</c>.</summary>
    public const string Target = "hermes";

    /// <summary>The flag the card leaves out.</summary>
    public const string ProfileFlag = "--profile";

    /// <summary>True for the one field this policy removes: <c>--profile</c> on the Hermes card.</summary>
    public static bool Suppresses(string target, string flag) =>
        string.Equals(target, Target, StringComparison.Ordinal) && string.Equals(flag, ProfileFlag, StringComparison.Ordinal);
}
