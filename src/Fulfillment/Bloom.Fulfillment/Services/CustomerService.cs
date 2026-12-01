using Bloom.Fulfillment.Caching;
using Bloom.Fulfillment.Contracts;
using Bloom.Fulfillment.Context;
using Bloom.Fulfillment.Data;
using Bloom.Fulfillment.Domain;
using Bloom.Fulfillment.Errors;
using Bloom.Fulfillment.V1;
using Bloom.Shared.Caching;
using Bloom.Shared.Idempotency;
using Bloom.Shared.Messaging;
using Bloom.Shared.Paging;
using Bloom.Shared.Persistence;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using ReturnRequest = Bloom.Fulfillment.Data.ReturnRequest;
using ReturnUnit = Bloom.Fulfillment.Data.ReturnUnit;
using Shipment = Bloom.Fulfillment.Data.Shipment;

namespace Bloom.Fulfillment.Services;

/// <summary>05-fulfillment §3 component <c>Customer API</c> (returns). The caller's id is the order's <c>account_id</c>; anything that is not theirs is <c>NOT_FOUND</c> (spec §6).</summary>
public sealed class CustomerService(FulfillmentDbContext db, IdempotencyGuard guard, OutboxWriter outbox, RefundEngine refunds, ReadCache reads, FulfillmentCache cache) : FulfillmentCustomer.FulfillmentCustomerBase
{
    private static readonly TimeSpan ReturnWindow = TimeSpan.FromDays(14); // RET-R01, RET-R15
    private static readonly string[] Open =
        [ReturnStatuses.Requested, ReturnStatuses.LabelIssued, ReturnStatuses.InTransit, ReturnStatuses.Received, ReturnStatuses.Inspected];

    /// <summary>
    /// <b>Idempotency-Key required</b> (D28, 00-reliability §7.4): the guard's one transaction. §6.4 steps 1-5 under the order's <c>order_accounts</c> lock (it serializes the unit counts). A product request gets its units, its <c>return</c> shipment (<c>label_pending</c>) and <c>return-requested</c>.
    /// A plan-only request (WAR-R06) is decided at once, with no label and no inspection: see <see cref="DecidePlansAsync"/>.
    /// </summary>
    public override async Task<V1.ReturnRequest> RequestReturn(RequestReturnRequest request, ServerCallContext context)
    {
        var caller = Caller.From(context).RequireCustomer();
        var orderId = Inputs.Id(request.OrderId, "order_id");
        if (request.Units.Count == 0 || request.Units.Any(u => u.Quantity <= 0) || request.Units.Select(u => u.LineNo).Distinct().Count() != request.Units.Count)
            throw FulfillmentErrors.Validation("units", "Give each line once with a quantity above 0.");
        return await guard.ExecuteAsync(request, context, ct => RequestAsync(caller, orderId, request, ct));
    }

    private async Task<V1.ReturnRequest> RequestAsync(Caller caller, Guid orderId, RequestReturnRequest request, CancellationToken ct)
    {
        var account = await refunds.LockOrderAsync(orderId, ct);
        if (account.AccountId != caller.UserId) throw FulfillmentErrors.NotFound("The order");
        cache.DropReturns(db, caller.UserId); // after the guard's transaction began; a plan-only decision settles through the same transaction
        var now = await db.Database.NowAsync(ct);
        if (account.DeliveredAt is not { } delivered || now > delivered + ReturnWindow)
            throw FulfillmentErrors.Error(FulfillmentErrors.ReturnWindowClosed, "The return window of this order is closed.");

        var lines = await db.OrderLineAccounts.AsNoTracking().Where(l => l.OrderId == orderId).ToDictionaryAsync(l => l.LineNo, ct);
        if (request.Units.Any(u => !lines.ContainsKey(u.LineNo))) throw FulfillmentErrors.Validation("units", "The order has no such line.");
        var plans = request.Units.Count(u => lines[u.LineNo].Kind == LineKinds.WarrantyPlan);
        if (plans > 0 && plans < request.Units.Count) throw FulfillmentErrors.Validation("units", "A request is either plan-only or product-only."); // owner item 2

        var openUnits = await db.ReturnUnits.AsNoTracking()
            .Where(u => db.ReturnRequests.Any(r => r.Id == u.ReturnId && r.OrderId == orderId && Open.Contains(r.Status)))
            .GroupBy(u => u.LineNo).Select(g => new { LineNo = g.Key, Count = g.Count() }).ToDictionaryAsync(g => g.LineNo, g => g.Count, ct);
        foreach (var u in request.Units)
        {
            var line = lines[u.LineNo];
            if (u.Quantity > line.Quantity - line.RefundedUnits - openUnits.GetValueOrDefault(u.LineNo))
                throw FulfillmentErrors.Error(FulfillmentErrors.ReturnQuantityExceeded, $"Line {u.LineNo} has fewer than {u.Quantity} units left to return.");
        }

        var planOnly = plans > 0;
        var returnId = Guid.CreateVersion7();
        Guid? shipmentId = planOnly ? null : Guid.CreateVersion7();
        db.ReturnRequests.Add(new ReturnRequest
        {
            Id = returnId, OrderId = orderId, AccountId = account.AccountId, Status = planOnly ? ReturnStatuses.Decided : ReturnStatuses.Requested, ExpiresAt = now + ReturnWindow,
            ReturnShipmentId = shipmentId, CreatedAt = now, UpdatedAt = now,
        });
        if (!planOnly)
            db.Shipments.Add(new Shipment
            {
                Id = shipmentId!.Value, ReturnRequestId = returnId, OrderId = orderId, Direction = Directions.Return, Service = ShippingOptions.Standard,
                Status = ShipmentStatuses.LabelPending, NextAttemptAt = now, CreatedAt = now,
            });
        var units = new List<ReturnUnit>();
        foreach (var u in request.Units)
            for (var i = 0; i < u.Quantity; i++)
                units.Add(new ReturnUnit { ReturnId = returnId, UnitNo = units.Count + 1, LineNo = u.LineNo });
        db.ReturnUnits.AddRange(units);
        outbox.PublishEvent(FulfillmentMessages.ReturnRequested, new ReturnRequestedV1(orderId, returnId));
        if (planOnly) await DecidePlansAsync(account, returnId, lines, units, now, ct);
        await db.SaveChangesAsync(ct); // the view below reads the rows; the guard commits
        return await Views.ReturnAsync(db, returnId, ct);
    }

