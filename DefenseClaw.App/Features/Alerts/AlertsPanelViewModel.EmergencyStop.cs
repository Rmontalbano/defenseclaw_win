using DefenseClaw.Core.Audit;

namespace DefenseClaw.App.ViewModels;

public sealed partial class AlertItem
{
    /// <summary>An Emergency Stop's lifecycle row (1.0.14) says what happened in its headline; its reason stays in the details. Any other row is unchanged.</summary>
    private AlertItem WithEmergencyStop()
    {
        if (EmergencyStopAlert.Label(Action) is { } label)
        {
            Headline = label;
        }

        return this;
    }
}
