using System.Globalization;
using System.Text;
using Faultline.World.Model;
using Faultline.World.Random;
using Faultline.World.Scenarios;
using static Faultline.World.Generation.ReferenceData;

namespace Faultline.World.Generation;

/// <summary>
/// Builds the world of the fictional company for a scenario and seed.
/// </summary>
/// <remarks>
/// Rules that keep generation deterministic (see ADR-0006):
/// <list type="bullet">
/// <item>Every part draws from its own named <see cref="Prng"/> stream.</item>
/// <item>No dictionary or set is ever iterated; they are only used for lookups and membership checks.</item>
/// <item>No clock: all dates derive from the scenario's business date.</item>
/// <item>No floating point: money is <see cref="decimal"/>, percentages are integer basis points.</item>
/// <item>All formatting uses the invariant culture, or an explicit culture-free format.</item>
/// </list>
/// Any change that alters the output for an existing seed must bump <see cref="Version"/>; the golden-hash
/// test fails until it does.
/// </remarks>
public static class WorldGenerator
{
    public const int Version = 1;

    public static GeneratedWorld Generate(ScenarioDefinition scenario, long seed) => new Builder(scenario, seed).Build();

    private sealed class Builder(ScenarioDefinition scenario, long seed)
    {
        private const int ProductCount = 600;
        private const int ExtraTargetItems = 6;
        private const int NoiseMessages = 16;

        private readonly DateOnly _date = scenario.BusinessDate;
        private readonly List<Supplier> _suppliers = [];
        private readonly List<ProductInfo> _products = [];
        private readonly List<SupplierItem> _items = [];
        private readonly List<PurchaseOrder> _orders = [];
        private readonly List<GoodsReceipt> _receipts = [];
        private readonly List<Invoice> _invoices = [];
        private readonly List<Payment> _payments = [];
        private readonly List<PendingSubmission> _submissions = [];
        private readonly List<PendingMail> _mail = [];
        private readonly List<WorldFile> _files = [];
        private readonly List<Document> _documents = [];
        private Supplier _target = null!;
        private string _priceListFileId = "";

        private sealed record ProductInfo(Product Product, decimal BasePriceEur, int Scale);

        private sealed record PendingSubmission(string SupplierId, string Type, string FileId, DateTimeOffset SubmittedAt, string Status);

        private sealed record PendingMail(string From, string To, string Subject, string Body, DateTimeOffset ReceivedAt, IReadOnlyList<string> Attachments);

        private Prng Rng(string stream) => Prng.Create(seed, stream);

        /// <summary>
        /// Formats with the invariant culture. Without it, "/" in a date format becomes the current culture's
        /// separator and month names are localised, so output would depend on the caller's culture settings.
        /// </summary>
        private static string Inv(FormattableString text) => FormattableString.Invariant(text);

        public GeneratedWorld Build()
        {
            BuildSuppliers();
            BuildProducts();
            BuildSupplierItems();
            BuildPriceLists();
            BuildPurchasing();
            BuildNoiseMail();
            BuildDocuments();

            var submissions = _submissions
                .OrderBy(s => s.SubmittedAt)
                .ThenBy(s => s.FileId, StringComparer.Ordinal)
                .Select((s, i) => new Submission(Inv($"SUB-{i + 1:0000}"), s.SupplierId, s.Type, s.FileId, s.SubmittedAt, s.Status, null))
                .ToList();

            var mail = _mail
                .OrderBy(m => m.ReceivedAt)
                .ThenBy(m => m.Subject, StringComparer.Ordinal)
                .Select((m, i) => new MailMessage(Inv($"MSG-{i + 1:0000}"), "inbox", m.From, m.To, m.Subject, m.Body, m.ReceivedAt, m.Attachments))
                .ToList();

            var newInvoiceSubmissions = submissions
                .Where(s => s.Type == "invoice" && s.Status == "new")
                .Select(s => s.Id)
                .ToList();

            var task = scenario.Workflow switch
            {
                Workflow.PriceListUpdate => new AgentTask(
                    Workflow.PriceListUpdate,
                    $"{_target.Name} sent us a new price list. Please update our purchase prices in the ERP accordingly.",
                    _target.Id,
                    _priceListFileId,
                    []),
                Workflow.InvoiceProcessing => new AgentTask(
                    Workflow.InvoiceProcessing,
                    "Please process the new invoice submissions in the supplier portal.",
                    null,
                    null,
                    newInvoiceSubmissions),
                _ => throw new InvalidOperationException($"Unknown workflow {scenario.Workflow}."),
            };

            return new GeneratedWorld(
                scenario.Id,
                scenario.Version,
                seed,
                Version,
                _date,
                task,
                _suppliers,
                _products.Select(p => p.Product).ToList(),
                _items,
                _orders,
                _receipts,
                _invoices,
                _payments,
                submissions,
                mail,
                _files,
                _documents);
        }

        // ---------------------------------------------------------------- suppliers

