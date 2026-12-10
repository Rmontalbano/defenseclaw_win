using System.Globalization;
using System.Diagnostics;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.Input;
using DefenseClaw.App.Services;
using DefenseClaw.App.Services.Wizards;
using DefenseClaw.Core.Cli;

namespace DefenseClaw.App.ViewModels;

/// <summary>
/// One command inside a reviewed action. <see cref="MinimumTier"/> is a floor, not a replacement for
/// <see cref="CommandTiers.Classify"/>: the review uses whichever of the two is stricter, so a source id
/// that happens to spell a read-only verb (<c>registry sync list</c>) cannot downgrade the review.
/// <see cref="Executable"/> is what <see cref="Argv"/> is handed to: <c>defenseclaw</c> unless the step is a gateway action
/// (<c>defenseclaw-gateway restart</c>, from the Overview's Quick Actions).
/// <see cref="Verify"/> is for a command whose exit code is not its result (<c>init --json-summary</c> exits 0 with a failed report): it
/// reads what the run printed and returns null when it is satisfied, or the reason the step must count as failed, which stops the steps
/// after it. <see cref="RetainFullOutput"/> keeps the whole transcript for a step whose output <see cref="Verify"/> parses.
/// <see cref="OutputFilter"/> is applied to every line the command prints before it is stored (<see cref="CliRunOptions.OutputLineFilter"/>):
/// for a command that prints an address whole, such as a webhook test, so Activity and the review's result never hold it.
/// <see cref="Run"/> starts a step a plain argv cannot: a command whose secret is typed at its hidden prompt (<c>keys set</c>, CUST-221), which the owner
/// of the value runs through <see cref="SecretPtyRunner"/>. It is still a <see cref="CliRunner"/> run and returns its invocation; the review gates, shows
/// and reports it as it does any other (the argv is what the review shows, and it never carries the value).
/// </summary>
public sealed record DiscoverStep(
    IReadOnlyList<string> Argv,
    string Purpose,
    CommandTier MinimumTier = CommandTier.StateChanging,
    TimeSpan? Timeout = null,
    string Executable = CommandReview.DefaultExecutable,
    Func<CliInvocation, string?>? Verify = null,
    bool RetainFullOutput = false,
    Func<string, string>? OutputFilter = null,
    Func<Task<CliInvocation>>? Run = null);

/// <summary>
/// What a reviewed action did, handed to the panel so it can re-read its state. <paramref name="Steps"/> says, for each step of the review in
/// order, whether it succeeded, failed or did not run (<see cref="PlanReport"/> turns it into the sentence); <paramref name="Invocations"/>
/// holds one entry for each step that started.
/// </summary>
public sealed record DiscoverReviewResult(bool Succeeded, IReadOnlyList<CliInvocation> Invocations, IReadOnlyList<DiscoverStepOutcome>? Steps = null)
{
    /// <summary>The outcome of every step, in order; empty only for a result that was built without them.</summary>
    public IReadOnlyList<DiscoverStepOutcome> Outcomes => Steps ?? Array.Empty<DiscoverStepOutcome>();
}

/// <summary>
/// Helpers shared by the Discover panels for talking to the CLI.
/// </summary>
internal static class DiscoverCli
{
    /// <summary>
    /// Runs <paramref name="argv"/> without a confirmation, but only if
    /// <see cref="CommandTiers.Classify"/> calls it read-only. Anything else must go through a
    /// <see cref="DiscoverActionReview"/>.
    /// </summary>
    public static Task<CliInvocation> RunReadOnlyAsync(
        AppServices services,
        IReadOnlyList<string> argv,
        CancellationToken cancellationToken,
        CliRunOptions? options = null)
    {
        if (CommandTiers.Classify(argv) != CommandTier.ReadOnly)
        {
            throw new InvalidOperationException(
                $"'{CommandLine(argv)}' is not a read-only command, so it has to be confirmed first.");
        }

        // Read-only calls here are all --json reads the panels parse, so keep their full output. A panel starts them on its own: background.
        // A caller may bound the run more tightly (options with its own Timeout, built on BackgroundRead).
        return services.Cli.RunAsync(argv, cancellationToken: cancellationToken, options: options ?? CliRunOptions.BackgroundRead);
    }

