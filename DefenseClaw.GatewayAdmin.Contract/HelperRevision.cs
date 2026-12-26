namespace DefenseClaw.GatewayAdmin.Contract;

/// <summary>
/// Which helper this is, as a number that only grows. The helper writes it into its admin-only record when it installs itself, and the app compares it
/// with its own to tell that the helper in Program Files is older than the one it ships (CUST-542).
/// <para>
/// Not the file's hash: every build has another one, so it cannot say which of two helpers is newer and would ask for a new Windows prompt after every
/// app update. Not the version either: builds that are not releases all carry the same one.
/// </para>
/// </summary>
public static class HelperRevision
{
    /// <summary>
    /// Raise it by one with every change of the helper that installed copies should get: its own code, the contract it shares with the app, or a .NET
    /// runtime fix that is compiled into it. A test (<c>HelperRevisionTests</c>) fails when the sources change and this was not looked at.
    /// </summary>
    public const int Current = 1;

    /// <summary>What a record without a revision counts as: every helper from before there was one.</summary>
    public const int BeforeRevisions = 0;
}
