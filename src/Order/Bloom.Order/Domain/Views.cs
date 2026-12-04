using System.Linq.Expressions;
using Bloom.Order.Caching;
using Bloom.Order.Contracts;
using Bloom.Order.Data;
using Bloom.Order.Errors;
using Bloom.Shared.Paging;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;

namespace Bloom.Order.Domain;

internal sealed record CartLineRow(int LineNo, string Kind, Guid SkuId, int? ParentLineNo, int Quantity);

/// <summary>An order as one customer or staff member sees it: every column but the internal flags and the payment link.</summary>
internal sealed record OrderDetailRow(
    Guid Id, string Number, Guid AccountId, string Kind, Guid? LaunchId, string Status, string? CancelReason, ShipToV1 ShipTo, string ShippingOption, string Currency,
    long SubtotalCents, long DiscountCents, long TaxCents, long ShippingCents, long TotalCents, int TaxRateBp, long Version, DateTimeOffset CreatedAt,
    DateTimeOffset? DeadlineAt, DateTimeOffset? DeliveredAt);

internal sealed record OrderLineRow(
    int LineNo, string Kind, Guid SkuId, Guid ProductId, Guid CategoryId, string Name, bool Serialized, int? ParentLineNo, int? CoverageMonths, int Quantity,
    long UnitPriceCents, long DiscountCents, long TaxCents, long PaidCents, int ReturnedQty, long RefundedCents);

internal sealed record StatusChangeRow(string? FromStatus, string ToStatus, string ActorType, Guid? ActorId, string? Reason, DateTimeOffset At);

internal sealed record OrderSummaryRow(Guid Id, string Number, string Kind, string Status, long TotalCents, DateTimeOffset CreatedAt);

/// <summary>A coupon as staff see it, without the normalized code and the update time.</summary>
internal sealed record CouponRow(
    Guid Id, string CodeDisplay, string Type, int Value, string Scope, int UsesCount, bool Active, long Version, DateTimeOffset CreatedAt,
    DateTimeOffset? StartsAt, DateTimeOffset? ExpiresAt, long? MinSpendCents, int? TotalLimit, int? PerCustomerLimit)
{
    public static readonly Expression<Func<Data.Coupon, CouponRow>> Select = c => new(
        c.Id, c.CodeDisplay, c.Type, c.Value, c.Scope, c.UsesCount, c.Active, c.Version, c.CreatedAt, c.StartsAt, c.ExpiresAt, c.MinSpendCents, c.TotalLimit, c.PerCustomerLimit);
}

internal sealed record SettingsRow(long ExpressFeeCents, long Version, Guid? UpdatedBy, DateTimeOffset UpdatedAt)
{
    public static readonly Expression<Func<Data.CheckoutSettings, SettingsRow>> Select = s => new(s.ExpressFeeCents, s.Version, s.UpdatedBy, s.UpdatedAt);
}

/// <summary>Projection-row to proto mapping for the Cart and staff APIs.</summary>
public static class Views
{
    /// <summary>Token tags of the two order lists; the same constant reads and writes a list's token.</summary>
    public const string MyOrdersTag = "orders.mine", SearchOrdersTag = "orders.search";

    /// <summary>
    /// The account's cart with each line's current catalog price and flags (spec §4). Prices are never stored. <c>UNAVAILABLE</c> when the catalog fails;
    /// when inventory fails <c>out_of_stock</c> is left out.
    /// </summary>
    public static async Task<Api.Cart> CartAsync(OrderDbContext db, Upstreams upstreams, Guid accountId, CancellationToken ct) =>
        await PricedCartAsync(upstreams, await LoadCartRowsAsync(db, accountId, ct), ct);

    /// <summary>The database part of the cart (the one that is cached): its version and lines, no prices and no stock.</summary>
    public static async Task<CachedCart> LoadCartRowsAsync(OrderDbContext db, Guid accountId, CancellationToken ct)
    {
        var rows = new CachedCart { Version = await db.Carts.AsNoTracking().Where(c => c.AccountId == accountId).Select(c => c.Version).SingleOrDefaultAsync(ct) };
        var lines = await db.CartLines.AsNoTracking().Where(l => l.AccountId == accountId).OrderBy(l => l.LineNo)
            .Select(l => new CartLineRow(l.LineNo, l.Kind, l.SkuId, l.ParentLineNo, l.Quantity)).ToListAsync(ct);
        rows.Lines.AddRange(lines.Select(l =>
        {
            var line = new CachedCartLine { LineNo = l.LineNo, Kind = l.Kind, SkuId = l.SkuId.ToString("D"), Quantity = l.Quantity };
            if (l.ParentLineNo is { } parent) line.ParentLineNo = parent; // optional fields have no nullable property
            return line;
        }));
        return rows;
    }