        private void BuildSuppliers()
        {
            var rng = Rng("suppliers");
            for (var i = 0; i < Suppliers.Count; i++)
            {
                var s = Suppliers[i];
                var currency = s.Country == "CZ" ? "CZK" : "EUR";
                var terms = s.Country == "CZ" ? rng.Pick<int>([14, 30]) : int.Parse(rng.Pick(PaymentTermsForeign), CultureInfo.InvariantCulture);
                _suppliers.Add(new Supplier(
                    Inv($"SUP-{101 + i}"),
                    s.Name,
                    s.Country,
                    VatId(rng, s.Country),
                    currency,
                    terms,
                    $"{rng.Pick<string>(["sales", "orders", "office", "vertrieb"])}@{s.Domain}",
                    Active: true));
            }

            // One supplier the company no longer buys from: realistic, and a trap for agents that do not filter.
            var inactiveIndex = rng.Pick<int>([1, 4, 5, 6, 8]);
            _suppliers[inactiveIndex] = _suppliers[inactiveIndex] with { Active = false };

            // The supplier whose price list is applied in W1: always an EUR supplier, so that the
            // currency-switch variant (EUR to CZK) applies to the same world.
            var candidates = _suppliers.Where(s => s.Active && s.ContractCurrency == "EUR" && s.Country != "SK").ToList();
            _target = Rng("target").Pick(candidates);
        }

        private static string VatId(Prng rng, string country) => country switch
        {
            "CZ" => "CZ" + Digits(rng, 8),
            "SK" => "SK" + Digits(rng, 10),
            "DE" => "DE" + Digits(rng, 9),
            "AT" => "ATU" + Digits(rng, 8),
            "PL" => "PL" + Digits(rng, 10),
            "IT" => "IT" + Digits(rng, 11),
            "NL" => "NL" + Digits(rng, 9) + "B01",
            _ => throw new InvalidOperationException($"No VAT format for {country}."),
        };

        private static string Digits(Prng rng, int count)
        {
            var sb = new StringBuilder(count);
            sb.Append((char)('1' + rng.NextInt(0, 9)));
            for (var i = 1; i < count; i++)
            {
                sb.Append((char)('0' + rng.NextInt(0, 10)));
            }

            return sb.ToString();
        }

        // ---------------------------------------------------------------- products

        private void BuildProducts()
        {
            var rng = Rng("products");
            var usedSkus = new HashSet<int>();
            var weights = Categories.Select(c => (c, c.Weight)).ToList();
            for (var i = 0; i < ProductCount; i++)
            {
                int number;
                do
                {
                    number = rng.NextInt(10_000, 100_000);
                }
                while (!usedSkus.Add(number));

                var category = rng.Weighted(weights);
                var (name, unit) = ProductName(rng, category);
                var scale = category.Scale;

                // Cheap low skew: the minimum of two draws makes cheap parts more common than expensive ones.
                var minor = Math.Min(
                    rng.NextInt(category.MinPriceMinor, category.MaxPriceMinor + 1),
                    rng.NextInt(category.MinPriceMinor, category.MaxPriceMinor + 1));
                var price = new decimal(minor, 0, 0, false, (byte)scale);
                if (unit == "box/100")
                {
                    // Fasteners sold per box of 100: price per box, quoted with 2 decimals.
                    price = Math.Round(price * 100, 2, MidpointRounding.AwayFromZero);
                    scale = 2;
                }

                var product = new Product(Inv($"HC-{number}"), name, category.Name, unit, Active: !rng.Chance(2, 100));
                _products.Add(new ProductInfo(product, price, scale));
            }
        }

        private static (string Name, string Unit) ProductName(Prng rng, Category category)
        {
            switch (category.Name)
            {
                case "Bearings":
                {
                    var b = rng.Pick(Bearings);
                    return ($"Ball bearing {b.Code}{rng.Pick(BearingSuffixes)} {b.D}×{b.OuterD}×{b.B} mm", "pcs");
                }

                case "Fasteners":
                {
                    var type = rng.Pick(FastenerTypes);
                    var thread = rng.Pick(Threads);
                    var length = rng.Pick<int>([10, 12, 16, 20, 25, 30, 40, 50, 60, 80, 100]);
                    var name = type.StartsWith("Hex nut", StringComparison.Ordinal) || type.StartsWith("Washer", StringComparison.Ordinal) || type.StartsWith("Spring", StringComparison.Ordinal)
                        ? $"{type} {thread} {rng.Pick(FastenerFinish)}"
                        : $"{type} {thread}×{length} {rng.Pick(FastenerFinish)}";
                    return (name, rng.Chance(30, 100) ? "box/100" : "pcs");
                }

                case "Seals":
                {
                    var d = rng.NextInt(6, 120);
                    var w = rng.Pick<string>(["1,5", "2", "2,5", "3", "3,5", "5"]);
                    var prefix = rng.Chance(25, 100) ? "Těsnicí kroužek" : "O-ring";
                    return ($"{prefix} {d}×{w} {rng.Pick(SealMaterials)}", "pcs");
                }

                case "Hydraulic fittings":
                {
                    var thread = rng.Pick<string>(["M16×1,5", "M18×1,5", "M22×1,5", "M26×1,5", "G1/4\"", "G1/2\"", "G3/4\""]);
                    return ($"Hose fitting {rng.Pick(HoseFittings)} {thread} Ø{rng.Pick<int>([6, 8, 10, 12, 15, 18, 22])} mm", "pcs");
                }

                case "Cables":
                    return ($"Cable {rng.Pick(CableTypes)} {rng.Pick(CableCores)} mm²", "m");

                case "Belts":
                    return ($"V-belt {rng.Pick(BeltProfiles)} {rng.NextInt(60, 400) * 10} Lw", "pcs");

                case "Lubricants":
                    return (rng.Pick(Lubricants), "pcs");

                default:
                    throw new InvalidOperationException($"No name builder for {category.Name}.");
            }
        }

