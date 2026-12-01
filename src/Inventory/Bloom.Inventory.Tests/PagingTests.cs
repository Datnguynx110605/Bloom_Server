using Bloom.Inventory.Data;
using Bloom.Shared.Paging;
using Microsoft.EntityFrameworkCore;

namespace Bloom.Inventory.Tests;

/// <summary>Cursor paging of <c>ListStockLevels</c> and <c>GetLedger</c> on the shared page token codec (spec 2026-12-01-cursor-pagination).</summary>
public class PagingTests(Containers containers)
{
    private const string Base = "/api/admin/inventory";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset At = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static async Task SeedStockAsync(TestInventory t, int count)
    {
        await using var db = t.NewDb();
        for (var i = 0; i < count; i++)
            db.StockItems.Add(new StockItem { SkuId = Guid.NewGuid(), ProductId = Guid.NewGuid(), OnHand = 5, UpdatedAt = At });
        await db.SaveChangesAsync(Ct);
    }

    /// <summary>Inserts <paramref name="count"/> ledger rows of <paramref name="sku"/>; <paramref name="step"/> zero gives every one the same <c>created_at</c>.</summary>
    private static async Task SeedLedgerAsync(TestInventory t, Guid sku, int count, TimeSpan step = default)
    {
        await using var db = t.NewDb();
        for (var i = 0; i < count; i++)
            db.StockLedger.Add(new LedgerEntry
            {
                Id = Guid.NewGuid(),
                SkuId = sku,
                EntryType = "received",
                DOnHand = 1,
                RefType = "receipt",
                RefId = Guid.NewGuid(),
                Actor = "test",
                CreatedAt = At + step * i,
            });
        await db.SaveChangesAsync(Ct);
    }

    private static async Task<(List<string> Ids, string Next)> GetPageAsync(TestInventory t, string path, string listField, string idField, int size, string token, string query = "")
    {
        using var response = await t.SendAsync(HttpMethod.Get, $"{Base}{path}?pageSize={size}&pageToken={Uri.EscapeDataString(token)}{query}", caller: TestCaller.Staff("warehouse"));
        var body = await response.OkJsonAsync();
        return ([.. body.GetProperty(listField).EnumerateArray().Select(i => i.GetProperty(idField).GetString()!)],
            body.TryGetProperty("nextPageToken", out var next) ? next.GetString()! : "");
    }

    /// <summary>Follows <c>nextPageToken</c> to the end; returns the ids seen and the page sizes.</summary>
    private static async Task<(List<string> Ids, List<int> Sizes)> WalkAsync(TestInventory t, string path, string listField, string idField, int size, string query = "")
    {
        List<string> ids = [];
        List<int> sizes = [];
        var token = "";
        do
        {
            var (page, next) = await GetPageAsync(t, path, listField, idField, size, token, query);
            ids.AddRange(page);
            sizes.Add(page.Count);
            token = next;
        } while (token != "" && sizes.Count < 20); // a loop that never ends fails on the counts instead of hanging
        return (ids, sizes);
    }

    private static List<string> AsIds(IEnumerable<Guid> ids) => [.. ids.Select(id => id.ToString("D"))];

    [Fact]
    public async Task Stock_levels_walk_in_sku_order()
    {
        await using var t = await TestInventory.StartAsync(containers);
        await SeedStockAsync(t, 5);

        var (ids, sizes) = await WalkAsync(t, "/stock", "items", "skuId", 2);

        await using var db = t.NewDb();
        var ordered = await db.StockItems.OrderBy(s => s.SkuId).Select(s => s.SkuId).ToListAsync(Ct);
        Assert.Equal([2, 2, 1], sizes);
        Assert.Equal(AsIds(ordered), ids);
        Assert.Equal(5, ids.Distinct().Count());

        // the filter applies on every page of the walk
        Guid[] backordered = [ordered[0], ordered[2], ordered[4]];
        foreach (var sku in backordered) await Seed.BackorderAsync(t, sku, 1, At);
        var (filtered, filteredSizes) = await WalkAsync(t, "/stock", "items", "skuId", 2, "&hasBackorders=true");
        Assert.Equal([2, 1], filteredSizes);
        Assert.Equal(AsIds(backordered), filtered);
    }

    [Fact]
    public async Task Ledger_ties_on_created_at_split_across_pages_without_gap_or_repeat()
    {
        await using var t = await TestInventory.StartAsync(containers);
        var sku = Guid.NewGuid();
        await SeedLedgerAsync(t, sku, 5);

        var (ids, sizes) = await WalkAsync(t, $"/ledger/{sku}", "entries", "id", 2);

        await using var db = t.NewDb();
        Assert.Equal([2, 2, 1], sizes);
        Assert.Equal(AsIds(await db.StockLedger.Where(e => e.SkuId == sku).OrderByDescending(e => e.CreatedAt).ThenByDescending(e => e.Id).Select(e => e.Id).ToListAsync(Ct)), ids);
        Assert.Equal(5, ids.Distinct().Count());
    }

    [Fact]
    public async Task Ledger_from_to_window_pages()
    {
        await using var t = await TestInventory.StartAsync(containers);
        var sku = Guid.NewGuid();
        await SeedLedgerAsync(t, sku, 7, TimeSpan.FromMinutes(1)); // minutes 0..6; the window is [2, 6): 2, 3, 4, 5
        static string Time(DateTimeOffset time) => Uri.EscapeDataString(time.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"));

        var (ids, sizes) = await WalkAsync(t, $"/ledger/{sku}", "entries", "id", 3, $"&from={Time(At.AddMinutes(2))}&to={Time(At.AddMinutes(6))}");

        await using var db = t.NewDb();
        Assert.Equal([3, 1], sizes);
        Assert.Equal(AsIds(await db.StockLedger.Where(e => e.CreatedAt >= At.AddMinutes(2) && e.CreatedAt < At.AddMinutes(6)).OrderByDescending(e => e.CreatedAt).Select(e => e.Id).ToListAsync(Ct)), ids);
    }

    [Fact]
    public async Task Token_of_another_list_is_refused()
    {
        await using var t = await TestInventory.StartAsync(containers);
        var sku = Guid.NewGuid();
        await SeedLedgerAsync(t, sku, 3, TimeSpan.FromMinutes(1));
        var (_, ledgerToken) = await GetPageAsync(t, $"/ledger/{sku}", "entries", "id", 1, "");
        Assert.NotEqual("", ledgerToken);

        await AssertBadTokenAsync(t, "/stock", ledgerToken);
        await AssertBadTokenAsync(t, "/stock", "!!!");
        await AssertBadTokenAsync(t, $"/ledger/{sku}", "!!!");
        await AssertBadTokenAsync(t, $"/ledger/{sku}", PageToken.Encode("stock_levels", sku));
    }

    private static async Task AssertBadTokenAsync(TestInventory t, string path, string token)
    {
        using var response = await t.SendAsync(HttpMethod.Get, $"{Base}{path}?pageToken={Uri.EscapeDataString(token)}", caller: TestCaller.Staff("warehouse"));
        await response.ExpectValidationAsync("page_token");
        Assert.Contains(PageToken.InvalidMessage, await response.Content.ReadAsStringAsync(Ct));
    }
}
