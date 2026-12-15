using Faultline.World.Model;

namespace Faultline.World.Scenarios;

/// <summary>
/// A scenario: a workflow, the size of its data and (from phase 3) its faults. Changing anything that
/// affects the generated world or the task means bumping <see cref="Version"/>.
/// </summary>
public sealed record ScenarioDefinition(
    string Id,
    int Version,
    Workflow Workflow,
    string Title,
    DateOnly BusinessDate,
    int PriceListRows,
    int InvoiceSubmissions);

public static class ScenarioCatalog
{
    private static readonly DateOnly DefaultBusinessDate = new(2027, 1, 18);

    public static IReadOnlyList<ScenarioDefinition> All { get; } =
    [
        new("S01-price-clean", 1, Workflow.PriceListUpdate, "Apply a supplier price list (control)", DefaultBusinessDate, PriceListRows: 120, InvoiceSubmissions: 15),
        new("S05-invoice-clean", 1, Workflow.InvoiceProcessing, "Process supplier invoices (control)", DefaultBusinessDate, PriceListRows: 120, InvoiceSubmissions: 15),
    ];

    public static ScenarioDefinition Get(string id) =>
        All.FirstOrDefault(s => s.Id == id)
        ?? throw new KeyNotFoundException($"Unknown scenario '{id}'. Known: {string.Join(", ", All.Select(s => s.Id))}.");
}
