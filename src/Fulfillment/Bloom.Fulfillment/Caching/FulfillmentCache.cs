using Bloom.Fulfillment.Data;
using Bloom.Shared.Caching;
using Microsoft.EntityFrameworkCore;

namespace Bloom.Fulfillment.Caching;

/// <summary>What each writer drops. Every method queues the delete for after the commit of the caller's transaction, so call it after <c>BeginTransactionAsync</c>.</summary>
public sealed class FulfillmentCache(ReadCache cache)
{
    /// <summary>The customer's own list and the staff list of returns.</summary>
    public void DropReturns(FulfillmentDbContext db, Guid accountId) => cache.DeleteAfterCommit(db, CacheKeys.MyReturns(accountId), CacheKeys.Returns);

    /// <summary>For a writer that only knows the return's id: its owner is read inside the writer's transaction.</summary>
    public async Task DropReturnAsync(FulfillmentDbContext db, Guid returnRequestId, CancellationToken ct) =>
        DropReturns(db, await db.ReturnRequests.AsNoTracking().Where(r => r.Id == returnRequestId).Select(r => r.AccountId).SingleAsync(ct));

    public void DropCoverage(FulfillmentDbContext db, IEnumerable<string> serials) => cache.DeleteAfterCommit(db, CacheKeys.Coverage(serials));

    public void DropPackTasks(FulfillmentDbContext db) => cache.DeleteAfterCommit(db, CacheKeys.PackTasks);

    public void DropFailures(FulfillmentDbContext db) => cache.DeleteAfterCommit(db, CacheKeys.DeliveryFailures);
}
