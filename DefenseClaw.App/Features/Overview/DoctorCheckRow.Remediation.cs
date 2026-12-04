using System.Text;
using System.Text.Json;
using DefenseClaw.Core.Text;

namespace DefenseClaw.App.ViewModels;

/// <summary>
/// The doctor's own next step for a check (<c>remediation</c> in <c>doctor_cache.json</c>, written by <c>cmd_doctor.py</c> since 1.0.10). Shown as copy-only text
/// under a warning or failing row: the app never runs it and offers no button for it.
/// </summary>
public sealed partial record DoctorCheckRow
{
    /// <summary>The text the doctor wrote (one line, at most <see cref="DoctorRemediation.Limit"/> characters); empty when it wrote none.</summary>
    public string Remediation { get; init; } = string.Empty;

    /// <summary>True for a warn or fail row that has a next step. A passing or skipped check shows none.</summary>
    public bool HasRemediation => Remediation.Length > 0 && Status is "warn" or "fail";

    /// <summary>The next step as the row shows it.</summary>
    public string RemediationText => "Next step: " + Remediation;
}

/// <summary>Reads a check's <c>remediation</c>: runtime text, shown bounded and never executed.</summary>
internal static class DoctorRemediation
{
    /// <summary>The most characters shown before the text is cut and "..." is added.</summary>
    internal const int Limit = 240;

    /// <summary>The check's <c>remediation</c> on one line, control and invisible characters written out, cut to <see cref="Limit"/>; empty when absent or not a string.</summary>
    internal static string Read(JsonElement item)
    {
        if (!item.TryGetProperty("remediation", out var value) || value.ValueKind != JsonValueKind.String)
        {
            return string.Empty;
        }

        var raw = value.GetString();
        if (string.IsNullOrEmpty(raw))
        {
            return string.Empty;
        }

        // A run of line breaks and tabs becomes one space, so the step is one line.
        var builder = new StringBuilder(raw.Length);
        var gap = false;
        foreach (var c in raw)
        {
            if (c is '\r' or '\n' or '\t')
            {
                gap = true;
                continue;
            }

            if (gap)
            {
                builder.Append(' ');
                gap = false;
            }

            builder.Append(c);
        }

        if (gap)
        {
            builder.Append(' ');
        }

        var text = DisplayNames.Visible(builder.ToString()).Trim();
        return text.Length <= Limit ? text : text[..Limit].TrimEnd() + "...";
    }
}
