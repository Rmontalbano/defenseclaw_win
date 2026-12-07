using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using DefenseClaw.Core.Audit;
using Microsoft.Data.Sqlite;

namespace DefenseClaw.App.ViewModels;

/// <summary>
/// The inspector's JSON box. A row of runtime 1.0.4 and later written natively keeps its fields in <c>payload_json</c> and leaves
/// <c>structured_json</c> NULL; the runtime's own read rule (upstream <c>StructuredJSONReadSQL</c>) then shows <c>payload_json</c>. The list's
/// page never loads that column: only the selected row's is read, with one rowid seek, so a page nobody opens costs what it always did.
/// The box says which column it shows. Any other row (every row of 0.8.10 and 1.0.0-1.0.3, and the <c>legacy.audit.*</c> rows) shows its
/// <c>structured_json</c> at once, as before.
/// </summary>
public sealed partial class AuditPanelViewModel
{
    internal const string StructuredColumn = "structured_json";
    internal const string PayloadColumnName = "payload_json";

    private CancellationTokenSource? _payloadLoad;

    /// <summary>The column the JSON box shows: <c>structured_json</c>, or <c>payload_json</c> for a native row whose payload was read.</summary>
    [ObservableProperty]
    private string _payloadColumn = StructuredColumn;

    /// <summary>The JSON box's text: pretty-printed and masked, or why there is none.</summary>
    [ObservableProperty]
    private string _payloadText = string.Empty;

    /// <summary>The most recent payload read (a finished one once it has settled); tests await it.</summary>
    internal Task LastPayloadLoad { get; private set; } = Task.CompletedTask;

    /// <summary>Test seam: the selected row's <c>payload_json</c> read; null reads it through the active audit reader.</summary>
    internal Func<AuditRow, CancellationToken, Task<AuditPayloadRead>>? PayloadRead { get; set; }

    private void StartPayload(AuditRow? row)
    {
        var previous = _payloadLoad;
        _payloadLoad = null;
        if (previous is not null)
        {
            try
            {
                previous.Cancel();
            }
            finally
            {
                previous.Dispose();
            }
        }

        PayloadColumn = StructuredColumn;
        PayloadText = row?.StructuredJson ?? string.Empty;
        if (row is null || !row.ReadsPayloadJson || ActiveReader is not { Exists: true } reader)
        {
            return;
        }

        var source = new CancellationTokenSource(CorrelationTimeout);
        _payloadLoad = source;
        LastPayloadLoad = LoadPayloadAsync(row, reader, source);
    }

    private async Task LoadPayloadAsync(AuditRow row, AuditReader reader, CancellationTokenSource source)
    {
        try
        {
            var read = await (PayloadRead is { } seam ? seam(row, source.Token) : reader.ReadPayloadJsonAsync(row.SourceEvent, source.Token));
            if (!ReferenceEquals(_payloadLoad, source) || !read.HasValue)
            {
                return;
            }

            PayloadColumn = PayloadColumnName;
            PayloadText = AuditRow.PayloadText(read);
        }
        catch (OperationCanceledException) when (ReferenceEquals(_payloadLoad, source))
        {
            PayloadColumn = PayloadColumnName;
            PayloadText = "(payload_json took too long to read)";
        }
        catch (OperationCanceledException)
        {
            // Another row was selected: that one owns the box now.
        }
#pragma warning disable CA1031 // The inspector's extras must never break the inspector.
        catch (Exception ex) when (ex is SqliteException or IOException or InvalidOperationException)
        {
            // A load another row has superseded fails quietly too: nothing awaits it, so an escaping exception would only be unobserved.
            if (ReferenceEquals(_payloadLoad, source))
            {
                PayloadColumn = PayloadColumnName;
                PayloadText = "(payload_json could not be read)";
            }
        }
#pragma warning restore CA1031
    }
}
