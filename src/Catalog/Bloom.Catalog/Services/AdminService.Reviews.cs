using Bloom.Catalog.Caching;
using Bloom.Catalog.Context;
using Bloom.Catalog.Data;
using Bloom.Catalog.Errors;
using Bloom.Catalog.Validation;
using Bloom.Catalog.V1;
using Bloom.Shared.Caching;
using Bloom.Shared.Paging;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using ReviewRow = Bloom.Catalog.Data.Review;

namespace Bloom.Catalog.Services;

/// <summary>Every review column, as moderators see them.</summary>
internal sealed record AdminReviewRow(
    Guid Id, Guid ProductId, Guid? AccountId, string AuthorDisplay, short Rating, string? Text, string Status, Guid? HiddenBy, string? HiddenReason,
    long Version, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt)
{
    public static AdminReviewRow From(ReviewRow r) => new(
        r.Id, r.ProductId, r.AccountId, r.AuthorDisplay, r.Rating, r.Text, r.Status, r.HiddenBy, r.HiddenReason, r.Version, r.CreatedAt, r.UpdatedAt);
}

/// <summary>Review moderation (08-catalog §6.5): support and admin (plan R7).</summary>
public sealed partial class AdminService
{
    public override async Task<AdminListReviewsResponse> AdminListReviews(AdminListReviewsRequest request, ServerCallContext context)
    {
        Caller.From(context).RequireStaff(Caller.ModerationRoles);
        var size = Inputs.PageSize(request.PageSize, 50, 100);
        var after = Inputs.After(request.PageToken, "admin.reviews"); // a bad token fails before the cache
        if (request.Status != "" && !ReviewStatuses.All.Contains(request.Status))
            throw CatalogErrors.Validation("status", "status must be visible or hidden.");
        Guid? productId = null;
        if (request.ProductId != "")
            productId = Guid.TryParse(request.ProductId, out var parsed) ? parsed : throw CatalogErrors.Validation("product_id", "product_id must be a UUID.");
        var ct = context.CancellationToken;

        async Task<AdminListReviewsResponse> Load()
        {
            var query = db.Reviews.AsNoTracking();
            if (productId is not null) query = query.Where(r => r.ProductId == productId);
            if (request.Status != "") query = query.Where(r => r.Status == request.Status);
            // The leading bound comes first so the index is sought, not scanned past the skipped rows.
            if (after is var (at, id)) query = query.Where(r => r.CreatedAt <= at && (r.CreatedAt < at || r.Id.CompareTo(id) < 0));
            var rows = await query.OrderByDescending(r => r.CreatedAt).ThenByDescending(r => r.Id)
                .Take(size + 1)
                .Select(r => new AdminReviewRow(r.Id, r.ProductId, r.AccountId, r.AuthorDisplay, r.Rating, r.Text, r.Status, r.HiddenBy, r.HiddenReason, r.Version, r.CreatedAt, r.UpdatedAt))
                .ToListAsync(ct);
            var response = new AdminListReviewsResponse();
            response.Items.AddRange(rows.Take(size).Select(ToAdminProto));
            if (rows.Count > size) response.NextPageToken = PageToken.Encode("admin.reviews", rows[size - 1].CreatedAt, rows[size - 1].Id);
            return response;
        }

        return await reads.GetOrLoadFieldAsync("admin_list_reviews", CatalogCache.AdminReviewsKey, ReadCache.Field(request),
            AdminListReviewsResponse.Parser, ReadCache.Shared, Load);
    }

    public override Task<AdminReview> HideReview(ModerateReviewRequest request, ServerCallContext context) => ModerateAsync(request, context, hide: true);

    public override Task<AdminReview> UnhideReview(ModerateReviewRequest request, ServerCallContext context) => ModerateAsync(request, context, hide: false);

    /// <summary>
    /// Hide or unhide, bumping the review version so a stale customer edit conflicts (R21). The row is locked first, so a racing edit sees
    /// the new version and the aggregate delta is computed from the status this call saw.
    /// </summary>
    private async Task<AdminReview> ModerateAsync(ModerateReviewRequest request, ServerCallContext context, bool hide)
    {
        var caller = Caller.From(context).RequireStaff(Caller.ModerationRoles);
        var reason = Inputs.Name(request.Reason, "reason", 500);
        var ct = context.CancellationToken;
        if (!Guid.TryParse(request.Id, out var id)) throw CatalogErrors.NotFoundError("Review");

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var review = (await db.Reviews.FromSql($"SELECT * FROM reviews WHERE id = {id} FOR UPDATE").AsNoTracking().ToListAsync(ct)).SingleOrDefault()
            ?? throw CatalogErrors.NotFoundError("Review");
        var status = hide ? ReviewStatuses.Hidden : ReviewStatuses.Visible;
        if (review.Status == status) return ToAdminProto(AdminReviewRow.From(review)); // nothing to change: no write, no audit (R13)

        var hiddenBy = hide ? caller.UserId : (Guid?)null;
        var hiddenReason = hide ? reason : null;
        review.Version = await concurrent.UpdateVersionedAsync("review", db.Reviews.Where(r => r.Id == id), review.Version,
            s => s.SetProperty(r => r.Status, status).SetProperty(r => r.HiddenBy, hiddenBy).SetProperty(r => r.HiddenReason, hiddenReason), CatalogErrors.NotFound, ct);
        review.Status = status;
        review.HiddenBy = hiddenBy;
        review.HiddenReason = hiddenReason;
        await CustomerService.ChangeRatingAsync(db, invalidation, review.ProductId, hide ? -review.Rating : review.Rating, hide ? -1 : 1, ct);
        audit.Record(caller, hide ? "catalog.review-hidden" : "catalog.review-unhidden", "review", id, new { reason });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        metrics.Review(hide ? "hide" : "unhide");
        return ToAdminProto(AdminReviewRow.From(review));
    }

    private static AdminReview ToAdminProto(AdminReviewRow r) => new()
    {
        Id = r.Id.ToString(), ProductId = r.ProductId.ToString(), Rating = r.Rating, Text = r.Text ?? "", AuthorDisplay = r.AuthorDisplay,
        CreatedAt = Timestamp.FromDateTimeOffset(r.CreatedAt), UpdatedAt = Timestamp.FromDateTimeOffset(r.UpdatedAt), Version = r.Version,
        AccountId = r.AccountId?.ToString() ?? "", Status = r.Status, HiddenBy = r.HiddenBy?.ToString() ?? "", HiddenReason = r.HiddenReason ?? "",
    };
}
