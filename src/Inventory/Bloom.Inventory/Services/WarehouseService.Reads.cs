using System.Linq.Expressions;
using Bloom.Inventory.Caching;
using Bloom.Inventory.Context;
using Bloom.Inventory.Data;
using Bloom.Inventory.Domain;
using Bloom.Inventory.Errors;
using Bloom.Inventory.V1;
using Bloom.Shared.Caching;
using Bloom.Shared.Paging;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;

namespace Bloom.Inventory.Services;

internal sealed record LedgerRow(
    Guid Id, Guid SkuId, string EntryType, int DOnHand, int DReserved, int DCommitted, int DReturned, int DDamaged, int DLost, string RefType, Guid RefId, string Actor, DateTimeOffset CreatedAt)
{
    public static readonly Expression<Func<Data.LedgerEntry, LedgerRow>> Select = e => new(e.Id, e.SkuId, e.EntryType, e.DOnHand, e.DReserved, e.DCommitted, e.DReturned, e.DDamaged, e.DLost, e.RefType, e.RefId, e.Actor, e.CreatedAt);
}

internal sealed record SerialRow(string Serial, string? Imei, Guid SkuId, string Status, Guid? RefId, Guid ReceiptId, DateTimeOffset UpdatedAt);

/// <summary>02-inventory §5.1 reads: role first (R7), then validation (R15, R19). No idempotency key and no write transaction.</summary>
public sealed partial class WarehouseService
{
    private const int DefaultPageSize = 50;
    private const int MaxPageSize = 100;

    public override async Task<ListStockLevelsResponse> ListStockLevels(ListStockLevelsRequest request, ServerCallContext context)
    {
        Caller.From(context).RequireStaff(Caller.StockViewers);
        var ct = context.CancellationToken;
        var size = PageSize(request.PageSize);
        var after = After<Guid>(request.PageToken, "stock_levels");
        Guid? productId = request.HasProductId ? Inputs.Id(request.ProductId, "product_id") : null;
        var skuIds = request.SkuIds.Select(id => Inputs.Id(id, "sku_ids")).ToList();
        if (request.HasAvailableAtMost && request.AvailableAtMost < 0) throw InventoryErrors.Validation("available_at_most", "The value must not be negative.");

        var items = db.StockItems.AsNoTracking();
        if (productId is { } product) items = items.Where(s => s.ProductId == product);
        if (skuIds.Count > 0) items = items.Where(s => skuIds.Contains(s.SkuId));
        if (request.HasAvailableAtMost) items = items.Where(s => s.OnHand - s.Reserved <= request.AvailableAtMost);
        var rows = items.Select(s => new
        {
            Item = s,
            Backordered = db.StockAllocations.Where(a => a.SkuId == s.SkuId && a.Status == AllocationStatuses.Backordered).Sum(a => (int?)a.Quantity) ?? 0,
        });
        if (request.HasHasBackorders) rows = rows.Where(r => (r.Backordered > 0) == request.HasBackorders);

        if (after is { } last) rows = rows.Where(r => r.Item.SkuId.CompareTo(last) > 0);

        var page = await rows.OrderBy(r => r.Item.SkuId).Take(size + 1).ToListAsync(ct);
        var response = new ListStockLevelsResponse();
        if (page.Count > size) response.NextPageToken = PageToken.Encode("stock_levels", page[size - 1].Item.SkuId);
        response.Items.AddRange(page.Take(size).Select(r => new StockLevel
        {
            SkuId = r.Item.SkuId.ToString(), ProductId = r.Item.ProductId.ToString(), Serialized = r.Item.Serialized,
            OnHand = r.Item.OnHand, Reserved = r.Item.Reserved, Available = r.Item.OnHand - r.Item.Reserved, Committed = r.Item.Committed,
            Returned = r.Item.Returned, Damaged = r.Item.Damaged, Lost = r.Item.Lost, Backordered = r.Backordered,
            UpdatedAt = Timestamp.FromDateTimeOffset(r.Item.UpdatedAt),
        }));
        return response;
    }