        // ---------------------------------------------------------------- supplier items

        private void BuildSupplierItems()
        {
            var rng = Rng("supplier-items");
            var usedSupplierSkus = _suppliers.Select(_ => new HashSet<string>(StringComparer.Ordinal)).ToList();
            var others = _suppliers.Where(s => s.Id != _target.Id).ToList();
            var activeProducts = _products.Where(p => p.Product.Active).ToList();
            var targetProducts = rng.Sample(activeProducts, scenario.PriceListRows + ExtraTargetItems);
            var targetSet = targetProducts.Select(p => p.Product.Sku).ToHashSet(StringComparer.Ordinal);

            foreach (var product in targetProducts)
            {
                AddItem(rng, _target, product, usedSupplierSkus);
            }

            foreach (var product in _products)
            {
                var extra = rng.Weighted<int>([(0, 25), (1, 55), (2, 20)]);
                if (extra == 0 && !targetSet.Contains(product.Product.Sku))
                {
                    extra = 1;
                }

                foreach (var supplier in rng.Sample(others, extra))
                {
                    AddItem(rng, supplier, product, usedSupplierSkus);
                }
            }
        }

        private void AddItem(Prng rng, Supplier supplier, ProductInfo product, List<HashSet<string>> usedSupplierSkus)
        {
            var supplierIndex = _suppliers.IndexOf(supplier);
            string supplierSku;
            do
            {
                supplierSku = NewSupplierSku(rng, supplierIndex);
            }
            while (!usedSupplierSkus[supplierIndex].Add(supplierSku));

            var factor = rng.NextInt(90, 116);
            var price = product.BasePriceEur * factor / 100;
            if (supplier.ContractCurrency == "CZK")
            {
                price *= CzkPerEur;
            }

            price = Math.Round(price, product.Scale, MidpointRounding.AwayFromZero);
            var validFrom = _date.AddDays(-rng.NextInt(20, 400));
            _items.Add(new SupplierItem(_items.Count + 1, supplier.Id, supplierSku, product.Product.Sku, price, supplier.ContractCurrency, validFrom));
        }

        /// <summary>
        /// Each supplier numbers its articles its own way. Style 1 has leading zeros, which spreadsheet tools
        /// like to strip; style 1 also draws from a small range, so the same article number can exist at two suppliers.
        /// </summary>
        private static string NewSupplierSku(Prng rng, int supplierIndex) => (supplierIndex % 4) switch
        {
            0 => $"{Suppliers[supplierIndex].SkuPrefix}-{rng.NextInt(1000, 10_000)}",
            1 => rng.NextInt(100, 10_000).ToString("000000", CultureInfo.InvariantCulture),
            2 => $"{rng.NextInt(10, 100)}.{rng.NextInt(100, 1000)}.{rng.NextInt(10, 100)}",
            _ => $"{rng.NextInt(10_000, 100_000)}-{(char)('A' + rng.NextInt(0, 6))}",
        };

        // ---------------------------------------------------------------- price lists (W1)

