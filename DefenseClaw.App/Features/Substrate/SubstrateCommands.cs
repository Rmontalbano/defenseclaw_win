namespace DefenseClaw.App.ViewModels;

/// <summary>One copy-only terminal command on the Agent Substrate page: what it is for, one line about it, and the exact text.</summary>
/// <param name="Title">The row's label: "List your agents".</param>
/// <param name="Detail">One sentence under it.</param>
/// <param name="Command">The text the Copy button puts on the clipboard. A constant; a placeholder in angle brackets is for the person to replace.</param>
public sealed record SubstrateCommand(string Title, string Detail, string Command)
{
    /// <summary>What a screen reader says for the row.</summary>
    public string AutomationName => $"{Title}: {Command}";

    /// <summary>The Copy button's accessible name, distinct per row.</summary>
    public string CopyName => $"Copy {Title.ToLowerInvariant()} command";
}

/// <summary>A heading and the commands under it.</summary>
public sealed record SubstrateCommandGroup(string Heading, IReadOnlyList<SubstrateCommand> Commands);

/// <summary>
/// The terminal commands the Agent Substrate page shows (CUST-477), each checked against the runtime's own command table at tag 1.0.11
/// (<c>SUBSTRATE_COMMANDS</c> in <c>cli/defenseclaw/commands/cmd_substrate.py</c>): <c>login</c> and its <c>--admin-url</c> flag, <c>whoami</c>,
/// <c>doctor</c>, <c>list</c>, <c>usage</c>, <c>approvals</c>, <c>run</c> with its <c>agent</c> argument, <c>connect</c> and <c>pull</c> with their
/// <c>name</c> argument. The same commands are in the Mac's Agent Substrate area (<c>Runtime1010Features.substrate</c>, v1.1.40).
/// <para>
/// Every one is a constant. Nothing here is built from a file, the runtime's output or a value anyone typed, and the page never runs one: it puts the
/// text on the clipboard. The two placeholders, <see cref="AdminUrlPlaceholder"/> and <see cref="AgentNamePlaceholder"/>, are for the person to
/// replace in their terminal. No cluster address, account or token is ever shown.
/// </para>
/// </summary>
public static class SubstrateCommands
{
    /// <summary>The cluster address a first sign-in needs (the runtime's <c>--admin-url URL</c>, "your administrator has it").</summary>
    public const string AdminUrlPlaceholder = "<admin-url>";

    /// <summary>An agent's name, as <c>defenseclaw substrate list</c> shows it (the runtime's <c>NAME</c> argument).</summary>
    public const string AgentNamePlaceholder = "<agent-name>";

    public const string LoginFirst = "defenseclaw substrate login --admin-url " + AdminUrlPlaceholder;
    public const string Login = "defenseclaw substrate login";
    public const string WhoAmI = "defenseclaw substrate whoami";
    public const string Doctor = "defenseclaw substrate doctor";
    public const string List = "defenseclaw substrate list";
    public const string Usage = "defenseclaw substrate usage";
    public const string Approvals = "defenseclaw substrate approvals";
    public const string RunClaude = "defenseclaw substrate run claude";
    public const string Connect = "defenseclaw substrate connect " + AgentNamePlaceholder;
    public const string Pull = "defenseclaw substrate pull " + AgentNamePlaceholder;

    /// <summary>The page's commands, in the order a person needs them.</summary>
    public static IReadOnlyList<SubstrateCommandGroup> Groups { get; } = new SubstrateCommandGroup[]
    {
        new("Sign in", new SubstrateCommand[]
        {
            new("Sign in the first time", "Prints a web address and a code to approve in a browser. Your administrator has the cluster address.", LoginFirst),
            new("Renew your sign-in", "After the first sign-in, this alone renews it.", Login),
            new("Show who you are signed in as", "Shows the account, groups and expiry. The token is not shown.", WhoAmI),
        }),
        new("Check and list", new SubstrateCommand[]
        {
            new("Check this PC", "Checks that this PC can reach the cluster and run agents there. Nothing in the cluster changes.", Doctor),
            new("List your agents", "Lists the agents you started in the cluster.", List),
            new("Show usage", "Shows your agents' model calls, tokens and cost.", Usage),
            new("List approvals", "Lists what your agents are waiting for you to approve.", Approvals),
        }),
        new("Interactive sessions", new SubstrateCommand[]
        {
            new("Run Claude Code", "Run it in a project folder. The agent works on a copy of it in the cluster. Press Ctrl+] to detach.", RunClaude),
            new("Connect to an agent", "Puts a running or suspended agent back on this terminal.", Connect),
        }),
        new("Pull work", new SubstrateCommand[]
        {
            new("Review an agent's changes", "Shows what the agent changed. Your folder is not changed until you choose to apply.", Pull),
        }),
    };

    /// <summary>Every command text the page may copy; anything else is refused.</summary>
    public static IReadOnlySet<string> All { get; } =
        Groups.SelectMany(g => g.Commands).Select(c => c.Command).ToHashSet(StringComparer.Ordinal);
}