    public override async Task<GetLedgerResponse> GetLedger(GetLedgerRequest request, ServerCallContext context)
    {
        Caller.From(context).RequireStaff(Caller.LedgerReaders);
        var ct = context.CancellationToken;
        var size = PageSize(request.PageSize);
        var after = After<DateTimeOffset, Guid>(request.PageToken, "ledger");
        var skuId = Inputs.Id(request.SkuId, "sku_id");

        var entries = db.StockLedger.AsNoTracking().Where(e => e.SkuId == skuId);
        if (request.From is { } from) entries = entries.Where(e => e.CreatedAt >= from.ToDateTimeOffset());
        if (request.To is { } to) entries = entries.Where(e => e.CreatedAt < to.ToDateTimeOffset());

        if (after is (var at, var id)) entries = entries.Where(e => e.CreatedAt <= at && (e.CreatedAt < at || e.Id.CompareTo(id) < 0)); // leading bound first: Postgres seeks the index

        var page = await entries.OrderByDescending(e => e.CreatedAt).ThenByDescending(e => e.Id).Take(size + 1).Select(LedgerRow.Select).ToListAsync(ct);
        var response = new GetLedgerResponse();
        if (page.Count > size) response.NextPageToken = PageToken.Encode("ledger", page[size - 1].CreatedAt, page[size - 1].Id);
        response.Entries.AddRange(page.Take(size).Select(ToView));
        return response;
    }

    public override async Task<SerialUnitView> GetSerial(GetSerialRequest request, ServerCallContext context)
    {
        Caller.From(context).RequireStaff(Caller.SerialReaders);
        var serial = Inputs.Serial(request.Serial, "serial");
        return await cache.GetOrLoadAsync("get_serial", CacheKeys.Serial(serial), SerialUnitView.Parser, ReadCache.Shared, async () =>
        {
            var unit = await db.SerialUnits.AsNoTracking().Where(u => u.Serial == serial)
                .Select(u => new SerialRow(u.Serial, u.Imei, u.SkuId, u.Status, u.RefId, u.ReceiptId, u.UpdatedAt)).SingleOrDefaultAsync(context.CancellationToken)
                ?? throw InventoryErrors.Error(InventoryErrors.NotFound, "No such serial."); // never cached
            return new SerialUnitView
            {
                Serial = unit.Serial, Imei = unit.Imei ?? "", SkuId = unit.SkuId.ToString(), Status = unit.Status, RefId = unit.RefId?.ToString() ?? "",
                ReceiptId = unit.ReceiptId.ToString(), UpdatedAt = Timestamp.FromDateTimeOffset(unit.UpdatedAt),
            };
        });
    }

    /// <summary>R19: <c>page_size</c> 0 is 50 and at most 100.</summary>
    private static int PageSize(int pageSize) =>
        pageSize is < 0 or > MaxPageSize ? throw InventoryErrors.Validation("page_size", $"The page size is 1 to {MaxPageSize}.") : pageSize == 0 ? DefaultPageSize : pageSize;

    /// <summary>The last row's key a <c>page_token</c> of the list <paramref name="tag"/> carries; null for the first page.</summary>
    private static T1? After<T1>(string token, string tag) where T1 : struct => token == "" ? null : Decode(() => PageToken.Decode<T1>(token, tag));

    private static (T1, T2)? After<T1, T2>(string token, string tag) => token == "" ? null : Decode(() => PageToken.Decode<T1, T2>(token, tag));

    private static T Decode<T>(Func<T> decode)
    {
        try { return decode(); }
        catch (InvalidPageTokenException) { throw InventoryErrors.Validation("page_token", PageToken.InvalidMessage); }
    }

    private static V1.LedgerEntry ToView(LedgerRow e) => new()
    {
        Id = e.Id.ToString(), SkuId = e.SkuId.ToString(), EntryType = e.EntryType,
        DOnHand = e.DOnHand, DReserved = e.DReserved, DCommitted = e.DCommitted, DReturned = e.DReturned, DDamaged = e.DDamaged, DLost = e.DLost,
        RefType = e.RefType, RefId = e.RefId.ToString(), Actor = e.Actor, CreatedAt = Timestamp.FromDateTimeOffset(e.CreatedAt),
    };
}