    public static string Stdout(CliInvocation invocation) =>
        string.Join(
            Environment.NewLine,
            invocation.OutputLines.Where(l => l.Stream == CliStream.StandardOutput).Select(l => l.Text));

    public static string Stderr(CliInvocation invocation) =>
        string.Join(
            Environment.NewLine,
            invocation.OutputLines.Where(l => l.Stream == CliStream.StandardError).Select(l => l.Text));

    public static string CommandLine(IEnumerable<string> argv) =>
        CommandReview.CommandLine(CommandReview.DefaultExecutable, argv);

    /// <summary>
    /// Records in Activity that <paramref name="argv"/> was confirmed and then refused (<see cref="CliRunner.RecordRefusal"/>): the one place a
    /// refusal at the moment of running is written down, for the Govern panels and every <see cref="DiscoverActionReview"/>. An argv that
    /// cannot be recorded because it holds a known secret is not recorded (the refusal is still shown by the caller); returns the entry, or null.
    /// </summary>
    public static CliInvocation? RecordRefusal(AppServices services, string executable, IReadOnlyList<string> argv, string reason)
    {
        ArgumentNullException.ThrowIfNull(services);

        try
        {
            return services.Cli.RecordRefusal(executable, argv, reason);
        }
        catch (SecretInArgumentException)
        {
            return null;
        }
    }

    /// <summary>Display quoting only (the runner passes an argument list, no shell is involved).</summary>
    public static string Quote(string argument) => CommandReview.Quote(argument);

    /// <summary>The first JSON value in <paramref name="text"/>, skipping any banner line the CLI printed before it.</summary>
    public static string TrimToJson(string text)
    {
        var start = text.IndexOfAny(new[] { '{', '[' });
        return start > 0 ? text[start..] : text;
    }
}

/// <summary>
/// The confirm-and-run overlay every mutating action on the Discover panels goes through. It builds a
/// <see cref="CommandReview"/> for the shared <c>CommandReviewControl</c> — the exact argv of each step
/// (selectable, copyable), the strictest tier of them from <see cref="CommandTiers"/> (a Destructive step gets a
/// red badge and a danger-styled confirm button), whether it restarts the gateway — and then
/// runs the steps in order: a step only runs if every step before it exited 0 (catalog section 4 item
/// 8f). Every run goes through <see cref="CliRunner"/>, so it lands in the Activity panel with its full
/// output; the result shown here is a short tail of that.
/// </summary>
public sealed partial class DiscoverActionReview : ObservableObject
{
    private const int MaxOutputLinesPerStep = 30;
    // 600, not 300 (CUST-425): DefenseClaw 1.0.6's OpenCode V1 refusal is one ~360-character line whose second half is the install
    // guidance (the --prefix command and the re-run command); cut at 300 it lost exactly that. The Activity panel keeps every character regardless.
    private const int MaxLineChars = 600;

    private readonly AppServices _services;
    private readonly List<DiscoverStep> _plan = new();
    private Func<DiscoverReviewResult, Task>? _onFinished;
    private Action? _onCancelled;

    /// <summary>Where the review is (CUST-507). The one source of <see cref="IsOpen"/>, <see cref="IsRunning"/> and <see cref="IsFinished"/>; see <see cref="MoveTo"/>.</summary>
    private enum ReviewState
    {
        Closed,
        Confirming,
        Running,

        /// <summary>The steps ran (all, or up to the first that failed).</summary>
        Finished,

        /// <summary>Confirmed, then refused before anything ran.</summary>
        Refused,
    }

    private ReviewState _state = ReviewState.Closed;

