using DefenseClaw.Core.Runtime;

namespace DefenseClaw.App.ViewModels;

/// <summary>
/// The Agent Substrate page's place in the shell (CUST-477): its stable navigation id, its title and what it waits for. Another page links to it with
/// <c>RequestNavigation(SubstratePage.PanelId)</c> (or <c>ShellNavigation.Request(SubstratePage.PanelId)</c>); the request carries no payload.
/// </summary>
public static class SubstratePage
{
    /// <summary>The navigation id: the deep link, the saved last panel and the palette's <c>nav.substrate</c> row. Never changes.</summary>
    public const string PanelId = "substrate";

    /// <summary>The sidebar label and page header, as on the Mac (<c>PanelID.substrate</c>, "Agent Substrate").</summary>
    public const string Title = "Agent Substrate";

    /// <summary>
    /// The runtime release that added <c>defenseclaw substrate</c> (<c>cli/defenseclaw/commands/cmd_substrate.py</c>, absent at 1.0.9, present at 1.0.10
    /// and 1.0.11).
    /// </summary>
    public const string MinimumRuntime = "1.0.10";

    /// <summary>
    /// The capability the page waits for. There is no Substrate capability; <see cref="RuntimeCapability.RoutingCli"/> is judged from the same release
    /// (1.0.10 or later), so it stands in until one exists.
    /// </summary>
    public static RuntimeCapability Requires => RuntimeCapability.RoutingCli;

    /// <summary>What the "Go to" row and the page say on an older runtime.</summary>
    public const string RequiresText = "Needs DefenseClaw runtime " + MinimumRuntime + " or later.";
}
