using Bloom.Catalog.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace Bloom.Catalog.Tests;

public class SchemaTests(Containers containers)
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    private static Category NewCategory(string slug = "phones") => new() { Id = Guid.CreateVersion7(), Name = "Phones", Slug = slug };

    private static Product NewProduct(Guid categoryId, string slug = "iphone", string kind = ProductKinds.Physical) => new()
    {
        Id = Guid.CreateVersion7(),
        CategoryId = categoryId,
        Kind = kind,
        Name = "iPhone",
        Slug = slug,
        UpdatedAt = DateTimeOffset.UtcNow,
    };

    private static Sku NewSku(Guid productId, string code = "IP-1", string optionKey = "", long priceCents = 100) => new()
    {
        Id = Guid.CreateVersion7(),
        ProductId = productId,
        Code = code,
        OptionKey = optionKey,
        PriceCents = priceCents,
    };

    private static Review NewReview(Guid productId, Guid? accountId, short rating = 5) => new()
    {
        Id = Guid.CreateVersion7(),
        ProductId = productId,
        AccountId = accountId,
        AuthorDisplay = "Ann L.",
        Rating = rating,
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
    };

    private static T Tweak<T>(T entity, Action<T> change)
    {
        change(entity);
        return entity;
    }

    /// <summary>A category and a physical product, saved.</summary>
    private static async Task<Product> SeedProductAsync(CatalogDbContext db)
    {
        var category = NewCategory();
        var product = NewProduct(category.Id);
        db.AddRange(category, product);
        await db.SaveChangesAsync(Ct);
        return product;
    }

    private static async Task<string?> SqlStateOfAsync(CatalogDbContext db)
    {
        var e = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(Ct));
        return Assert.IsType<PostgresException>(e.InnerException).SqlState;
    }

    [Fact]
    public async Task Migration_applies_and_model_has_no_pending_changes()
    {
        await using var t = await TestCatalog.StartAsync(containers);
        await using var db = t.NewDb();

        Assert.False(db.Database.HasPendingModelChanges());
        Assert.Empty(await db.Database.GetPendingMigrationsAsync(Ct));
    }

    [Fact]
    public async Task D37_migration_backfills_existing_reviewer_names_to_the_epoch()
    {
        var database = await containers.CreateDatabaseAsync();
        await using var db = new CatalogDbContext(new DbContextOptionsBuilder<CatalogDbContext>().UseNpgsql(database).Options);
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync("20261102125419_Initial", Ct);
        var account = Guid.NewGuid();
        await db.Database.ExecuteSqlAsync($"INSERT INTO reviewer_names (account_id, display_name) VALUES ({account}, 'Mary W.')", Ct);

        await migrator.MigrateAsync(cancellationToken: Ct);

        Assert.Equal(DateTimeOffset.UnixEpoch, await db.Database.SqlQuery<DateTimeOffset>($"SELECT updated_at AS \"Value\" FROM reviewer_names WHERE account_id = {account}").SingleAsync(Ct));
    }

    [Theory, InlineData("ux_categories_slug"), InlineData("ux_products_slug"), InlineData("ux_skus_code"), InlineData("ux_skus_product_option_key")]
    public async Task Unique_constraints_are_named(string constraint)
    {
        await using var t = await TestCatalog.StartAsync(containers);
        Guid productId, otherId;
        await using (var db = t.NewDb())
        {
            productId = (await SeedProductAsync(db)).Id;
            var other = NewProduct((await db.Categories.SingleAsync(Ct)).Id, "ipad");
            db.Products.Add(other);
            await db.SaveChangesAsync(Ct);
            otherId = other.Id;
            db.Skus.Add(NewSku(productId));
            await db.SaveChangesAsync(Ct);
        }

        await using var dup = t.NewDb();
        var categoryId = (await dup.Categories.SingleAsync(Ct)).Id;
        switch (constraint)
        {
            case "ux_categories_slug": dup.Categories.Add(NewCategory()); break;
            case "ux_products_slug": dup.Products.Add(NewProduct(categoryId)); break;
            case "ux_skus_code": dup.Skus.Add(NewSku(otherId)); break;
            default: dup.Skus.Add(NewSku(productId, "IP-2")); break;
        }

        var e = await Assert.ThrowsAsync<DbUpdateException>(() => dup.SaveChangesAsync(Ct));
        Assert.True(Db.IsUniqueViolation(e, constraint));
        Assert.True(Db.IsUniqueViolation((PostgresException)e.InnerException!, constraint));
        Assert.False(Db.IsUniqueViolation(e, "other"));
    }

    [Fact]
    public async Task One_review_per_account_but_many_anonymous()
    {
        await using var t = await TestCatalog.StartAsync(containers);
        await using var db = t.NewDb();
        var productId = (await SeedProductAsync(db)).Id;
        var account = Guid.CreateVersion7();
        db.Reviews.AddRange(NewReview(productId, null), NewReview(productId, null), NewReview(productId, account));
        await db.SaveChangesAsync(Ct);

        await using var dup = t.NewDb();
        dup.Reviews.Add(NewReview(productId, account));
        var e = await Assert.ThrowsAsync<DbUpdateException>(() => dup.SaveChangesAsync(Ct));
        Assert.Equal("23505", Assert.IsType<PostgresException>(e.InnerException).SqlState);
        Assert.True(Db.IsUniqueViolation(e, "ux_reviews_product_account"));
    }

    [Fact]
    public async Task Check_constraints_reject_unknown_values()
    {
        await using var t = await TestCatalog.StartAsync(containers);
        Guid categoryId, productId;
        await using (var db = t.NewDb())
        {
            var product = await SeedProductAsync(db);
            categoryId = product.CategoryId;
            productId = product.Id;
        }

        var bad = new Action<CatalogDbContext>[]
        {
            d => d.Products.Add(NewProduct(categoryId, "a", "gadget")),
            d => d.Products.Add(Tweak(NewProduct(categoryId, "b"), p => p.Status = "gone")),
            d => d.Products.Add(Tweak(NewProduct(categoryId, "c"), p => p.LaunchStage = "someday")),
            d => d.Skus.Add(NewSku(productId, priceCents: 0)),
            d => d.Reviews.Add(NewReview(productId, null, rating: 6)),
            d => d.Reviews.Add(NewReview(productId, null, rating: 0)),
            d => d.Reviews.Add(Tweak(NewReview(productId, null), r => r.Status = "gone")),
            d => d.ProductImages.Add(new ProductImage { Id = Guid.CreateVersion7(), ProductId = productId, StorageKey = "k", Status = "gone" }),
        };
        foreach (var add in bad)
        {
            await using var db = t.NewDb();
            add(db);
            Assert.Equal("23514", await SqlStateOfAsync(db));
        }
    }

    [Fact]
    public async Task Cursor_paging_indexes_exist()
    {
        await using var t = await TestCatalog.StartAsync(containers);
        await using var db = t.NewDb();

        var defs = await db.Database.SqlQuery<string>($"SELECT indexdef AS \"Value\" FROM pg_indexes WHERE indexname LIKE ANY (ARRAY['ix\\_reviews\\_%created\\_id', 'ix\\_products\\_updated%', 'ix\\_products\\_search\\_%']) AND indexname <> 'ix_products_search_vector' ORDER BY indexname").ToListAsync(Ct);

        const string where = " WHERE ((kind = 'physical'::text) AND ((launch_stage = ANY (ARRAY['announced'::text, 'preorder_open'::text])) OR ((COALESCE(launch_stage, 'released'::text) = 'released'::text) AND (status = 'active'::text))))";
        Assert.Equal(
        [
            "CREATE INDEX ix_products_search_newest ON public.products USING btree (published_at DESC NULLS LAST, id)" + where,
            "CREATE INDEX ix_products_search_price_asc ON public.products USING btree (min_price_cents, id)" + where,
            "CREATE INDEX ix_products_search_price_desc ON public.products USING btree (min_price_cents DESC NULLS LAST, id)" + where,
            "CREATE INDEX ix_products_updated_desc_id ON public.products USING btree (updated_at DESC, id)",
            "CREATE INDEX ix_reviews_created_id ON public.reviews USING btree (created_at, id)",
            "CREATE INDEX ix_reviews_status_created_id ON public.reviews USING btree (status, created_at, id)",
        ], defs);
        // The single-column indexes the search keyset indexes replace (spec B1).
        Assert.DoesNotContain(await db.Database.SqlQuery<string>($"SELECT indexname AS \"Value\" FROM pg_indexes WHERE schemaname = 'public'").ToListAsync(Ct),
            n => n is "ix_products_min_price_cents" or "ix_products_published_at");
    }

    [Fact]
    public async Task Lld_indexes_exist()
    {
        await using var t = await TestCatalog.StartAsync(containers);
        await using var db = t.NewDb();
        var defs = await db.Database.SqlQuery<string>($"SELECT indexdef AS \"Value\" FROM pg_indexes WHERE schemaname = 'public'").ToListAsync(Ct);

        // (table, definition tail) of LLD 08-catalog §4.1.
        (string Table, string Tail)[] expected =
        [
            ("products", "USING gin (search_vector)"),
            ("products", "(category_id, status)"),
            ("reviews", "(product_id, created_at)"),
            ("reviews", "(product_id, account_id) WHERE (account_id IS NOT NULL)"),
        ];
        foreach (var (table, tail) in expected)
            Assert.Contains(defs, d => d.Contains($" ON public.{table} ") && d.EndsWith(tail));
    }
}
