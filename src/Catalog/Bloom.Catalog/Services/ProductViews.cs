using Bloom.Catalog.Data;
using Bloom.Catalog.Domain;
using Bloom.Catalog.Storage;
using Bloom.Catalog.V1;
using Google.Protobuf.WellKnownTypes;
using Microsoft.EntityFrameworkCore;
using Image = Bloom.Catalog.V1.Image;

namespace Bloom.Catalog.Services;

/// <summary>The product columns the public page reads, plus the three the visibility rule reads.</summary>
internal sealed record PublicProductRow(
    Guid Id, string Slug, string Name, Guid CategoryId, string DescriptionHtml, int RatingSum, int RatingCount, DateTimeOffset? PublishedAt,
    long? MinPriceCents, Guid? LaunchId, string? LaunchStage, string Specs, string Kind, string Status);

internal sealed record PublicSkuRow(Guid Id, string Code, long PriceCents);

/// <summary>An image as the public page and the admin views show it (the public page leaves <c>Status</c> out of the proto).</summary>
internal sealed record ImageRow(Guid Id, string StorageKey, string? AltText, Guid? SkuId, int Position, string Status)
{
    public static ImageRow From(ProductImage i) => new(i.Id, i.StorageKey, i.AltText, i.SkuId, i.Position, i.Status);
}

/// <summary>A warranty plan and one of its SKUs.</summary>
internal sealed record PlanRow(Guid ProductId, string Name, int CoverageMonths, string Status, Guid SkuId, long PriceCents, bool SkuActive);

/// <summary>Builds the public <see cref="ProductView"/> from Postgres (08-catalog §4, plan R11).</summary>
public sealed class ProductViews(CatalogDbContext db, ImageStore imageStore)
{
    /// <returns>Null when the product doesn't exist or isn't publicly visible (a draft, an archived product, a launch draft, a plan).</returns>
    public async Task<ProductView?> LoadPublicAsync(Guid id, CancellationToken ct = default)
    {
        var p = await db.Products.AsNoTracking().Where(x => x.Id == id).Select(x => new PublicProductRow(
            x.Id, x.Slug, x.Name, x.CategoryId, x.DescriptionHtml, x.RatingSum, x.RatingCount, x.PublishedAt,
            x.MinPriceCents, x.LaunchId, x.LaunchStage, x.Specs, x.Kind, x.Status)).SingleOrDefaultAsync(ct);
        if (p is null || !Visibility.IsPublic(p.Kind, p.LaunchStage, p.Status)) return null;

        var (options, valueIds) = await ProductOptions.LoadAsync(db, id, ct);
        var skus = await db.Skus.AsNoTracking().Where(s => s.ProductId == id && s.Active).OrderBy(s => s.Id)
            .Select(s => new PublicSkuRow(s.Id, s.Code, s.PriceCents)).ToListAsync(ct);
        var images = await db.ProductImages.AsNoTracking()
            .Where(i => i.ProductId == id && i.Status == ImageStatuses.Ready && (i.SkuId == null || db.Skus.Any(s => s.Id == i.SkuId && s.Active))).OrderBy(i => i.Position).ThenBy(i => i.Id)
            .Select(i => new ImageRow(i.Id, i.StorageKey, i.AltText, i.SkuId, i.Position, i.Status)).ToListAsync(ct);
        var plans = await (from e in db.PlanEligibilities.AsNoTracking()
                           where e.EligibleProductId == id
                           join plan in db.Products.AsNoTracking() on e.PlanProductId equals plan.Id
                           join sku in db.Skus.AsNoTracking() on plan.Id equals sku.ProductId
                           orderby plan.Name, plan.Id
                           select new PlanRow(plan.Id, plan.Name, plan.CoverageMonths, plan.Status, sku.Id, sku.PriceCents, sku.Active)).ToListAsync(ct);

        var view = new ProductView
        {
            Id = p.Id.ToString(), Slug = p.Slug, Name = p.Name, CategoryId = p.CategoryId.ToString(), DescriptionHtml = p.DescriptionHtml,
            RatingAverage = p.RatingCount == 0 ? 0 : (double)p.RatingSum / p.RatingCount, RatingCount = p.RatingCount,
        };
        if (p.PublishedAt is { } publishedAt) view.PublishedAt = Timestamp.FromDateTimeOffset(publishedAt);
        if (p.MinPriceCents is { } min) view.MinPriceCents = min;
        if (p.LaunchStage is { } stage) view.Launch = new V1.Launch { LaunchId = p.LaunchId?.ToString() ?? "", Stage = stage };
        view.Specs.AddRange(ProductSpecs.ToProto(p.Specs));
        view.Options.AddRange(options);
        view.Skus.AddRange(skus.Select(s => new PublicSku
        {
            Id = s.Id.ToString(), Code = s.Code, PriceCents = s.PriceCents,
            OptionValueIds = { valueIds.GetValueOrDefault(s.Id, []).Select(v => v.ToString()) },
        }));
        view.Images.AddRange(images.Select(i => new Image
        {
            Id = i.Id.ToString(), Url = imageStore.PublicUrl(i.StorageKey), AltText = i.AltText ?? "", SkuId = i.SkuId?.ToString() ?? "", Position = i.Position,
        }));
        view.WarrantyPlans.AddRange(plans.Where(x => Visibility.IsShownPlan(x.Status, x.SkuActive)).Select(x => new WarrantyPlan
        {
            ProductId = x.ProductId.ToString(), Name = x.Name, CoverageMonths = x.CoverageMonths, SkuId = x.SkuId.ToString(), PriceCents = x.PriceCents,
        }));
        return view;
    }
}