    /// <summary>The cart rows with each line's current catalog price and flags; always live (CHK-R18), whether the rows came from the cache or the database.</summary>
    public static async Task<Api.Cart> PricedCartAsync(Upstreams upstreams, CachedCart rows, CancellationToken ct)
    {
        var view = new Api.Cart { Version = rows.Version };
        if (rows.Lines.Count == 0) return view;

        var lines = rows.Lines;
        var pricing = await upstreams.PricingAsync(lines.Select(l => Guid.Parse(l.SkuId)), ct);
        var stock = await upstreams.AvailabilityAsync(lines.Where(l => l.Kind == LineKinds.Product).Select(l => Guid.Parse(l.SkuId)), ct);
        view.Lines.AddRange(lines.Select(l =>
        {
            var skuId = Guid.Parse(l.SkuId);
            pricing.TryGetValue(skuId, out var sku);
            var line = new Api.CartLine
            {
                LineNo = l.LineNo, Kind = l.Kind, SkuId = l.SkuId, Quantity = l.Quantity, Name = sku?.Name ?? "", Available = sku?.Buyable ?? false,
            };
            if (l.HasParentLineNo) line.ParentLineNo = l.ParentLineNo;
            if (sku is { HasPriceCents: true }) line.PriceCents = sku.PriceCents;
            if (stock is not null && l.Kind == LineKinds.Product) line.OutOfStock = stock.GetValueOrDefault(skuId) < l.Quantity;
            return line;
        }));
        return view;
    }

    /// <summary>The one <c>NOT_FOUND</c> of an order that is unknown, hidden or another customer's: the same error for every reason.</summary>
    public static RpcException OrderNotFound() => OrderErrors.NotFound("The order");

    /// <summary>What customers may see of orders: never <c>creating</c> (03-order §6.1), whoever's they are. The one place that rule lives; <see cref="OwnOrders"/> narrows it to one account.</summary>
    public static IQueryable<OrderRow> CustomerOrders(OrderDbContext db) => db.Orders.AsNoTracking().Where(o => o.Status != OrderStatuses.Creating);

    /// <summary>What one customer may see of orders: their own, never <c>creating</c> (03-order §6.1); anything outside it is <c>NOT_FOUND</c>.</summary>
    public static IQueryable<OrderRow> OwnOrders(OrderDbContext db, Guid accountId) => CustomerOrders(db).Where(o => o.AccountId == accountId);

    /// <summary>
    /// The order with its lines and history. <c>NOT_FOUND</c> when <paramref name="scope"/> does not hold it, the same error for every reason. In the customer view (D22) the history drops
    /// <c>actor_id</c> unless it is the order's own account and drops <c>reason</c> on staff rows; the load does not depend on the caller (HLD-ADR-025 S3), so the caller is checked after it.
    /// Support and Admin ask for no customer view and see everything.
    /// </summary>
    public static async Task<Api.Order> OrderAsync(OrderDbContext db, IQueryable<OrderRow> scope, Guid id, CancellationToken ct, bool customerView = false)
    {
        var o = await scope.Where(x => x.Id == id).Select(x => new OrderDetailRow(
            x.Id, x.Number, x.AccountId, x.Kind, x.LaunchId, x.Status, x.CancelReason, x.ShipTo, x.ShippingOption, x.Currency, x.SubtotalCents, x.DiscountCents,
            x.TaxCents, x.ShippingCents, x.TotalCents, x.TaxRateBp, x.Version, x.CreatedAt, x.DeadlineAt, x.DeliveredAt)).SingleOrDefaultAsync(ct)
            ?? throw OrderNotFound();
        var lines = await db.OrderLines.AsNoTracking().Where(l => l.OrderId == id).OrderBy(l => l.LineNo).Select(l => new OrderLineRow(
            l.LineNo, l.Kind, l.SkuId, l.ProductId, l.CategoryId, l.Name, l.Serialized, l.ParentLineNo, l.CoverageMonths, l.Quantity, l.UnitPriceCents,
            l.DiscountCents, l.TaxCents, l.PaidCents, l.ReturnedQty, l.RefundedCents)).ToListAsync(ct);
        var history = await db.OrderStatusHistory.AsNoTracking().Where(h => h.OrderId == id).OrderBy(h => h.Id)
            .Select(h => new StatusChangeRow(h.FromStatus, h.ToStatus, h.ActorType, h.ActorId, h.Reason, h.At)).ToListAsync(ct);
        var view = new Api.Order
        {
            Id = o.Id.ToString("D"), Number = o.Number, AccountId = o.AccountId.ToString("D"), Kind = o.Kind, LaunchId = o.LaunchId?.ToString("D") ?? "", Status = o.Status,
            CancelReason = o.CancelReason ?? "", ShipTo = new Api.ShipTo { Name = o.ShipTo.Name, Lines = { o.ShipTo.Lines }, City = o.ShipTo.City, State = o.ShipTo.State, Zip = o.ShipTo.Zip, Phone = o.ShipTo.Phone },
            ShippingOption = o.ShippingOption, Currency = o.Currency, SubtotalCents = o.SubtotalCents, DiscountCents = o.DiscountCents, TaxCents = o.TaxCents, ShippingCents = o.ShippingCents,
            TotalCents = o.TotalCents, TaxRateBp = o.TaxRateBp, Version = o.Version, CreatedAt = Timestamp.FromDateTimeOffset(o.CreatedAt),
            DeadlineAt = o.DeadlineAt is { } deadline ? Timestamp.FromDateTimeOffset(deadline) : null,
            DeliveredAt = o.DeliveredAt is { } delivered ? Timestamp.FromDateTimeOffset(delivered) : null,
        };
        view.Lines.AddRange(lines.Select(l =>
        {
            var line = new Api.OrderLine
            {
                LineNo = l.LineNo, Kind = l.Kind, SkuId = l.SkuId.ToString("D"), ProductId = l.ProductId.ToString("D"), CategoryId = l.CategoryId.ToString("D"), Name = l.Name,
                Serialized = l.Serialized, Quantity = l.Quantity, UnitPriceCents = l.UnitPriceCents, DiscountCents = l.DiscountCents, TaxCents = l.TaxCents, PaidCents = l.PaidCents,
                ReturnedQty = l.ReturnedQty, RefundedCents = l.RefundedCents,
            };
            if (l.ParentLineNo is { } parent) line.ParentLineNo = parent; // optional fields have no nullable property
            if (l.CoverageMonths is { } months) line.CoverageMonths = months;
            return line;
        }));
        view.History.AddRange(history.Select(h => new Api.StatusChange
        {
            FromStatus = h.FromStatus ?? "", ToStatus = h.ToStatus, ActorType = h.ActorType,
            ActorId = customerView && h.ActorId != o.AccountId ? "" : h.ActorId?.ToString("D") ?? "",
            Reason = customerView && h.ActorType == ActorTypes.Staff ? "" : h.Reason ?? "", At = Timestamp.FromDateTimeOffset(h.At),
        }));
        return view;
    }

