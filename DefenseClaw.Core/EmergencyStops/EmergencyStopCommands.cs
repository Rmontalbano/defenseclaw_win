using System.Text;
using System.Text.RegularExpressions;

namespace DefenseClaw.Core.EmergencyStops;

/// <summary>
/// The <c>defenseclaw emergency-stop</c> command lines the app builds (runtime 1.0.14, Preview; cli/defenseclaw/commands/cmd_emergency_stop.py@1.0.14),
/// held to the runtime's own limits (internal/emergencystop/directive.go@1.0.14). A value goes as <c>--name=value</c>, so a reason that starts with a dash
/// is never read as an option.
/// </summary>
public static partial class EmergencyStopCommands
{
    /// <summary>The longest reason the runtime takes, in UTF-8 bytes (<c>MaxReasonBytes</c>).</summary>
    public const int MaxReasonBytes = 512;

    /// <summary>The modes, weakest first; each includes the ones before it.</summary>
    public static IReadOnlyList<string> Modes { get; } = ["deny", "halt", "contain", "terminate"];

    /// <summary>Reads the state; from the gateway, or from disk when that is down.</summary>
    public static IReadOnlyList<string> StatusArgv { get; } = ["emergency-stop", "status", "--verbose", "--json"];

    /// <summary>Starts a stop.</summary>
    /// <param name="mode">One of <see cref="Modes"/>.</param>
    /// <param name="connectors">
    /// The agents it covers; null covers every agent. An empty list is refused: the command line would have no <c>--connector</c>, which means every agent.
    /// </param>
    /// <param name="ttl">How long it lasts (<c>15m</c>, <c>8h</c>); null until it is released.</param>
    /// <param name="reason">Why, for the audit trail; empty for the runtime's own.</param>
    public static IReadOnlyList<string> Engage(string mode, IReadOnlyList<string>? connectors, string? ttl, string? reason)
    {
        if (!Modes.Contains(mode, StringComparer.Ordinal))
        {
            throw new ArgumentException("Not an Emergency Stop mode.", nameof(mode));
        }

        if (connectors is { Count: 0 } || connectors?.Any(static c => !IsConnector(c)) == true)
        {
            throw new ArgumentException("Name at least one agent, or null for every agent.", nameof(connectors));
        }

        if (ttl is not null && !Ttl().IsMatch(ttl))
        {
            throw new ArgumentException("Not a time limit.", nameof(ttl));
        }

        var argv = new List<string> { "emergency-stop", "engage", "--mode=" + mode };
        argv.AddRange((connectors ?? []).Select(static c => "--connector=" + c));
        if (ttl is not null)
        {
            argv.Add("--ttl=" + ttl);
        }

        AddReason(argv, reason);
        return argv;
    }

    /// <summary>Releases one stop.</summary>
    public static IReadOnlyList<string> Release(string id, string? reason = null)
    {
        if (!IsId(id))
        {
            throw new ArgumentException("Not an Emergency Stop id.", nameof(id));
        }

        var argv = new List<string> { "emergency-stop", "release", "--id=" + id };
        AddReason(argv, reason);
        return argv;
    }

    /// <summary>Releases every stop. <paramref name="resetStore"/> also moves a damaged saved state aside, which nothing else ends.</summary>
    public static IReadOnlyList<string> ReleaseAll(bool resetStore = false, string? reason = null)
    {
        var argv = new List<string> { "emergency-stop", "release", "--all" };
        if (resetStore)
        {
            argv.Add("--reset-store");
        }

        AddReason(argv, reason);
        return argv;
    }

    /// <summary>Why the runtime would refuse <paramref name="reason"/>, or null.</summary>
    public static string? ReasonProblem(string? reason)
    {
        var text = reason?.Trim() ?? string.Empty;
        return text.Any(char.IsControl) ? "The reason must be one line."
            : Encoding.UTF8.GetByteCount(text) > MaxReasonBytes ? $"The reason is too long: at most {MaxReasonBytes} characters."
            : null;
    }

    /// <summary>True for a connector name the runtime takes.</summary>
    public static bool IsConnector(string? name) => name is not null && Connector().IsMatch(name);

    /// <summary>True for a stop's id.</summary>
    public static bool IsId(string? id) => id is not null && Id().IsMatch(id);

    private static void AddReason(List<string> argv, string? reason)
    {
        var text = reason?.Trim() ?? string.Empty;
        if (ReasonProblem(text) is { } problem)
        {
            throw new ArgumentException(problem, nameof(reason));
        }

        if (text.Length > 0)
        {
            argv.Add("--reason=" + text);
        }
    }

    [GeneratedRegex(@"\A[a-z0-9][a-z0-9_-]{0,63}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Connector();

    [GeneratedRegex(@"\Aes-[A-Za-z0-9][A-Za-z0-9._-]{0,127}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Id();

    [GeneratedRegex(@"\A[1-9][0-9]{0,5}[smh]\z", RegexOptions.CultureInvariant)]
    private static partial Regex Ttl();
}