/// <summary>The option types of a product as proto, and each SKU's option value ids in option-type position order (shared by the public and admin views).</summary>
internal static class ProductOptions
{
    private sealed record OptionTypeRow(Guid Id, string Name, int Position);

    private sealed record OptionValueRow(Guid Id, Guid OptionTypeId, string Value, int Position);

    public static async Task<(List<V1.OptionType> Types, Dictionary<Guid, List<Guid>> ValueIds)> LoadAsync(CatalogDbContext db, Guid productId, CancellationToken ct)
    {
        var types = await db.OptionTypes.AsNoTracking().Where(t => t.ProductId == productId).OrderBy(t => t.Position)
            .Select(t => new OptionTypeRow(t.Id, t.Name, t.Position)).ToListAsync(ct);
        var values = await db.OptionValues.AsNoTracking()
            .Where(v => db.OptionTypes.Any(t => t.Id == v.OptionTypeId && t.ProductId == productId)).OrderBy(v => v.Position)
            .Select(v => new OptionValueRow(v.Id, v.OptionTypeId, v.Value, v.Position)).ToListAsync(ct);
        var links = await db.SkuOptionValues.AsNoTracking()
            .Where(l => db.Skus.Any(s => s.Id == l.SkuId && s.ProductId == productId)).ToListAsync(ct);

        var typePosition = types.ToDictionary(t => t.Id, t => t.Position);
        var valueType = values.ToDictionary(v => v.Id, v => typePosition[v.OptionTypeId]);
        var proto = types.Select(t => new V1.OptionType
        {
            Id = t.Id.ToString(), Name = t.Name, Position = t.Position,
            Values = { values.Where(v => v.OptionTypeId == t.Id).Select(v => new V1.OptionValue { Id = v.Id.ToString(), Value = v.Value, Position = v.Position }) },
        }).ToList();
        var valueIds = links.GroupBy(l => l.SkuId).ToDictionary(g => g.Key, g => g.OrderBy(l => valueType[l.OptionValueId]).Select(l => l.OptionValueId).ToList());
        return (proto, valueIds);
    }
}
