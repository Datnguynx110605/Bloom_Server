using Bloom.Catalog.Data;

namespace Bloom.Catalog.Domain;

/// <summary>Who may see and buy what (plan R11, spec §7): the one source for the public page, search, reviews and GetPricing.</summary>
public static class Visibility
{
    /// <summary>
    /// SQL twin of <see cref="IsPublic"/> for raw queries; the products table is aliased <c>p</c>. A launch stage of announced or
    /// preorder_open shows the product whatever its status; otherwise it must be released (or have no launch) and active.
    /// </summary>
    public const string PublicProductSql =
        "p.kind = 'physical' AND (p.launch_stage IN ('announced', 'preorder_open') " +
        "OR (COALESCE(p.launch_stage, 'released') = 'released' AND p.status = 'active'))";

    /// <summary><see cref="PublicProductSql"/> without the alias, for the partial indexes of the search sorts; a test keeps the two equal.</summary>
    public const string PublicProductIndexSql =
        "kind = 'physical' AND (launch_stage IN ('announced', 'preorder_open') " +
        "OR (COALESCE(launch_stage, 'released') = 'released' AND status = 'active'))";

    public static bool IsPublic(Product p) => IsPublic(p.Kind, p.LaunchStage, p.Status);

    /// <summary>The same rule over the three columns it reads, for projected reads.</summary>
    public static bool IsPublic(string kind, string? launchStage, string status) =>
        kind == ProductKinds.Physical
        && (launchStage is LaunchStages.Announced or LaunchStages.PreorderOpen
            || ((launchStage ?? LaunchStages.Released) == LaunchStages.Released && status == ProductStatuses.Active));

    /// <summary>A warranty plan listed on an eligible device's page: the plan and its SKU are active.</summary>
    public static bool IsShownPlan(string planStatus, bool skuActive) => planStatus == ProductStatuses.Active && skuActive;

    /// <summary>What GetPricing reports as <c>buyable</c>.</summary>
    public static bool IsBuyable(string productStatus, string? launchStage, bool skuActive) =>
        skuActive && productStatus == ProductStatuses.Active && (launchStage ?? LaunchStages.Released) == LaunchStages.Released;
}