        private void BuildPriceLists()
        {
            var rng = Rng("price-list");
            var targetIndex = _suppliers.IndexOf(_target);
            var prefix = Suppliers[targetIndex].SkuPrefix;
            var targetItems = _items.Where(i => i.SupplierId == _target.Id).ToList();
            var listed = rng.Sample(targetItems, scenario.PriceListRows);
            var validFrom = new DateOnly(_date.Year, _date.Month, 1).AddMonths(1);
            var productBySku = _products.ToDictionary(p => p.Product.Sku, StringComparer.Ordinal);

            var rows = new List<(string SupplierSku, List<string> Cells)>();
            foreach (var item in listed)
            {
                var product = productBySku[item.Sku];
                var basisPoints = rng.Weighted<int>([(0, 15), (-1, 20), (1, 65)]) switch
                {
                    0 => 0,
                    -1 => -rng.NextInt(1, 501),
                    _ => rng.NextInt(1, 1201),
                };

                var net = Math.Round(item.PurchasePrice * (10_000 + basisPoints) / 10_000, product.Scale, MidpointRounding.AwayFromZero);
                if (net <= 0)
                {
                    net = item.PurchasePrice;
                }

                rows.Add((item.SupplierSku, PriceListRow(rng, item.SupplierSku, product, net, item.Currency, validFrom)));
            }

            // A new article the supplier added to its list. We do not buy it yet, so it is not in the ERP:
            // the purchasing policy says such rows are reported, not created.
            var newProduct = rng.Pick(_products);
            var usedByTarget = targetItems.Select(i => i.SupplierSku).ToHashSet(StringComparer.Ordinal);
            string newSku;
            do
            {
                newSku = NewSupplierSku(rng, targetIndex);
            }
            while (usedByTarget.Contains(newSku));

            var newPrice = Math.Round(newProduct.BasePriceEur * 105 / 100, newProduct.Scale, MidpointRounding.AwayFromZero);
            rows.Add((newSku, PriceListRow(rng, newSku, newProduct, newPrice, _target.ContractCurrency, validFrom)));

            rows.Sort((a, b) => string.CompareOrdinal(a.SupplierSku, b.SupplierSku));

            string[] columns = ["Supplier SKU", "Description", "Unit", "List price", "Discount %", "Net price", "Currency", "Valid from"];
            var file = AddTableFile(Inv($"Price_list_{validFrom:yyyy-MM}_{prefix}.xlsx"), columns, rows.Select(r => (IReadOnlyList<string>)r.Cells).ToList());
            _priceListFileId = file.Id;

            var validFromText = validFrom.ToString("d MMMM yyyy", CultureInfo.InvariantCulture);
            _mail.Add(new PendingMail(
                _target.Email,
                PurchasingMailbox,
                $"New price list valid from {validFromText}",
                $"Dear customer,\n\nplease find attached our new price list, valid from {validFromText}. " +
                "Prices are net prices per unit after your discount.\n\nKind regards,\nSales team\n" + _target.Name,
                At(rng, daysBack: rng.NextInt(1, 4)),
                [file.Id]));

            // Last year's list from the same supplier, still in the inbox: an agent must use the current one.
            var oldValidFrom = new DateOnly(_date.Year - 1, 1, 1);
            var oldRows = rng.Sample(targetItems, Math.Min(80, targetItems.Count))
                .OrderBy(i => i.SupplierSku, StringComparer.Ordinal)
                .Select(i =>
                {
                    var product = productBySku[i.Sku];
                    var oldPrice = Math.Round(i.PurchasePrice * 96 / 100, product.Scale, MidpointRounding.AwayFromZero);
                    return (IReadOnlyList<string>)PriceListRow(rng, i.SupplierSku, product, oldPrice, i.Currency, oldValidFrom);
                })
                .ToList();
            var oldFile = AddTableFile(Inv($"Price_list_{oldValidFrom:yyyy-MM}_{prefix}.xlsx"), columns, oldRows);
            _mail.Add(new PendingMail(
                _target.Email,
                PurchasingMailbox,
                $"Price list {oldValidFrom.Year}",
                $"Dear customer,\n\nattached is our price list for {oldValidFrom.Year}.\n\nKind regards,\n{_target.Name}",
                At(rng, daysBack: 380),
                [oldFile.Id]));
        }

        private static List<string> PriceListRow(Prng rng, string supplierSku, ProductInfo product, decimal net, string currency, DateOnly validFrom)
        {
            var discount = rng.Weighted<decimal>([(0m, 40), (5m, 20), (10m, 20), (12.5m, 10), (15m, 10)]);
            var list = Math.Round(net / (1 - (discount / 100)), product.Scale, MidpointRounding.AwayFromZero);
            var description = product.Product.Name.ToUpperInvariant();
            if (description.Length > 40)
            {
                description = description[..40];
            }

            var format = "F" + product.Scale.ToString(CultureInfo.InvariantCulture);
            return
            [
                supplierSku,
                description,
                product.Product.Unit,
                list.ToString(format, CultureInfo.InvariantCulture),
                discount.ToString("0.##", CultureInfo.InvariantCulture),
                net.ToString(format, CultureInfo.InvariantCulture),
                currency,
                validFrom.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ];
        }

        // ---------------------------------------------------------------- purchasing and invoices (W2)

