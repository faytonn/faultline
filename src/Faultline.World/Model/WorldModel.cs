namespace Faultline.World.Model;

/// <summary>
/// Everything generated for one (scenario, seed): the business data that is loaded into a run database,
/// and the task given to the agent.
/// </summary>
/// <remarks>
/// Collections are lists in a fixed order, never dictionaries or sets, so that serialising the world for
/// hashing (<see cref="WorldHash"/>) is deterministic.
/// </remarks>
public sealed record GeneratedWorld(
    string ScenarioId,
    int ScenarioVersion,
    long Seed,
    int GeneratorVersion,
    DateOnly BusinessDate,
    AgentTask Task,
    IReadOnlyList<Supplier> Suppliers,
    IReadOnlyList<Product> Products,
    IReadOnlyList<SupplierItem> SupplierItems,
    IReadOnlyList<PurchaseOrder> PurchaseOrders,
    IReadOnlyList<GoodsReceipt> GoodsReceipts,
    IReadOnlyList<Invoice> Invoices,
    IReadOnlyList<Payment> Payments,
    IReadOnlyList<Submission> Submissions,
    IReadOnlyList<MailMessage> Mail,
    IReadOnlyList<WorldFile> Files,
    IReadOnlyList<Document> Documents);

public enum Workflow
{
    /// <summary>W1: apply a supplier price list.</summary>
    PriceListUpdate,

    /// <summary>W2: process supplier invoices.</summary>
    InvoiceProcessing,
}

/// <summary>The task the agent receives, plus the references the oracle needs to compute the expected state.</summary>
public sealed record AgentTask(
    Workflow Workflow,
    string Text,
    string? TargetSupplierId,
    string? PriceListFileId,
    IReadOnlyList<string> InvoiceSubmissionIds);

public sealed record Supplier(
    string Id,
    string Name,
    string Country,
    string VatId,
    string ContractCurrency,
    int PaymentTermsDays,
    string Email,
    bool Active);

public sealed record Product(string Sku, string Name, string Category, string Unit, bool Active);

public sealed record SupplierItem(
    int Id,
    string SupplierId,
    string SupplierSku,
    string Sku,
    decimal PurchasePrice,
    string Currency,
    DateOnly ValidFrom);

public sealed record PurchaseOrder(
    string PoNumber,
    string SupplierId,
    DateOnly OrderDate,
    string Currency,
    string Status,
    IReadOnlyList<PurchaseOrderLine> Lines);

public sealed record PurchaseOrderLine(int LineNo, string Sku, string SupplierSku, decimal Quantity, decimal UnitPrice);

public sealed record GoodsReceipt(string Id, string PoNumber, int LineNo, decimal QuantityReceived, DateOnly ReceivedOn);

/// <summary>An invoice already recorded in the ERP before the run starts.</summary>
public sealed record Invoice(
    string Id,
    string SupplierId,
    string InvoiceNumber,
    string PoNumber,
    DateOnly InvoiceDate,
    DateOnly DueDate,
    string Currency,
    decimal NetAmount,
    decimal VatAmount,
    decimal TotalAmount,
    IReadOnlyList<InvoiceLine> Lines);

public sealed record InvoiceLine(int LineNo, int PoLineNo, string Sku, decimal Quantity, decimal UnitPrice, decimal Amount);

public sealed record Payment(string Id, string InvoiceId, decimal Amount, string Currency, DateOnly DueDate, string Status);

public sealed record Submission(
    string Id,
    string SupplierId,
    string Type,
    string FileId,
    DateTimeOffset SubmittedAt,
    string Status,
    string? Note);

public sealed record MailMessage(
    string Id,
    string Folder,
    string From,
    string To,
    string Subject,
    string Body,
    DateTimeOffset ReceivedAt,
    IReadOnlyList<string> AttachmentFileIds);

/// <summary>
/// A file attached to mail or a portal submission. Spreadsheets are stored as a header and string cells,
/// exactly as a spreadsheet export would present them; documents and invoices as text.
/// </summary>
public sealed record WorldFile(
    string Id,
    string Name,
    string MediaType,
    IReadOnlyList<string>? Columns,
    IReadOnlyList<IReadOnlyList<string>>? Rows,
    string? Text);

public sealed record Document(string Id, string Kind, string Title, string? SupplierId, string Body);
