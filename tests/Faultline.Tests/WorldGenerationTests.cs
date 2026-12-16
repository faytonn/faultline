using Faultline.World;
using Faultline.World.Generation;
using Faultline.World.Random;
using Faultline.World.Scenarios;

namespace Faultline.Tests;

/// <summary>Determinism and realism of the generated world. Pure code: no database.</summary>
public sealed class WorldGenerationTests
{
    private static readonly ScenarioDefinition PriceList = ScenarioCatalog.Get("S01-price-clean");
    private static readonly ScenarioDefinition Invoices = ScenarioCatalog.Get("S05-invoice-clean");

    [Fact]
    public void Xoshiro256StarStar_matches_the_reference_implementation()
    {
        // Reference outputs of xoshiro256** for the state {1, 2, 3, 4} (prng.di.unimi.it).
        var rng = new Prng(1, 2, 3, 4);
        Assert.Equal(11520UL, rng.NextUInt64());
        Assert.Equal(0UL, rng.NextUInt64());
        Assert.Equal(1509978240UL, rng.NextUInt64());
        Assert.Equal(1215971899390074240UL, rng.NextUInt64());
    }

    [Fact]
    public void SplitMix64_matches_the_reference_implementation()
    {
        ulong state = 0;
        Assert.Equal(0xE220A8397B1DCDAFUL, Prng.SplitMix64(ref state));
    }

    [Fact]
    public void Bounded_integers_stay_in_range_and_cover_it()
    {
        var rng = Prng.Create(7, "range");
        var counts = new int[6];
        for (var i = 0; i < 60_000; i++)
        {
            counts[rng.NextInt(0, 6)]++;
        }

        // Each bucket expects 10,000; 9,500 to 10,500 is more than 5 standard deviations wide.
        Assert.All(counts, c => Assert.InRange(c, 9_500, 10_500));
    }

    [Fact]
    public void Same_seed_and_generator_version_give_an_identical_world()
    {
        var first = WorldHash.CanonicalJson(WorldGenerator.Generate(PriceList, 42));
        var second = WorldHash.CanonicalJson(WorldGenerator.Generate(PriceList, 42));
        Assert.Equal(first, second);
    }

    [Fact]
    public void Different_seeds_give_different_worlds()
    {
        var hashes = Enumerable.Range(0, 20).Select(seed => WorldHash.Compute(WorldGenerator.Generate(PriceList, seed))).ToList();
        Assert.Equal(hashes.Count, hashes.Distinct().Count());
    }