    /// <summary>One page of <paramref name="orders"/>, newest first (<c>created_at DESC, id DESC</c>), after the row <paramref name="after"/>; the token carries the last row's key.</summary>
    public static async Task<Api.ListOrdersResponse> OrderPageAsync(IQueryable<OrderRow> orders, (DateTimeOffset At, Guid Id)? after, int size, string tag, CancellationToken ct)
    {
        // The leading bound comes first so the index is sought, not scanned past the skipped rows.
        if (after is var (at, id)) orders = orders.Where(o => o.CreatedAt <= at && (o.CreatedAt < at || o.Id.CompareTo(id) < 0));
        var rows = await orders.OrderByDescending(o => o.CreatedAt).ThenByDescending(o => o.Id).Take(size + 1)
            .Select(o => new OrderSummaryRow(o.Id, o.Number, o.Kind, o.Status, o.TotalCents, o.CreatedAt)).ToListAsync(ct);
        var response = new Api.ListOrdersResponse();
        response.Items.AddRange(rows.Take(size).Select(o => new Api.OrderSummary
        {
            Id = o.Id.ToString("D"), Number = o.Number, Kind = o.Kind, Status = o.Status, TotalCents = o.TotalCents, CreatedAt = Timestamp.FromDateTimeOffset(o.CreatedAt),
        }));
        if (rows.Count > size) response.NextPageToken = PageToken.Encode(tag, rows[size - 1].CreatedAt, rows[size - 1].Id);
        return response;
    }

    internal static Api.Coupon CouponView(CouponRow c, IEnumerable<CouponScopeItem> items)
    {
        var view = new Api.Coupon
        {
            Id = c.Id.ToString("D"), Code = c.CodeDisplay, Type = c.Type, Value = c.Value, Scope = c.Scope, UsesCount = c.UsesCount, Active = c.Active, Version = c.Version,
            CreatedAt = Timestamp.FromDateTimeOffset(c.CreatedAt),
            StartsAt = c.StartsAt is { } starts ? Timestamp.FromDateTimeOffset(starts) : null,
            ExpiresAt = c.ExpiresAt is { } expires ? Timestamp.FromDateTimeOffset(expires) : null,
        };
        view.ScopeItems.AddRange(items.Select(i => new Api.ScopeItem { TargetType = i.TargetType, TargetId = i.TargetId.ToString("D") }));
        if (c.MinSpendCents is { } min) view.MinSpendCents = min; // optional fields have no nullable property
        if (c.TotalLimit is { } total) view.TotalLimit = total;
        if (c.PerCustomerLimit is { } perCustomer) view.PerCustomerLimit = perCustomer;
        return view;
    }

    internal static Api.CheckoutSettings SettingsView(SettingsRow s) => new()
    {
        ExpressFeeCents = s.ExpressFeeCents, Version = s.Version, UpdatedBy = s.UpdatedBy?.ToString("D") ?? "", UpdatedAt = Timestamp.FromDateTimeOffset(s.UpdatedAt),
    };
}
