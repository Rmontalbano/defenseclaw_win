using System.Windows;
using DefenseClaw.Core.Cli;
using DefenseClaw.Core.EmergencyStops;

namespace DefenseClaw.App.Services;

/// <summary>What the last <c>emergency-stop status</c> came to: the state, or why it could not be read. Never both.</summary>
internal sealed record EmergencyStopReading(EmergencyStopStatus? Status, string? Problem);

/// <summary>
/// Reads <c>defenseclaw emergency-stop status --verbose --json</c> (runtime 1.0.14): for the Emergency Stop dialog, and for the Overview while the gateway is
/// not answering, when <c>/health</c> cannot say that a stop is holding.
/// <para>
/// A background read: it is not listed in Activity, it is stopped after <see cref="CommandTimeout"/>, and <see cref="Request"/> starts one at most once per
/// <see cref="MinInterval"/>. A read that fails is a <see cref="EmergencyStopReading.Problem"/>, never "no stop". One read at a time: a second caller waits
/// and then reads for itself, so what it gets is from after its call.
/// </para>
/// </summary>
internal sealed class EmergencyStopStatusService
{
    public static readonly TimeSpan MinInterval = TimeSpan.FromSeconds(60);

    public static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(20);

    private readonly Func<bool> _enabled;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _lock = new();
    private EmergencyStopReading? _current;
    private DateTimeOffset _lastRequest = DateTimeOffset.MinValue;

    /// <param name="enabled">True while the runtime has the commands.</param>
    /// <param name="fetch">Runs the command; <see cref="FromCli"/> in the app.</param>
    /// <param name="time">The clock; the system's when null.</param>
    public EmergencyStopStatusService(Func<bool> enabled, Func<Task<EmergencyStopReading>> fetch, TimeProvider? time = null)
    {
        _enabled = enabled ?? throw new ArgumentNullException(nameof(enabled));
        Fetch = fetch ?? throw new ArgumentNullException(nameof(fetch));
        _time = time ?? TimeProvider.System;
    }

    /// <summary>What runs the command. Settable so a test answers without a process.</summary>
    internal Func<Task<EmergencyStopReading>> Fetch { get; set; }

    /// <summary>Raised on the UI thread when a read gave another answer than the last.</summary>
    public event EventHandler? Changed;

    /// <summary>The last answer; null before the first, after <see cref="Forget"/>, and on a runtime without the commands.</summary>
    public EmergencyStopReading? Current
    {
        get
        {
            lock (_lock)
            {
                return _enabled() ? _current : null;
            }
        }
    }

    /// <summary>Drops the answer: the gateway answers again, so <c>/health</c> says it, and an old answer must not come back at the next outage.</summary>
    public void Forget()
    {
        lock (_lock)
        {
            _current = null;
            _lastRequest = DateTimeOffset.MinValue;
        }
    }

    /// <summary>Starts a read when one is due. Returns at once.</summary>
    public void Request()
    {
        lock (_lock)
        {
            if (!_enabled() || _time.GetUtcNow() - _lastRequest < MinInterval)
            {
                return;
            }

            _lastRequest = _time.GetUtcNow();
        }

        _ = Task.Run(ReadAsync);
    }

    /// <summary>Reads now and keeps the answer. Never throws.</summary>
    public async Task<EmergencyStopReading> ReadAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            EmergencyStopReading reading;
            try
            {
                reading = await Fetch().ConfigureAwait(false);
            }
#pragma warning disable CA1031 // A runner that throws (a missing executable) is an answer that could not be read.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                reading = new EmergencyStopReading(null, OneLine(ex.Message));
            }

            bool changed;
            lock (_lock)
            {
                changed = !Same(_current, reading);
                _current = reading;
            }

            if (changed)
            {
                Post(() => Changed?.Invoke(this, EventArgs.Empty));
            }

            return reading;
        }
        finally
        {
            _ = _gate.Release();
        }
    }

    /// <summary>The command through the app's runner.</summary>
    public static Func<Task<EmergencyStopReading>> FromCli(CliRunner cli)
    {
        ArgumentNullException.ThrowIfNull(cli);
        var options = CliRunOptions.WithTimeout(CommandTimeout) with { RetainFullOutput = true, Background = true, RecordInActivity = false };
        return async () => Interpret(await cli.RunAsync(EmergencyStopCommands.StatusArgv, options: options).ConfigureAwait(false));
    }

    internal static EmergencyStopReading Interpret(CliInvocation run)
    {
        ArgumentNullException.ThrowIfNull(run);

        if (run.FailureReason is { Length: > 0 } stopped)
        {
            return new EmergencyStopReading(null, OneLine("the command " + stopped));
        }

        var stdout = string.Join('\n', run.OutputLines.Where(static l => l.Stream == CliStream.StandardOutput).Select(static l => l.Text));
        if (run.ExitCode is 0 && EmergencyStopStatus.Parse(stdout) is { } status)
        {
            return new EmergencyStopReading(status, null);
        }

        var last = run.OutputLines.Where(static l => l.Stream == CliStream.StandardError).Select(static l => l.Text.Trim()).LastOrDefault(static t => t.Length > 0);
        return new EmergencyStopReading(null, run.ExitCode is 0 ? "the answer was not in the expected form" : OneLine(last ?? $"exit code {run.ExitCode}"));
    }

    private static bool Same(EmergencyStopReading? a, EmergencyStopReading b) =>
        a is not null && a.Problem == b.Problem &&
        (a.Status is null ? b.Status is null : b.Status is not null && a.Status with { Stops = b.Status.Stops } == b.Status && a.Status.Stops.SequenceEqual(b.Status.Stops));

    private static string OneLine(string text)
    {
        var line = text.ReplaceLineEndings(" ").Trim().TrimEnd('.');
        return line.Length <= 200 ? line : line[..200] + "…";
    }

    private static void Post(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            action();
        }
        else if (!dispatcher.HasShutdownStarted)
        {
            _ = dispatcher.BeginInvoke(action);
        }
    }
}