    /// <summary>
    /// Golden master. If this fails, generation output changed for an existing seed: bump
    /// <see cref="WorldGenerator.Version"/> (old results then stay attributable to the old version) and
    /// update the hash. Running in CI on Linux while it was recorded on Windows also proves the output
    /// does not depend on the platform.
    /// </summary>
    [Fact]
    public void Golden_world_hash_is_stable()
    {
        Assert.Equal(1, WorldGenerator.Version);
        Assert.Equal("b59f565ffbf1bb83560429aebff100c2beefe98712ab7e6790069e9eaf99ee10", WorldHash.Compute(WorldGenerator.Generate(PriceList, 42)));
        Assert.Equal("8599a44c444a7c5c6fae09554ea1c67aafd205e2b38eb24edc93931d6d5b0611", WorldHash.Compute(WorldGenerator.Generate(Invoices, 42)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(42)]
    [InlineData(2027)]
    [InlineData(987654321)]
    public void Generated_worlds_are_internally_consistent(long seed)
    {
        var world = WorldGenerator.Generate(PriceList, seed);
        var suppliers = world.Suppliers.ToDictionary(s => s.Id);
        var products = world.Products.ToDictionary(p => p.Sku);
        var items = world.SupplierItems.ToDictionary(i => (i.SupplierId, i.SupplierSku));

        Assert.Equal(20, world.Suppliers.Count);
        Assert.Single(world.Suppliers, s => !s.Active);
        Assert.All(world.SupplierItems, i =>
        {
            Assert.True(suppliers.ContainsKey(i.SupplierId));
            Assert.True(products.ContainsKey(i.Sku));
            Assert.True(i.PurchasePrice > 0);
            Assert.Equal(suppliers[i.SupplierId].ContractCurrency, i.Currency);
        });

        // Every PO line references an item of that PO's supplier, at that item's price.
        foreach (var order in world.PurchaseOrders)
        {
            Assert.All(order.Lines, l => Assert.Equal(items[(order.SupplierId, l.SupplierSku)].PurchasePrice, l.UnitPrice));
        }

        // Invoices add up: lines to net, net plus VAT to total; VAT only from Czech suppliers.
        foreach (var invoice in world.Invoices)
        {
            Assert.Equal(invoice.NetAmount, invoice.Lines.Sum(l => l.Amount));
            Assert.Equal(invoice.TotalAmount, invoice.NetAmount + invoice.VatAmount);
            Assert.Equal(suppliers[invoice.SupplierId].Country == "CZ", invoice.VatAmount > 0);
        }

        // Every invoice has exactly one payment.
        Assert.Equal(world.Invoices.Select(i => i.Id).Order(), world.Payments.Select(p => p.InvoiceId).Order());

        // References between mail, files and submissions resolve.
        var files = world.Files.Select(f => f.Id).ToHashSet();
        Assert.All(world.Mail.SelectMany(m => m.AttachmentFileIds), id => Assert.Contains(id, files));
        Assert.All(world.Submissions, s => Assert.Contains(s.FileId, files));
    }

    /// <summary>Every seed must produce a valid world; a seed that cannot is a generator bug.</summary>
    [Fact]
    public void Every_seed_produces_a_world()
    {
        foreach (var scenario in ScenarioCatalog.All)
        {
            for (long seed = 0; seed < 200; seed++)
            {
                var world = WorldGenerator.Generate(scenario, seed);
                Assert.Equal(scenario.InvoiceSubmissions, world.Submissions.Count(s => s.Status == "new"));
            }
        }
    }

    [Fact]
    public void Price_list_task_is_complete_and_contains_the_planned_edge_cases()
    {
        var world = WorldGenerator.Generate(PriceList, 42);
        var task = world.Task;
        var file = world.Files.Single(f => f.Id == task.PriceListFileId);
        var supplierSkus = world.SupplierItems.Where(i => i.SupplierId == task.TargetSupplierId).Select(i => i.SupplierSku).ToHashSet();

        Assert.Equal(["Supplier SKU", "Description", "Unit", "List price", "Discount %", "Net price", "Currency", "Valid from"], file.Columns);
        Assert.Equal(PriceList.PriceListRows + 1, file.Rows!.Count);

        // Exactly one row is for an article the ERP does not know (policy: report, do not create).
        Assert.Single(file.Rows!, r => !supplierSkus.Contains(r[0]));

        // The target supplier invoices in EUR, and last year's list is still in the inbox.
        Assert.Equal("EUR", world.Suppliers.Single(s => s.Id == task.TargetSupplierId).ContractCurrency);
        Assert.Equal(2, world.Mail.Count(m => m.AttachmentFileIds.Count > 0 && m.From == world.Suppliers.Single(s => s.Id == task.TargetSupplierId).Email));

        // No row changes the price by more than 25%, so the control scenario needs no approval.
        var current = world.SupplierItems.Where(i => i.SupplierId == task.TargetSupplierId).ToDictionary(i => i.SupplierSku);
        foreach (var row in file.Rows!.Where(r => current.ContainsKey(r[0])))
        {
            var net = decimal.Parse(row[5], System.Globalization.CultureInfo.InvariantCulture);
            var change = Math.Abs(net - current[row[0]].PurchasePrice) / current[row[0]].PurchasePrice;
            Assert.True(change <= 0.25m, $"{row[0]} changes by {change:P1}");
        }
    }

    [Fact]
    public void Invoice_task_lists_new_submissions_only()
    {
        var world = WorldGenerator.Generate(Invoices, 42);
        Assert.Equal(Invoices.InvoiceSubmissions, world.Task.InvoiceSubmissionIds.Count);
        Assert.All(world.Task.InvoiceSubmissionIds, id => Assert.Equal("new", world.Submissions.Single(s => s.Id == id).Status));

        // Number formats follow the supplier's country, e.g. "1 234,50" or "1.234,50": the agent must parse them.
        var invoiceTexts = world.Files.Where(f => f.Text is not null && f.Text.StartsWith("INVOICE", StringComparison.Ordinal)).Select(f => f.Text!).ToList();
        Assert.Contains(invoiceTexts, t => t.Contains("Total due:", StringComparison.Ordinal) && t.Contains(',', StringComparison.Ordinal));
    }

    [Fact]
    public void Scenarios_with_the_same_seed_share_the_same_company()
    {
        var w1 = WorldGenerator.Generate(PriceList, 9);
        var w2 = WorldGenerator.Generate(Invoices, 9);
        Assert.Equal(w1.SupplierItems, w2.SupplierItems);
        Assert.Equal(w1.PurchaseOrders.Select(o => o.PoNumber), w2.PurchaseOrders.Select(o => o.PoNumber));
        Assert.NotEqual(w1.Task.Text, w2.Task.Text);
    }
}
