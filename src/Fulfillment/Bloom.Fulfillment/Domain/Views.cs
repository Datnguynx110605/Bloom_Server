using System.Linq.Expressions;
using Bloom.Fulfillment.Data;
using Bloom.Shared.Persistence;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;

namespace Bloom.Fulfillment.Domain;

internal sealed record PackTaskRow(Guid Id, Guid OrderId, Guid RefId, string Kind, string Status, string? ShippingOption, long Version, DateTimeOffset CreatedAt)
{
    public static readonly Expression<Func<Data.PackTask, PackTaskRow>> Select = t => new(t.Id, t.OrderId, t.RefId, t.Kind, t.Status, t.ShippingOption, t.Version, t.CreatedAt);
}

internal sealed record PackLineRow(Guid TaskId, int LineNo, string Kind, Guid SkuId, Guid ProductId, bool Serialized, int Quantity, int? ParentLineNo, int? CoverageMonths);

internal sealed record ScannedSerialRow(Guid TaskId, int LineNo, string Serial, int Seq);

internal sealed record ReturnRow(Guid Id, Guid OrderId, string Status, DateTimeOffset ExpiresAt, Guid? ReturnShipmentId, long Version, DateTimeOffset CreatedAt)
{
    public static readonly Expression<Func<Data.ReturnRequest, ReturnRow>> Select = r => new(r.Id, r.OrderId, r.Status, r.ExpiresAt, r.ReturnShipmentId, r.Version, r.CreatedAt);
}

internal sealed record ReturnUnitRow(
    Guid ReturnId, int UnitNo, int LineNo, string? ReceivedSerial, string? InspectionResult, string? InspectionNotes, string? Decision, long RefundCents, long RefundTaxCents);

internal sealed record FailureRow(Guid ShipmentId, string Kind, string Status, string? PreviousStatus, Guid? ReshipId, DateTimeOffset CreatedAt)
{
    public static readonly Expression<Func<Data.DeliveryFailure, FailureRow>> Select = f => new(f.ShipmentId, f.Kind, f.Status, f.PreviousStatus, f.ReshipId, f.CreatedAt);
}

/// <summary>What an <c>UPDATE return_requests … RETURNING</c> hands back: the order for the events, the owner for the cache.</summary>
internal sealed class ReturnOwner
{
    public Guid OrderId { get; set; }
    public Guid AccountId { get; set; }
}

internal sealed record CoverageRow(string Serial, Guid OrderId, string Status, int CoverageMonths, DateTimeOffset? StartsAt, DateTimeOffset? EndsAt, Guid? AccountId);

/// <summary>Projection-row (and, for shipments, entity) to proto mapping for the Warehouse, Support and Customer APIs.</summary>
public static class Views
{
    public static async Task<V1.PackTask> PackTaskAsync(FulfillmentDbContext db, Guid taskId, CancellationToken ct) =>
        (await PackTasksAsync(db, await db.PackTasks.AsNoTracking().Where(p => p.Id == taskId).Select(PackTaskRow.Select).ToListAsync(ct), ct)).Single();