    /// <summary>
    /// WAR-R06 (spec §7): every plan unit is refunded at its share (<c>full</c>, no tax rounding) and the coverage on the <b>last</b> device serial by <c>seq</c> that is still open ends.
    /// Fills in the decision and money of the new units, then settles the refund (<see cref="RefundEngine.SettleReturnAsync"/>).
    /// Lock order after the order lock: order_line_accounts (ascending), then warranty_coverages.
    /// </summary>
    private async Task DecidePlansAsync(OrderAccount account, Guid returnId, Dictionary<int, OrderLineAccount> lines, List<ReturnUnit> units, DateTimeOffset now, CancellationToken ct)
    {
        var perLine = new Dictionary<int, (int Units, long Cents)>();
        foreach (var unit in units)
        {
            var (share, tax) = RefundEngine.NextShare(lines[unit.LineNo], perLine);
            (unit.Decision, unit.RefundCents, unit.RefundTaxCents) = (Decisions.Full, share, tax);
            RefundEngine.Add(perLine, unit.LineNo, share);
        }

        var cancelled = new List<Guid>();
        foreach (var (lineNo, (count, _)) in perLine.OrderBy(p => p.Key))
            cancelled.AddRange(await (
                from c in db.WarrantyCoverages.AsNoTracking()
                join s in db.PackTaskSerials.AsNoTracking() on c.Serial equals s.Serial
                where c.OrderId == account.OrderId && c.PlanLineNo == lineNo && (c.Status == CoverageStatuses.Active || c.Status == CoverageStatuses.PendingDelivery)
                    && db.PackTasks.Any(p => p.Id == s.TaskId && p.OrderId == account.OrderId)
                orderby s.Seq descending
                select c.Id).Take(count).ToListAsync(ct));

        await refunds.SettleReturnAsync(account, returnId, perLine, cancelled, now, ct);
    }

    /// <summary>The caller's returns, newest first.</summary>
    public override async Task<ListMyReturnsResponse> ListMyReturns(ListMyReturnsRequest request, ServerCallContext context)
    {
        var caller = Caller.From(context).RequireCustomer();
        var size = Inputs.PageSize(request.PageSize);
        var after = Inputs.After(request.PageToken, "returns.mine"); // a bad token fails before the cache
        var ct = context.CancellationToken;
        return await reads.GetOrLoadFieldAsync("list_my_returns", CacheKeys.MyReturns(caller.UserId), $"{size}:{request.PageToken}", ListMyReturnsResponse.Parser, ReadCache.PerUser, async () =>
        {
            var returns = db.ReturnRequests.AsNoTracking().Where(r => r.AccountId == caller.UserId);
            // The leading bound comes first so the index is sought, not scanned past the skipped rows.
            if (after is var (at, id)) returns = returns.Where(r => r.CreatedAt <= at && (r.CreatedAt < at || r.Id.CompareTo(id) < 0));
            var rows = await returns.OrderByDescending(r => r.CreatedAt).ThenByDescending(r => r.Id).Take(size + 1).Select(ReturnRow.Select).ToListAsync(ct);
            var response = new ListMyReturnsResponse { Items = { await Views.ReturnsAsync(db, [.. rows.Take(size)], ct) } };
            if (rows.Count > size) response.NextPageToken = PageToken.Encode("returns.mine", rows[size - 1].CreatedAt, rows[size - 1].Id);
            return response;
        });
    }

    /// <summary>The coverage of a serial on one of the caller's orders (spec §7).</summary>
    public override async Task<Coverage> GetCoverage(GetCoverageRequest request, ServerCallContext context)
    {
        var caller = Caller.From(context).RequireCustomer();
        var serial = Inputs.Serial(request.Serial, "serial");
        var ct = context.CancellationToken;
        var now = default(DateTimeOffset); // the database's now() of the load that fills the entry
        var cached = await reads.GetOrLoadAsync("get_coverage", CacheKeys.CustomerCoverage(serial), CachedCoverage.Parser, c => Views.CoverageTtl(c.Coverage, now, ReadCache.PerUser), async () =>
        {
            var (coverage, accountId, dbNow) = await Views.LoadCoverageAsync(db, serial, ct);
            now = dbNow;
            return new CachedCoverage { Coverage = coverage, AccountId = accountId?.ToString("D") ?? "" };
        });
        // The key is the serial's, not the caller's: a hit is checked against the caller, and anything else is the same NOT_FOUND as a miss.
        return cached.AccountId == caller.UserId.ToString("D") ? cached.Coverage : throw Views.CoverageNotFound();
    }
}