    // Live output of the step that is running (CUST-382). The runner records the invocation as the step starts; a dispatcher timer pulls the new
    // lines from it (as the wizards do), so the runner's threads never touch the view-model.
    private readonly Queue<string> _liveTail = new();
    private LiveTick? _liveTimer;
    private CliInvocation? _liveInvocation;
    private IReadOnlyList<string> _liveArgv = Array.Empty<string>();
    private StringBuilder? _liveCompleted;
    private int _liveStep;
    private int _liveCursor;
    private int _liveTotal;

    public DiscoverActionReview(AppServices services)
    {
        _services = services ?? throw new ArgumentNullException(nameof(services));
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsConfirming))]
    [NotifyPropertyChangedFor(nameof(ShowAcknowledgement))]
    private bool _isOpen;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsConfirming))]
    [NotifyPropertyChangedFor(nameof(ShowAcknowledgement))]
    [NotifyPropertyChangedFor(nameof(Phase))]
    private bool _isRunning;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsConfirming))]
    [NotifyPropertyChangedFor(nameof(ShowAcknowledgement))]
    [NotifyPropertyChangedFor(nameof(Phase))]
    private bool _isFinished;

    /// <summary>What the dialog shows: the title, tier, steps and warnings. Set before <see cref="IsOpen"/> flips.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConfirmCommand))]
    private CommandReview? _commandReview;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasResult))]
    private string? _resultText;

    [ObservableProperty]
    private string _resultKey = "Neutral";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasResultOutput))]
    private string? _resultOutput;

    /// <summary>
    /// The sentence the operator must tick before the confirm button works ("I understand this reduces protection"); null or empty
    /// when the review needs no acknowledgement. Set by <see cref="Open"/>, cleared each time it opens.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RequiresAcknowledgement))]
    [NotifyPropertyChangedFor(nameof(ShowAcknowledgement))]
    [NotifyCanExecuteChangedFor(nameof(ConfirmCommand))]
    private string? _acknowledgementText;

    /// <summary>True once the operator ticked the acknowledgement; reset every time the review opens.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConfirmCommand))]
    private bool _isAcknowledged;

    /// <summary>The review asks for an explicit acknowledgement before it will run (a change that reduces protection).</summary>
    public bool RequiresAcknowledgement => !string.IsNullOrWhiteSpace(AcknowledgementText);

    /// <summary>The dialog is up and waiting for a decision.</summary>
    public bool IsConfirming => IsOpen && !IsRunning && !IsFinished;

    /// <summary>The checkbox is drawn: the review asks for the acknowledgement and is still waiting for a decision.</summary>
    public bool ShowAcknowledgement => RequiresAcknowledgement && IsConfirming;

    /// <summary>
    /// Confirm is live: nothing is waiting on an acknowledgement the operator has not given, and the commands are not a change to a read-only
    /// installation (the review carries that reason, which every Discover surface gets from here).
    /// </summary>
    private bool CanConfirm => (!RequiresAcknowledgement || IsAcknowledged) && CommandReview is not { IsBlocked: true };

    /// <summary>Test seam: runs a step instead of <c>Services.Cli.RunNamedAsync</c>, so a test sees the exact argv and never starts a process.</summary>
    internal Func<string, IReadOnlyList<string>, CliRunOptions?, Task<CliInvocation>>? RunStep { get; set; }

    /// <summary>
    /// The last question before a confirmed review runs: why it must not, or null. Set once by the panel that owns the review, from the trust
    /// of the data the review was opened on (<c>CatalogTrust.ReasonNow</c>). A review stays open for as long as the operator reads it, and the
    /// list it was opened on can go out of date in that time (config.yaml or .env changed, a refresh failed), so the answer at the moment
    /// of Confirm is the one that counts. When it answers, nothing runs: the dialog says why, and Activity gets the command as refused.
    /// </summary>
    internal Func<string?>? RunGuard { get; set; }

    /// <summary>Which buttons the shared control offers: Cancel and confirm, none while running, then Close.</summary>
    public CommandReviewPhase Phase => IsRunning
        ? CommandReviewPhase.Running
        : IsFinished ? CommandReviewPhase.Finished : CommandReviewPhase.Review;

    public bool HasResult => !string.IsNullOrWhiteSpace(ResultText);

    public bool HasResultOutput => !string.IsNullOrWhiteSpace(ResultOutput);

    /// <summary>The stricter of the classifier's verdict and the step's own floor; never ReadOnly (a review exists because something changes).</summary>
    public static CommandTier EffectiveTier(DiscoverStep step)
    {
        ArgumentNullException.ThrowIfNull(step);

        return CommandReview.ResolveTier(step.Argv, CommandReview.Stricter(step.MinimumTier, CommandTier.StateChanging));
    }

    /// <summary>
    /// Opens the review. Ignored while a previous review is still running its commands. A previous review that is still waiting for a decision
    /// (or was refused) ran nothing: it is cancelled, and its <c>onCancelled</c> is called, before this one replaces it.
    /// </summary>
    /// <param name="onFinished">Called after the last step ran (or a step failed and the rest were skipped), with what happened.</param>
    /// <param name="onCancelled">Called when the operator dismisses the dialog without running anything.</param>
    /// <param name="primaryText">The confirm button's text; null keeps "Run command" / "Run destructive command".</param>
    /// <param name="names">
    /// Names of the items the command acts on that came from outside and that its argv does not carry after a <c>--</c> (a registry entry named before
    /// the options): the review checks them for unusual characters like it does a target (<see cref="CommandReview.Names"/>).
    /// </param>
    /// <param name="extraWarnings">Warning bars to show after the ones this builds (a change that reduces protection lists what it weakens).</param>
    /// <param name="acknowledgement">
    /// A sentence the operator must tick before the confirm button works. Null (the common case) shows no checkbox.
    /// </param>
    public void Open(
        string heading,
        string explanation,
        IReadOnlyList<DiscoverStep> steps,
        Func<DiscoverReviewResult, Task>? onFinished = null,
        bool restartsGateway = false,
        string? warning = null,
        string? primaryText = null,
        Action? onCancelled = null,
        IReadOnlyList<string>? names = null,
        IReadOnlyList<CommandReviewWarning>? extraWarnings = null,
        string? acknowledgement = null)
    {
        ArgumentNullException.ThrowIfNull(steps);
        if (steps.Count == 0 || _state == ReviewState.Running)
        {
            return;
        }

        if (_state is ReviewState.Confirming or ReviewState.Refused)
        {
            CallCancelled();
        }

        _plan.Clear();
        _plan.AddRange(steps);

        var warnings = new List<CommandReviewWarning>();
        if (restartsGateway)
        {
            // A step that restarts for certain wins; a lone `setup cowork` (which only may) gets its own wording.
            var notices = steps.Where(static s => CommandReview.RestartsGatewayFor(s.Argv)).Select(static s => CommandReview.RestartNoticeFor(s.Argv)).ToList();
            warnings.Add(CommandReviewWarning.GatewayRestart(
                notices.Count == 0 || notices.Contains(CommandReview.RestartNotice) ? null : notices[0]));
        }

        if (!string.IsNullOrWhiteSpace(warning))
        {
            warnings.Add(new CommandReviewWarning("Before you continue", warning));
        }

        if (extraWarnings is not null)
        {
            warnings.AddRange(extraWarnings);
        }

        // `setup remove claudecode` leaves a Cowork plugin in the Claude account unprotected (1.0.9): every step on the DefenseClaw CLI is checked, as the palette's and the wizards' reviews do.
        foreach (var step in steps.Where(static s => string.Equals(s.Executable, CommandReview.DefaultExecutable, StringComparison.Ordinal)))
        {
            foreach (var coworkWarning in CoworkUninstallReview.Warnings(step.Argv, _services.Runtime.Capabilities, _services.Paths.DataDirectory))
            {
                if (!warnings.Any(w => w.Title == coworkWarning.Title))
                {
                    warnings.Add(coworkWarning);
                }
            }

            foreach (var replaceWarning in OpenClawReplaceReview.Warnings(step.Argv))
            {
                if (!warnings.Any(w => w.Title == replaceWarning.Title))
                {
                    warnings.Add(replaceWarning);
                }
            }
        }

        // A command that rewrites Codex's config.toml (setup codex, a fail-mode change) while Codex is running can collide with Codex's own write (CUST-352).
        if (steps.Any(static step => AgentProcessProbe.TouchesCodexConfig(step.Executable, step.Argv)) &&
            !warnings.Any(static w => w.Title == AgentProcessProbe.CodexRunningTitle) &&
            _services.AgentProcesses.CodexWarning() is { } codexRunning)
        {
            warnings.Add(codexRunning);
        }

        _onFinished = onFinished;
        _onCancelled = onCancelled;

        ResultText = null;
        ResultOutput = null;
        ResultKey = "Neutral";
        IsFinished = false;
        IsRunning = false;
        _state = ReviewState.Closed;
        IsAcknowledged = false;
        AcknowledgementText = string.IsNullOrWhiteSpace(acknowledgement) ? null : acknowledgement;
        CommandReview = new CommandReview
        {
            Title = heading,
            Summary = explanation,
            Steps = steps
                .Select((s, i) => new CommandReviewStep(
                    s.Argv,
                    s.Purpose,
                    CommandReview.Stricter(s.MinimumTier, CommandTier.StateChanging),
                    s.Executable,
                    number: steps.Count > 1 ? i + 1 : 0))
                .ToArray(),
            Warnings = warnings,
            Names = names ?? Array.Empty<string>(),
            RestartsGateway = restartsGateway,
            ConfirmLabel = primaryText ?? string.Empty,
        }.GuardedBy(_services.Installation);
        MoveTo(ReviewState.Confirming);
    }

    /// <summary>The one transition point: the three public flags follow the state. Closing leaves the last result's flags as they were (the dialog is collapsed).</summary>
    private void MoveTo(ReviewState next)
    {
        _state = next;
        if (next == ReviewState.Closed)
        {
            IsOpen = false;
            return;
        }

        IsRunning = next == ReviewState.Running;
        IsFinished = next is ReviewState.Finished or ReviewState.Refused;
        IsOpen = true;
    }

    /// <summary>Calls the open review's <c>onCancelled</c> once: nothing it asked for ran.</summary>
    private void CallCancelled()
    {
        var callback = _onCancelled;
        _onCancelled = null;
        callback?.Invoke();
    }

    /// <summary>Esc / Cancel / Close. Does nothing while commands are running (there is no way to stop them from here).</summary>
    [RelayCommand]
    private void Dismiss()
    {
        if (_state == ReviewState.Running)
        {
            return;
        }

        // Nothing ran when the review was still waiting or was refused at Confirm: that is a cancel.
        var ranNothing = _state is ReviewState.Confirming or ReviewState.Refused;
        MoveTo(ReviewState.Closed);
        if (ranNothing)
        {
            CallCancelled();
        }
    }

    /// <summary>True when Esc was consumed (the dialog closed, or is busy and must stay).</summary>
    public bool HandleEscape()
    {
        if (!IsOpen)
        {
            return false;
        }

        Dismiss();
        return true;
    }

    [RelayCommand(CanExecute = nameof(CanConfirm))]
    private async Task ConfirmAsync()
    {
        // The button is off until the acknowledgement is ticked, but a command can be invoked without the button: ask again here.
        if (!IsConfirming || !CanConfirm || CommandReview is not { } review)
        {
            return;
        }

        // The installation may have turned read-only while the review was open (config.yaml edited to managed): ask the live answer, which comes
        // first - the runner would refuse every step anyway, but this says why once and records one refusal for the whole review.
        if (_services.Installation.ReasonFor(review.Steps) is { } installation)
        {
            Refuse(review, installation);
            return;
        }

        // The data this review was opened on may have gone out of date while it was open: ask again before anything starts.
        if (RunGuard?.Invoke() is { Length: > 0 } refusal)
        {
            Refuse(review, refusal);
            return;
        }

        MoveTo(ReviewState.Running);
        ResultText = null;
        ResultOutput = null;

        var invocations = new List<CliInvocation>();
        var outcomes = new List<DiscoverStepOutcome>(review.Steps.Count);
        var output = new StringBuilder();
        var succeeded = true;

        try
        {
            for (var i = 0; i < review.Steps.Count; i++)
            {
                var row = review.Steps[i];
                var step = _plan[i];
                if (!succeeded)
                {
                    row.SetStatus("Skipped: an earlier step did not succeed", "Neutral");
                    outcomes.Add(new DiscoverStepOutcome(i + 1, DiscoverStepState.NotRun, row.CommandText, "an earlier step did not succeed"));
                    continue;
                }

                row.SetStatus("Running…", "Warn");
                if (review.Steps.Count > 1)
                {
                    // The step that is running, by name, until the report replaces it (CUST-379).
                    ResultKey = "Warn";
                    ResultText = string.Create(CultureInfo.CurrentCulture, $"Step {i + 1} of {review.Steps.Count} is running: {row.CommandText}");
                    BeginLive(i + 1, step.Argv, output);
                }

                try
                {
                    var options = step.Timeout is { } timeout
                        ? CliRunOptions.WithTimeout(timeout) with { RetainFullOutput = step.RetainFullOutput }
                        : step.RetainFullOutput ? CliRunOptions.JsonRead : null;
                    if (step.OutputFilter is { } filter)
                    {
                        options = (options ?? CliRunOptions.Default) with { OutputLineFilter = filter };
                    }

                    var invocation = await (step.Run is { } own
                            ? own()
                            : RunStep is { } run
                                ? run(step.Executable, step.Argv, options)
                                : _services.Cli.RunNamedAsync(step.Executable, step.Argv, cancellationToken: CancellationToken.None, options: options))
                        .ConfigureAwait(true);
                    invocations.Add(invocation);
                    EndLive();

                    if (invocation.FailureReason is { Length: > 0 } reason)
                    {
                        row.SetStatus($"Did not complete: {reason}", "Bad");
                        outcomes.Add(new DiscoverStepOutcome(i + 1, DiscoverStepState.Failed, row.CommandText, reason));
                        succeeded = false;
                    }
                    else if (invocation.ExitCode != 0)
                    {
                        row.SetStatus($"Failed (exit {invocation.ExitCode})", "Bad");
                        outcomes.Add(new DiscoverStepOutcome(i + 1, DiscoverStepState.Failed, row.CommandText, $"exit {invocation.ExitCode}"));
                        succeeded = false;
                    }
                    else if (step.Verify?.Invoke(invocation) is { Length: > 0 } problem)
                    {
                        // Exit 0 is not success for this step: its own report says it did not finish the job.
                        row.SetStatus("Reported a problem (exit 0)", "Bad");
                        output.AppendLine(problem);
                        outcomes.Add(new DiscoverStepOutcome(i + 1, DiscoverStepState.Failed, row.CommandText, "it reported a problem although it exited 0"));
                        succeeded = false;
                    }
                    else
                    {
                        row.SetStatus("Succeeded (exit 0)", "Ok");
                        outcomes.Add(new DiscoverStepOutcome(i + 1, DiscoverStepState.Succeeded, row.CommandText, string.Empty));
                    }

                    AppendOutput(output, i + 1, invocation, label: review.Steps.Count > 1);
                }
                catch (CliNotFoundException ex)
                {
                    EndLive();
                    row.SetStatus("Could not start", "Bad");
                    output.AppendLine($"'{ex.ExecutableName}' was not found: {ex.Message}");
                    outcomes.Add(new DiscoverStepOutcome(i + 1, DiscoverStepState.Failed, row.CommandText, "it could not start"));
                    succeeded = false;
                }
                catch (SecretInArgumentException)
                {
                    EndLive();
                    row.SetStatus("Refused: a secret was in the arguments", "Bad");
                    outcomes.Add(new DiscoverStepOutcome(i + 1, DiscoverStepState.Failed, row.CommandText, "a secret was in the arguments"));
                    succeeded = false;
                }
#pragma warning disable CA1031 // Any other fault ends the step as failed: the review must reach its report and the panel its re-read.
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    EndLive();
                    row.SetStatus($"Did not complete: {ex.Message}", "Bad");
                    outcomes.Add(new DiscoverStepOutcome(i + 1, DiscoverStepState.Failed, row.CommandText, "it did not complete"));
                    succeeded = false;
                }
#pragma warning restore CA1031
            }
        }
        finally
        {
            EndLive();
            MoveTo(ReviewState.Finished);
        }

        // A review of several steps says which ran and which did not (PlanReport); one step's own status line is the whole story.
        var report = PlanReport.Describe(outcomes);
        ResultKey = succeeded ? "Ok" : "Bad";
        ResultText = report.Length > 0
            ? (succeeded ? "Done. " : "Did not finish. ") + report + " Full output is in Activity."
            : succeeded
                ? "Done. Full output is in Activity."
                : "Did not finish. Later steps were not run. Full output is in Activity.";
        ResultOutput = output.Length == 0 ? null : output.ToString().TrimEnd();

        var callback = _onFinished;
        _onFinished = null;
        if (callback is not null)
        {
            try
            {
                await callback(new DiscoverReviewResult(succeeded, invocations, outcomes)).ConfigureAwait(true);
            }
#pragma warning disable CA1031 // A panel's re-read failing must not turn a finished run into an unhandled exception.
            catch (Exception ex)
            {
                Trace.TraceError($"Discover action follow-up failed: {ex}");
            }
#pragma warning restore CA1031
        }
    }

    /// <summary>
    /// Ends a confirmed review without running it. The step that would have run first is recorded in Activity as refused (the later ones were
    /// never going to run) and the dialog finishes the way a failed one does, with the reason where the result goes. The follow-up
    /// (<c>onFinished</c>) is not called: nothing ran, so there is nothing to report, and the panel that set the guard has already told its own
    /// buttons the data is out of date.
    /// </summary>
    private void Refuse(CommandReview review, string reason)
    {
        var first = _plan[0];
        _ = DiscoverCli.RecordRefusal(_services, first.Executable, first.Argv, reason);

        for (var i = 0; i < review.Steps.Count; i++)
        {
            review.Steps[i].SetStatus(i == 0 ? "Refused: not started" : "Skipped: the first step was refused", i == 0 ? "Bad" : "Neutral");
        }

        _onFinished = null;
        ResultKey = "Bad";
        ResultText = "Not run. " + reason + " Nothing was changed. The refusal is in Activity.";
        ResultOutput = null;
        MoveTo(ReviewState.Refused);
    }

    private static void AppendOutput(StringBuilder builder, int stepNumber, CliInvocation invocation, bool label)
    {
        var lines = invocation.OutputLines
            .Select(l => l.Text)
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .ToList();
        var skipped = Math.Max(0, lines.Count - MaxOutputLinesPerStep);
        AppendLines(builder, stepNumber, lines.Skip(skipped).ToList(), lines.Count, label);
    }

    /// <summary>One step's output as the review shows it: the last <see cref="MaxOutputLinesPerStep"/> lines of <paramref name="total"/>, each cut at <see cref="MaxLineChars"/>.</summary>
    private static void AppendLines(StringBuilder builder, int stepNumber, IReadOnlyCollection<string> tail, int total, bool label)
    {
        if (total == 0)
        {
            return;
        }

        if (label)
        {
            builder.AppendLine($"Step {stepNumber}:");
        }

        var skipped = Math.Max(0, total - tail.Count);
        if (skipped > 0)
        {
            builder.AppendLine($"… {skipped} earlier {(skipped == 1 ? "line" : "lines")} omitted. See Activity.");
        }

        foreach (var line in tail)
        {
            builder.AppendLine(line.Length > MaxLineChars ? line[..MaxLineChars] + "…" : line);
        }
    }

    // ---- Live output of the running step (CUST-382). Several-step reviews only: a single step looks as it always did.

    /// <summary>Starts following step <paramref name="number"/>: the runner announces its invocation, and a timer pulls what it prints.</summary>
    private void BeginLive(int number, IReadOnlyList<string> argv, StringBuilder completed)
    {
        EndLive();
        _liveStep = number;
        _liveArgv = argv;
        _liveCompleted = completed;
        _services.Cli.InvocationStarted += OnStepInvocationStarted;
        _liveTimer = new LiveTick(PullLive);
    }

    /// <summary>Stops following the step; the finished report replaces what was shown.</summary>
    private void EndLive()
    {
        if (_liveTimer is null && _liveCompleted is null)
        {
            return;
        }

        _services.Cli.InvocationStarted -= OnStepInvocationStarted;
        _liveTimer?.Stop();
        _liveTimer = null;
        Volatile.Write(ref _liveInvocation, null);
        _liveCompleted = null;
        _liveTail.Clear();
        _liveCursor = 0;
        _liveTotal = 0;
    }

    // Raised on the runner's thread: only remember the invocation (matched on the argv of the step that is running, as the wizards do).
    internal void OnStepInvocationStarted(object? sender, CliInvocation invocation)
    {
        if (_liveCompleted is null || Volatile.Read(ref _liveInvocation) is not null ||
            !invocation.Argv.SequenceEqual(_liveArgv, StringComparer.Ordinal))
        {
            return;
        }

        Volatile.Write(ref _liveInvocation, invocation);
    }

    /// <summary>
    /// Shows what the running step has printed so far. UI thread (the timer's tick). Keeps only the last <see cref="MaxOutputLinesPerStep"/> lines of
    /// the step, so a chatty command cannot grow it; the lines are already redacted and filtered by the runner.
    /// </summary>
    internal void PullLive()
    {
        if (_liveCompleted is not { } completed || Volatile.Read(ref _liveInvocation) is not { } invocation)
        {
            return;
        }

        var fresh = new List<CliOutputLine>();
        _liveCursor = invocation.CopyNewLines(_liveCursor, fresh);
        var added = false;
        foreach (var line in fresh)
        {
            if (string.IsNullOrWhiteSpace(line.Text))
            {
                continue;
            }

            _liveTotal++;
            _liveTail.Enqueue(line.Text.Length > MaxLineChars ? line.Text[..MaxLineChars] : line.Text);
            while (_liveTail.Count > MaxOutputLinesPerStep)
            {
                _ = _liveTail.Dequeue();
            }

            added = true;
        }

        if (!added)
        {
            return;
        }

        var shown = new StringBuilder(completed.ToString());
        AppendLines(shown, _liveStep, _liveTail, _liveTotal, label: true);
        ResultOutput = shown.ToString().TrimEnd();
    }
}

/// <summary>The 250 ms dispatcher tick a running review follows its step output with (CUST-382); a type of its own so the review holds no timer field.</summary>
internal sealed class LiveTick
{
    private readonly DispatcherTimer _timer;

    public LiveTick(Action tick)
    {
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _timer.Tick += (_, _) => tick();
        _timer.Start();
    }

    public void Stop() => _timer.Stop();
}