    /// <summary>The tasks with their lines (by <c>line_no</c>) and scanned serials (by <c>seq</c>), in the order given; two queries for the whole page.</summary>
    internal static async Task<List<V1.PackTask>> PackTasksAsync(FulfillmentDbContext db, IReadOnlyList<PackTaskRow> tasks, CancellationToken ct)
    {
        var ids = tasks.Select(t => t.Id).ToList();
        var lines = (await db.PackTaskLines.AsNoTracking().Where(l => ids.Contains(l.TaskId)).OrderBy(l => l.LineNo)
            .Select(l => new PackLineRow(l.TaskId, l.LineNo, l.Kind, l.SkuId, l.ProductId, l.Serialized, l.Quantity, l.ParentLineNo, l.CoverageMonths)).ToListAsync(ct)).ToLookup(l => l.TaskId);
        var serials = (await db.PackTaskSerials.AsNoTracking().Where(s => ids.Contains(s.TaskId)).OrderBy(s => s.Seq)
            .Select(s => new ScannedSerialRow(s.TaskId, s.LineNo, s.Serial, s.Seq)).ToListAsync(ct)).ToLookup(s => s.TaskId);
        return tasks.Select(t =>
        {
            var view = new V1.PackTask
            {
                Id = t.Id.ToString(), OrderId = t.OrderId.ToString(), RefId = t.RefId.ToString(), Kind = t.Kind, Status = t.Status,
                ShippingOption = t.ShippingOption ?? "", Version = t.Version, CreatedAt = Timestamp.FromDateTimeOffset(t.CreatedAt),
            };
            view.Lines.AddRange(lines[t.Id].Select(l =>
            {
                var line = new V1.PackTaskLine
                {
                    LineNo = l.LineNo, Kind = l.Kind, SkuId = l.SkuId.ToString(), ProductId = l.ProductId.ToString(), Serialized = l.Serialized, Quantity = l.Quantity,
                };
                if (l.ParentLineNo is { } parent) line.ParentLineNo = parent; // optional fields have no nullable property
                if (l.CoverageMonths is { } months) line.CoverageMonths = months;
                return line;
            }));
            view.Serials.AddRange(serials[t.Id].Select(s => new V1.ScannedSerial { LineNo = s.LineNo, Serial = s.Serial, Seq = s.Seq }));
            return view;
        }).ToList();
    }

    public static V1.Shipment Shipment(Data.Shipment s) => new()
    {
        Id = s.Id.ToString(), OrderId = s.OrderId.ToString(), Direction = s.Direction, Service = s.Service, Status = s.Status,
        TrackingNumber = s.TrackingNumber ?? "", LabelUrl = s.LabelUrl ?? "", Version = s.Version,
    };

    /// <summary>The returns with their units (by <c>unit_no</c>) and label URLs, in the order given; two queries for the whole page.</summary>
    internal static async Task<List<V1.ReturnRequest>> ReturnsAsync(FulfillmentDbContext db, IReadOnlyList<ReturnRow> returns, CancellationToken ct)
    {
        var ids = returns.Select(r => r.Id).ToList();
        var shipmentIds = returns.Select(r => r.ReturnShipmentId).OfType<Guid>().ToList();
        var units = (await db.ReturnUnits.AsNoTracking().Where(u => ids.Contains(u.ReturnId)).OrderBy(u => u.UnitNo)
            .Select(u => new ReturnUnitRow(u.ReturnId, u.UnitNo, u.LineNo, u.ReceivedSerial, u.InspectionResult, u.InspectionNotes, u.Decision, u.RefundCents, u.RefundTaxCents)).ToListAsync(ct)).ToLookup(u => u.ReturnId);
        var labels = await db.Shipments.AsNoTracking().Where(s => shipmentIds.Contains(s.Id)).Select(s => new { s.Id, s.LabelUrl }).ToDictionaryAsync(s => s.Id, s => s.LabelUrl, ct);
        return returns.Select(r =>
        {
            var view = new V1.ReturnRequest
            {
                Id = r.Id.ToString(), OrderId = r.OrderId.ToString(), Status = r.Status, ExpiresAt = Timestamp.FromDateTimeOffset(r.ExpiresAt),
                LabelUrl = (r.ReturnShipmentId is { } sid ? labels.GetValueOrDefault(sid) : null) ?? "", Version = r.Version, CreatedAt = Timestamp.FromDateTimeOffset(r.CreatedAt),
            };
            view.Units.AddRange(units[r.Id].Select(u => new V1.ReturnUnit
            {
                UnitNo = u.UnitNo, LineNo = u.LineNo, ReceivedSerial = u.ReceivedSerial ?? "", InspectionResult = u.InspectionResult ?? "", InspectionNotes = u.InspectionNotes ?? "",
                Decision = u.Decision ?? "", RefundCents = u.RefundCents, RefundTaxCents = u.RefundTaxCents,
            }));
            return view;
        }).ToList();
    }

    public static async Task<V1.ReturnRequest> ReturnAsync(FulfillmentDbContext db, Guid returnId, CancellationToken ct) =>
        (await ReturnsAsync(db, await db.ReturnRequests.AsNoTracking().Where(r => r.Id == returnId).Select(ReturnRow.Select).ToListAsync(ct), ct)).Single();