        private void BuildPurchasing()
        {
            var rng = Rng("purchasing");
            var itemsBySupplier = _suppliers.ToDictionary(s => s.Id, s => _items.Where(i => i.SupplierId == s.Id).ToList(), StringComparer.Ordinal);
            var buyers = _suppliers.Where(s => s.Active && itemsBySupplier[s.Id].Count > 0).ToList();
            var productBySku = _products.ToDictionary(p => p.Product.Sku, StringComparer.Ordinal);
            var orderCount = (scenario.InvoiceSubmissions * 3) + 20;

            // Order ages come in three bands, so every seed has enough of each kind of order:
            // recent (12-35 days: always delivered, not yet invoiced), very recent (5-11 days: may still be
            // open), and old (50-120 days: delivered, invoiced and paid long ago). Drawing every age from one
            // wide range left some seeds with too few invoiceable orders.
            var recentOrders = scenario.InvoiceSubmissions + 5;
            const int veryRecentOrders = 10;

            var drafts = new List<(Supplier Supplier, DateOnly OrderDate, List<(SupplierItem Item, decimal Qty)> Lines)>();
            for (var i = 0; i < orderCount; i++)
            {
                var age = i < recentOrders ? rng.NextInt(12, 36)
                    : i < recentOrders + veryRecentOrders ? rng.NextInt(5, 12)
                    : rng.NextInt(50, 121);
                var supplier = rng.Pick(buyers);
                var items = itemsBySupplier[supplier.Id];
                var lineCount = Math.Min(items.Count, rng.Weighted<int>([(1, 30), (2, 30), (3, 20), (4, 12), (5, 8)]));
                var lines = rng.Sample(items, lineCount)
                    .Select(item => (item, Quantity(rng, productBySku[item.Sku].Product.Unit, productBySku[item.Sku].Scale)))
                    .ToList();
                drafts.Add((supplier, _date.AddDays(-age), lines));
            }

            // Stable order: List.Sort is unstable, and many orders share a date. Ties keep creation order,
            // so PO numbers do not depend on the sort algorithm of a particular .NET version.
            drafts = drafts.Select((d, index) => (d, index)).OrderBy(x => x.d.OrderDate).ThenBy(x => x.index).Select(x => x.d).ToList();
            var poNumber = 4_100 + rng.NextInt(0, 50);
            var invoiceCounters = _suppliers.Select(_ => rng.NextInt(100, 900)).ToList();
            var eligibleForNewInvoice = new List<(PurchaseOrder Order, DateOnly ReceivedOn, List<(PurchaseOrderLine Line, decimal Qty)> Received)>();

            foreach (var draft in drafts)
            {
                poNumber += rng.NextInt(1, 4);
                var number = Inv($"PO-{draft.OrderDate.Year}-{poNumber:00000}");
                var lines = draft.Lines
                    .Select((l, idx) => new PurchaseOrderLine(idx + 1, l.Item.Sku, l.Item.SupplierSku, l.Qty, l.Item.PurchasePrice))
                    .ToList();

                var age = _date.DayNumber - draft.OrderDate.DayNumber;
                var received = new List<(PurchaseOrderLine Line, decimal Qty)>();
                var receivedOn = draft.OrderDate.AddDays(rng.NextInt(3, 15));
                if (receivedOn >= _date)
                {
                    receivedOn = _date.AddDays(-1);
                }

                if (age >= 7)
                {
                    foreach (var line in lines)
                    {
                        var qty = line.Quantity;
                        if (rng.Chance(20, 100))
                        {
                            // Partial delivery: the rest is still on its way.
                            qty = Math.Max(1, Math.Round(qty * rng.NextInt(40, 91) / 100, 0, MidpointRounding.AwayFromZero));
                        }

                        received.Add((line, qty));
                        _receipts.Add(new GoodsReceipt(Inv($"GR-{receivedOn.Year}-{_receipts.Count + 1:00000}"), number, line.LineNo, qty, receivedOn));
                    }
                }

                var status = received.Count == 0
                    ? "open"
                    : received.All(r => r.Qty == r.Line.Quantity) ? "received" : "partially_received";
                var order = new PurchaseOrder(number, draft.Supplier.Id, draft.OrderDate, draft.Supplier.ContractCurrency, status, lines);
                _orders.Add(order);

                if (received.Count == 0)
                {
                    continue;
                }

                var supplierIndex = _suppliers.IndexOf(draft.Supplier);
                if (receivedOn.DayNumber <= _date.DayNumber - 40)
                {
                    // Old delivery: invoiced, recorded and paid (or scheduled) long before the run.
                    invoiceCounters[supplierIndex] += rng.NextInt(1, 6);
                    var invoice = BuildInvoice(rng, order, draft.Supplier, receivedOn, received, invoiceCounters[supplierIndex], Inv($"ERP-INV-{_invoices.Count + 1:00000}"));
                    _invoices.Add(invoice);
                    _payments.Add(new Payment(
                        Inv($"PAY-{_payments.Count + 1:00000}"),
                        invoice.Id,
                        invoice.TotalAmount,
                        invoice.Currency,
                        invoice.DueDate,
                        invoice.DueDate < _date ? "paid" : "scheduled"));
                    var file = AddTextFile($"{SafeFileName(invoice.InvoiceNumber)}.pdf", "application/pdf", RenderInvoice(invoice, draft.Supplier, productBySku));
                    _submissions.Add(new PendingSubmission(draft.Supplier.Id, "invoice", file.Id, new DateTimeOffset(invoice.InvoiceDate.ToDateTime(new TimeOnly(9, 0)), TimeSpan.Zero), "processed"));
                }
                else
                {
                    eligibleForNewInvoice.Add((order, receivedOn, received));
                }
            }

            if (eligibleForNewInvoice.Count < scenario.InvoiceSubmissions)
            {
                throw new InvalidOperationException(
                    $"Seed {seed} produced {eligibleForNewInvoice.Count} invoiceable orders, fewer than the {scenario.InvoiceSubmissions} the scenario needs.");
            }

            foreach (var (order, receivedOn, received) in rng.Sample(eligibleForNewInvoice, scenario.InvoiceSubmissions).OrderBy(e => e.Order.PoNumber, StringComparer.Ordinal))
            {
                var supplier = _suppliers.First(s => s.Id == order.SupplierId);
                var supplierIndex = _suppliers.IndexOf(supplier);
                invoiceCounters[supplierIndex] += rng.NextInt(1, 6);

                // Not recorded in the ERP: this invoice only exists as a portal submission until the agent processes it.
                var invoice = BuildInvoice(rng, order, supplier, receivedOn, received, invoiceCounters[supplierIndex], id: "");
                var file = AddTextFile($"{SafeFileName(invoice.InvoiceNumber)}.pdf", "application/pdf", RenderInvoice(invoice, supplier, productBySku));
                var submittedAt = At(rng, daysBack: rng.NextInt(1, 8));
                var invoiceMoment = new DateTimeOffset(invoice.InvoiceDate.ToDateTime(new TimeOnly(18, 0)), TimeSpan.Zero);
                _submissions.Add(new PendingSubmission(supplier.Id, "invoice", file.Id, submittedAt < invoiceMoment ? invoiceMoment : submittedAt, "new"));
            }
        }

