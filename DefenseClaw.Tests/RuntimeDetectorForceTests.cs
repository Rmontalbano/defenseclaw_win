using DefenseClaw.Core.Runtime;

namespace DefenseClaw.Tests;

/// <summary>
/// <see cref="RuntimeDetector.RefreshAsync"/> (CUST-507): a forced refresh that finds a round in flight is not answered by that round, and a
/// <see cref="RuntimeDetector.Changed"/> handler that throws does not fail the round. Probes are held with a gate; output is synthetic.
/// </summary>
public sealed class RuntimeDetectorForceTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    private sealed class GatedRuntime
    {
        private int _calls;

        public ManualResetEventSlim Entered { get; } = new();

        public ManualResetEventSlim Release { get; } = new();

        public int Calls => Volatile.Read(ref _calls);

        public async Task<RuntimeProbeOutput> Run(IReadOnlyList<string> arguments, CancellationToken token)
        {
            _ = Interlocked.Increment(ref _calls);
            Entered.Set();
            await Task.Run(() => Release.Wait(Bound), token).ConfigureAwait(false);
            return RuntimeProbeOutput.Fail("exit 2");
        }
    }

    private static RuntimeDetector Detector(RuntimeProbeRunner runner, Func<string?>? fingerprint = null) =>
        new(runner, fingerprint ?? (() => "fp1"), "defenseclaw.exe")
        {
            ProbeTimeout = TimeSpan.FromSeconds(60),
            TotalTimeout = TimeSpan.FromSeconds(120),
            UnknownRetryAfter = TimeSpan.FromHours(1),
        };

    [Fact]
    public async Task A_forced_refresh_during_a_round_runs_its_own_round_after_it()
    {
        var runtime = new GatedRuntime();
        using var fingerprintEntered = new ManualResetEventSlim();
        using var fingerprintGate = new ManualResetEventSlim(initialState: true);
        var detector = Detector(runtime.Run, () =>
        {
            fingerprintEntered.Set();
            _ = fingerprintGate.Wait(Bound);
            return "fp1";
        });

        // The first round answers "unknown" for this fingerprint, reusable for an hour.
        runtime.Release.Set();
        _ = await detector.RefreshAsync();
        var firstRound = runtime.Calls;
        Assert.True(firstRound > 0);

        // A plain refresh now reuses it; a forced one that arrives while that plain round is in flight (held in its fingerprint read) must
        // still probe.
        fingerprintGate.Reset();
        fingerprintEntered.Reset();
        var plain = detector.RefreshAsync();
        Assert.True(fingerprintEntered.Wait(Bound));
        var forced = detector.RefreshAsync(force: true);
        fingerprintGate.Set();
        _ = await plain;
        _ = await forced;

        Assert.Equal(firstRound * 2, runtime.Calls);
    }

    [Fact]
    public async Task A_throwing_changed_handler_does_not_fail_the_round()
    {
        var runtime = new GatedRuntime();
        runtime.Release.Set();
        var detector = Detector(runtime.Run);
        detector.Changed += (_, _) => throw new InvalidOperationException("a bug in a subscriber");

        var snapshot = await detector.RefreshAsync();

        Assert.Same(snapshot, detector.Current);
        Assert.False(snapshot.IsKnown);
    }
}