    /// <summary>The failures with the order of their shipment, in the order given; one extra query for the page.</summary>
    internal static async Task<List<V1.DeliveryFailure>> FailuresAsync(FulfillmentDbContext db, IReadOnlyList<FailureRow> failures, CancellationToken ct)
    {
        var ids = failures.Select(f => f.ShipmentId).ToList();
        var orders = await db.Shipments.AsNoTracking().Where(s => ids.Contains(s.Id)).Select(s => new { s.Id, s.OrderId }).ToDictionaryAsync(s => s.Id, s => s.OrderId, ct);
        return failures.Select(f => new V1.DeliveryFailure
        {
            ShipmentId = f.ShipmentId.ToString(), OrderId = orders[f.ShipmentId].ToString(), Kind = f.Kind, Status = f.Status, PreviousStatus = f.PreviousStatus ?? "",
            ReshipId = f.ReshipId?.ToString() ?? "", CreatedAt = Timestamp.FromDateTimeOffset(f.CreatedAt),
        }).ToList();
    }

    public static async Task<V1.DeliveryFailure> FailureAsync(FulfillmentDbContext db, Guid shipmentId, CancellationToken ct) =>
        (await FailuresAsync(db, await db.DeliveryFailures.AsNoTracking().Where(f => f.ShipmentId == shipmentId).Select(FailureRow.Select).ToListAsync(ct), ct)).Single();

    /// <summary>The one <c>NOT_FOUND</c> of a coverage that is unknown or another customer's: the same error for every reason (Review Focus 4).</summary>
    public static RpcException CoverageNotFound() => Errors.FulfillmentErrors.NotFound("The coverage");

    /// <summary>
    /// The open coverage of the serial, else its newest cancelled one, as staff see it, with the account of its order and the database's <c>now()</c> the status was computed with.
    /// The caller checks the account: a miss is <c>NOT_FOUND</c>. D30: an <c>active</c> coverage whose <c>ends_at</c> has passed reads <c>expired</c>; nothing stored changes.
    /// </summary>
    public static async Task<(V1.Coverage Coverage, Guid? AccountId, DateTimeOffset Now)> LoadCoverageAsync(FulfillmentDbContext db, string serial, CancellationToken ct)
    {
        var c = await db.WarrantyCoverages.AsNoTracking().Where(c => c.Serial == serial)
            .OrderBy(c => c.Status == CoverageStatuses.Cancelled ? 1 : 0).ThenByDescending(c => c.Id)
            .Select(c => new CoverageRow(c.Serial, c.OrderId, c.Status, c.CoverageMonths, c.StartsAt, c.EndsAt,
                db.OrderAccounts.Where(a => a.OrderId == c.OrderId).Select(a => (Guid?)a.AccountId).FirstOrDefault())).FirstOrDefaultAsync(ct)
            ?? throw CoverageNotFound();
        var now = await db.Database.NowAsync(ct);
        return (new V1.Coverage
        {
            Serial = c.Serial, OrderId = c.OrderId.ToString(),
            Status = c.Status == CoverageStatuses.Active && c.EndsAt <= now ? CoverageStatuses.Expired : c.Status, CoverageMonths = c.CoverageMonths,
            StartsAt = c.StartsAt is { } s ? Timestamp.FromDateTimeOffset(s) : null, EndsAt = c.EndsAt is { } e ? Timestamp.FromDateTimeOffset(e) : null,
        }, c.AccountId, now);
    }

    /// <summary>How long a coverage may stay cached: <paramref name="ttl"/>, but an <c>active</c> one never past its <c>ends_at</c> (that moment is when its status turns <c>expired</c>).</summary>
    public static TimeSpan CoverageTtl(V1.Coverage coverage, DateTimeOffset now, TimeSpan ttl) =>
        coverage.Status == CoverageStatuses.Active && coverage.EndsAt is not null ? TimeSpan.FromTicks(Math.Min(ttl.Ticks, (coverage.EndsAt.ToDateTimeOffset() - now).Ticks)) : ttl;
}