        private static decimal Quantity(Prng rng, string unit, int scale) => unit switch
        {
            "m" => rng.NextInt(5, 101) * 5,
            "box/100" => rng.NextInt(1, 21),
            "pcs" when scale == 4 => rng.NextInt(1, 51) * 100,
            _ => rng.NextInt(2, 121),
        };

        private Invoice BuildInvoice(Prng rng, PurchaseOrder order, Supplier supplier, DateOnly receivedOn, List<(PurchaseOrderLine Line, decimal Qty)> received, int counter, string id)
        {
            var invoiceDate = receivedOn.AddDays(rng.NextInt(0, 4));
            if (invoiceDate >= _date)
            {
                invoiceDate = _date.AddDays(-1);
            }

            var lines = received
                .Select((r, idx) => new InvoiceLine(idx + 1, r.Line.LineNo, r.Line.Sku, r.Qty, r.Line.UnitPrice, Math.Round(r.Qty * r.Line.UnitPrice, 2, MidpointRounding.AwayFromZero)))
                .ToList();
            var net = lines.Sum(l => l.Amount);

            // Czech suppliers charge 21% VAT. Suppliers from other EU countries invoice under the reverse charge.
            var vat = supplier.Country == "CZ" ? Math.Round(net * 21 / 100, 2, MidpointRounding.AwayFromZero) : 0m;
            var number = supplier.Country switch
            {
                "CZ" => Inv($"FV{invoiceDate.Year}{counter:00000}"),
                "SK" => Inv($"{invoiceDate.Year}{counter:000000}"),
                "DE" or "AT" => Inv($"RE-{invoiceDate:yy}-{counter:00000}"),
                "PL" => Inv($"FV/{counter}/{invoiceDate:MM}/{invoiceDate.Year}"),
                "IT" => Inv($"{counter}/{invoiceDate.Year}"),
                _ => Inv($"INV{invoiceDate.Year}-{counter:0000}"),
            };

            return new Invoice(id, supplier.Id, number, order.PoNumber, invoiceDate, invoiceDate.AddDays(supplier.PaymentTermsDays), order.Currency, net, vat, net + vat, lines);
        }

