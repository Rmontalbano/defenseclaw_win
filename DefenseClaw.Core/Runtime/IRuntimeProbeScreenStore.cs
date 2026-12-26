namespace DefenseClaw.Core.Runtime;

/// <summary>
/// Keeps the screens of one complete probe round between runs of the app, for <see cref="RuntimeDetector"/>. Optional: without one, or with one
/// that has nothing to give, every process probes from zero.
/// <para>
/// <b>Any doubt is a miss.</b> A store answers only for the exact runtime it was filled from, and returns null for anything it cannot vouch for.
/// The detector calls it from the pool, one call at a time, and treats a call that throws as a miss too.
/// </para>
/// </summary>
public interface IRuntimeProbeScreenStore
{
    /// <summary>
    /// The round saved for this runtime, or null. The runtime is the CLI file (<paramref name="fingerprint"/>, see
    /// <see cref="RuntimeFingerprint.ForFile"/>) together with everything it printed for <c>--version-json</c> just now.
    /// </summary>
    RuntimeProbeScreens? TryLoad(string fingerprint, string versionJson);

    /// <summary>Replaces whatever is kept with this complete round.</summary>
    void Save(string fingerprint, RuntimeProbeScreens screens);

    /// <summary>Forgets whatever is kept.</summary>
    void Clear();
}