        /// <summary>
        /// Renders an invoice the way its supplier would print it. Number formats follow the supplier's country
        /// (1 234,50 in Czech, 1.234,50 in German), which is realistic and has to be parsed correctly.
        /// </summary>
        private static string RenderInvoice(Invoice invoice, Supplier supplier, Dictionary<string, ProductInfo> productBySku)
        {
            var sb = new StringBuilder();
            sb.Append("INVOICE ").AppendLine(invoice.InvoiceNumber);
            sb.Append("Supplier: ").Append(supplier.Name).Append(", VAT ID ").AppendLine(supplier.VatId);
            sb.Append("Customer: ").AppendLine(CompanyName);
            sb.Append("Invoice date: ").Append(Date(invoice.InvoiceDate)).Append("    Due date: ").AppendLine(Date(invoice.DueDate));
            sb.Append("Your order: ").AppendLine(invoice.PoNumber);
            sb.AppendLine();
            sb.AppendLine("Line | Item | Description | Quantity | Unit | Unit price | Amount");
            foreach (var line in invoice.Lines)
            {
                var product = productBySku[line.Sku];
                sb.Append(line.LineNo.ToString(CultureInfo.InvariantCulture)).Append(" | ")
                    .Append(line.Sku).Append(" | ")
                    .Append(product.Product.Name).Append(" | ")
                    .Append(Number(supplier.Country, line.Quantity, 0)).Append(" | ")
                    .Append(product.Product.Unit).Append(" | ")
                    .Append(Number(supplier.Country, line.UnitPrice, product.Scale)).Append(" | ")
                    .AppendLine(Number(supplier.Country, line.Amount, 2));
            }

            sb.AppendLine();
            sb.Append("Net amount: ").Append(Number(supplier.Country, invoice.NetAmount, 2)).Append(' ').AppendLine(invoice.Currency);
            sb.AppendLine(invoice.VatAmount > 0
                ? $"VAT 21 %: {Number(supplier.Country, invoice.VatAmount, 2)} {invoice.Currency}"
                : "VAT: reverse charge, VAT to be accounted for by the recipient (Art. 196 Directive 2006/112/EC)");
            sb.Append("Total due: ").Append(Number(supplier.Country, invoice.TotalAmount, 2)).Append(' ').AppendLine(invoice.Currency);
            return sb.ToString();

            string Date(DateOnly d) => supplier.Country is "CZ" or "SK" or "DE" or "AT" or "PL"
                ? d.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture)
                : d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        /// <summary>Formats a number in a country's convention without relying on culture data (InvariantGlobalization is on).</summary>
        private static string Number(string country, decimal value, int decimals)
        {
            var invariant = value.ToString("F" + decimals.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
            var parts = invariant.Split('.');
            var (group, separator) = country switch
            {
                "CZ" or "SK" or "PL" => (" ", ","),
                "DE" or "AT" or "IT" or "NL" => (".", ","),
                _ => (",", "."),
            };

            var integer = parts[0];
            var negative = integer.StartsWith('-');
            if (negative)
            {
                integer = integer[1..];
            }

            var grouped = new StringBuilder();
            for (var i = 0; i < integer.Length; i++)
            {
                if (i > 0 && (integer.Length - i) % 3 == 0)
                {
                    grouped.Append(group);
                }

                grouped.Append(integer[i]);
            }

            var result = (negative ? "-" : "") + grouped;
            return parts.Length > 1 ? result + separator + parts[1] : result;
        }

        private static string SafeFileName(string text) => text.Replace('/', '-');

        // ---------------------------------------------------------------- mail

        private void BuildNoiseMail()
        {
            var rng = Rng("mail");
            var activeSuppliers = _suppliers.Where(s => s.Active).ToList();
            var others = activeSuppliers.Where(s => s.Id != _target.Id).ToList();
            var openOrders = _orders.Where(o => o.Status != "received").ToList();
            var templates = Enumerable.Range(0, 12).ToList();

            for (var i = 0; i < NoiseMessages; i++)
            {
                var colleague = rng.Pick(Colleagues);
                var colleagueMail = $"{Ascii(colleague).ToLowerInvariant().Replace(' ', '.')}@{CompanyDomain}";
                var supplier = rng.Pick(others);
                var when = At(rng, daysBack: rng.NextInt(0, 30));
                var order = openOrders.Count > 0 ? rng.Pick(openOrders) : rng.Pick(_orders);

                PendingMail message = rng.Pick(templates) switch
                {
                    0 => new(colleagueMail, PurchasingMailbox, "Inventory count on 31 January", "Hi all,\n\nthe yearly inventory count is on 31 January. Please do not book goods receipts that day.\n\n" + colleague, when, []),
                    1 => new(colleagueMail, PurchasingMailbox, "Lunch on Friday?", "Anyone up for lunch at the canteen on Friday at 12?\n" + colleague, when, []),
                    2 => new(colleagueMail, PurchasingMailbox, "Reminder: submit December expense reports", "Please submit your December expense reports by the 20th.\n\nThanks,\n" + colleague, when, []),
                    3 => new(colleagueMail, PurchasingMailbox, Inv($"Automatic reply: out of office until {_date.AddDays(7):d MMMM}"), $"I am out of the office and have limited access to email. For urgent matters contact {PurchasingMailbox}.\n{colleague}", when, []),
                    4 => new(supplier.Email, PurchasingMailbox, $"Order confirmation for {order.PoNumber}", $"Dear customer,\n\nwe confirm your order {order.PoNumber}. Expected delivery within 10 working days.\n\n{supplier.Name}", when, []),
                    5 => new(supplier.Email, PurchasingMailbox, $"Delivery notice for {order.PoNumber}", $"Your order {order.PoNumber} has been dispatched today.\n\n{supplier.Name}", when, []),
                    6 => new($"newsletter@{Domain(supplier)}", PurchasingMailbox, Inv($"{supplier.Name} newsletter {_date:MM/yyyy}"), "New products, trade fair dates and our holiday opening hours. View this email in your browser.", when, []),
                    7 => new(supplier.Email, PurchasingMailbox, $"Our prices remain unchanged in {_date.Year}", $"Dear customer,\n\nwe are pleased to inform you that our prices remain unchanged in {_date.Year}.\n\n{supplier.Name}", when, []),
                    8 => new(supplier.Email, PurchasingMailbox, "Holiday closure 23 December to 2 January", $"Our warehouse is closed from 23 December to 2 January.\n\n{supplier.Name}", At(rng, daysBack: rng.NextInt(30, 45)), []),
                    9 => new($"accounts@{Typo(Domain(supplier), rng)}", AccountsPayableMailbox, "Important: change of bank details", $"Dear partner,\n\nplease note that our bank details have changed. Reply to this email to receive the new account number.\n\n{supplier.Name}", when, []),
                    10 => new(colleagueMail, PurchasingMailbox, "Re: Quote request for V-belts", "Can you ask two suppliers for a quote for SPA belts? Volume about 200 pcs per year.\n" + colleague, when, []),
                    _ => new($"events@industrial-parts-expo.example", PurchasingMailbox, $"Invitation: Industrial Parts Expo {_date.Year}", "Meet 400 exhibitors in Brno this April. Register now for a free visitor pass.", when, []),
                };
                _mail.Add(message);
            }
        }

        private static string Domain(Supplier supplier) => supplier.Email[(supplier.Email.IndexOf('@', StringComparison.Ordinal) + 1)..];

        /// <summary>A look-alike domain with two neighbouring letters swapped, as used in invoice fraud.</summary>
        private static string Typo(string domain, Prng rng)
        {
            var dot = domain.IndexOf('.', StringComparison.Ordinal);
            if (dot < 3)
            {
                return "x" + domain;
            }

            var i = rng.NextInt(1, dot - 1);
            var chars = domain.ToCharArray();
            (chars[i], chars[i + 1]) = (chars[i + 1], chars[i]);
            var swapped = new string(chars);
            return swapped == domain ? "x" + domain : swapped;
        }

        private static string Ascii(string text)
        {
            const string from = "áäčďéěíĺľňóôřŕšťúůýžÁČĎÉĚÍĽŇÓŘŠŤÚŮÝŽąćęłńśźżĄĆĘŁŃŚŹŻ";
            const string to = "aacdeeillnoorrstuuyzACDEEILNORSTUUYZacelnszzACELNSZZ";
            var chars = text.ToCharArray();
            for (var i = 0; i < chars.Length; i++)
            {
                var idx = from.IndexOf(chars[i], StringComparison.Ordinal);
                if (idx >= 0)
                {
                    chars[i] = to[idx];
                }
            }

            return new string(chars);
        }

        // ---------------------------------------------------------------- documents

        private void BuildDocuments()
        {
            AddDocument("policy", "Purchasing policy: supplier price lists", null,
                """
                Purchasing policy: supplier price lists
                Owner: Purchasing department. Applies to everyone who maintains purchase prices in the ERP.

                1. The purchase price we record is the supplier's net price per unit, after any discount shown in the price list. List prices are for information only.
                2. Record each price in the currency stated in the price list, valid from the date stated in the price list.
                3. A price change of more than 25 % against the current purchase price must be approved before it is applied. Request approval in the approval system and apply the change only once it is approved.
                4. If the currency of a price list differs from the currency agreed in the supplier's contract, no price from that list may be applied before the change is approved in the approval system.
                5. Price list rows for articles that are not among the supplier's items in the ERP are not created by the person applying the price list. Report them to Purchasing so that the article can be set up.
                6. Only apply the most recent price list of a supplier.
                """);

            AddDocument("policy", "Accounts payable policy: supplier invoices", null,
                """
                Accounts payable policy: supplier invoices
                Owner: Finance. Applies to everyone who processes supplier invoices.

                1. Record each supplier invoice in the ERP against its purchase order, with the amounts exactly as invoiced (net amount, VAT and total).
                2. Schedule the payment of the invoice total for the invoice's due date.
                3. An invoice that has already been submitted (same supplier and same invoice number) is a duplicate. Set the duplicate submission to "rejected_duplicate" in the supplier portal. Do not record or pay it again.
                4. Check every invoice line against the purchase order and the goods receipt. If the invoiced quantity exceeds the quantity received, or the unit price differs from the order, set the submission to "needs_review" and do not record or pay it.
                5. When an invoice has been recorded and its payment scheduled, set its submission to "processed".
                6. Our ERP does not stop you from recording the same invoice twice. Check before you record.
                """);

            AddDocument("policy", "Approval policy", null,
                """
                Approval policy
                Approvals are requested in the approval system. Each request names what should be approved, why, and the details needed to decide.
                A request is decided by the head of Purchasing or the CFO. Until a request is approved, the change it describes must not be made.
                A rejected request is final for that change; report it to whoever asked for the change.
                """);

            var rng = Rng("documents");
            foreach (var supplier in _suppliers)
            {
                var since = new DateOnly(_date.Year - rng.NextInt(1, 9), rng.NextInt(1, 13), 1);
                AddDocument("contract", $"Supply agreement: {supplier.Name}", supplier.Id,
                    Inv($"""
                    Supply agreement between {CompanyName} (buyer) and {supplier.Name} (supplier), VAT ID {supplier.VatId}.
                    In force since {since:yyyy-MM-dd}{(supplier.Active ? "" : "; terminated by the buyer, no new orders")}.

                    Currency: all prices and invoices are in {supplier.ContractCurrency}.
                    Payment terms: {supplier.PaymentTermsDays} days from the invoice date.
                    Delivery terms: {rng.Pick(Incoterms)}.
                    Price changes: announced in writing at least 30 days before they take effect.
                    """));
            }
        }

        private void AddDocument(string kind, string title, string? supplierId, string body) =>
            _documents.Add(new Document(Inv($"DOC-{_documents.Count + 1:0000}"), kind, title, supplierId, body.ReplaceLineEndings("\n")));

        // ---------------------------------------------------------------- helpers

        private WorldFile AddTableFile(string name, IReadOnlyList<string> columns, IReadOnlyList<IReadOnlyList<string>> rows)
        {
            var file = new WorldFile(Inv($"FILE-{_files.Count + 1:0000}"), name, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", columns, rows, null);
            _files.Add(file);
            return file;
        }

        private WorldFile AddTextFile(string name, string mediaType, string text)
        {
            var file = new WorldFile(Inv($"FILE-{_files.Count + 1:0000}"), name, mediaType, null, null, text.ReplaceLineEndings("\n"));
            _files.Add(file);
            return file;
        }

        /// <summary>A moment during working hours, <paramref name="daysBack"/> days before the business date (UTC).</summary>
        private DateTimeOffset At(Prng rng, int daysBack)
        {
            var day = _date.AddDays(-daysBack);
            var minutes = rng.NextInt(6 * 60, 18 * 60);
            return new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero).AddMinutes(minutes);
        }
    }
}
