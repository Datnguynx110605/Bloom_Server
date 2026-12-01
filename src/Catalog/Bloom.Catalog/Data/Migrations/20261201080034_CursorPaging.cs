using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Bloom.Catalog.Data.Migrations
{
    /// <inheritdoc />
    public partial class CursorPaging : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_products_min_price_cents",
                table: "products");

            migrationBuilder.DropIndex(
                name: "ix_products_published_at",
                table: "products");

            migrationBuilder.CreateIndex(
                name: "ix_reviews_created_id",
                table: "reviews",
                columns: new[] { "created_at", "id" });

            migrationBuilder.CreateIndex(
                name: "ix_reviews_status_created_id",
                table: "reviews",
                columns: new[] { "status", "created_at", "id" });

            migrationBuilder.CreateIndex(
                name: "ix_products_search_newest",
                table: "products",
                columns: new[] { "published_at", "id" },
                descending: new[] { true, false },
                filter: "kind = 'physical' AND (launch_stage IN ('announced', 'preorder_open') OR (COALESCE(launch_stage, 'released') = 'released' AND status = 'active'))")
                .Annotation("Npgsql:IndexNullSortOrder", new[] { NullSortOrder.NullsLast, NullSortOrder.Unspecified });

            migrationBuilder.CreateIndex(
                name: "ix_products_search_price_asc",
                table: "products",
                columns: new[] { "min_price_cents", "id" },
                filter: "kind = 'physical' AND (launch_stage IN ('announced', 'preorder_open') OR (COALESCE(launch_stage, 'released') = 'released' AND status = 'active'))");

            migrationBuilder.CreateIndex(
                name: "ix_products_search_price_desc",
                table: "products",
                columns: new[] { "min_price_cents", "id" },
                descending: new[] { true, false },
                filter: "kind = 'physical' AND (launch_stage IN ('announced', 'preorder_open') OR (COALESCE(launch_stage, 'released') = 'released' AND status = 'active'))")
                .Annotation("Npgsql:IndexNullSortOrder", new[] { NullSortOrder.NullsLast, NullSortOrder.Unspecified });

            migrationBuilder.CreateIndex(
                name: "ix_products_updated_desc_id",
                table: "products",
                columns: new[] { "updated_at", "id" },
                descending: new[] { true, false });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_reviews_created_id",
                table: "reviews");

            migrationBuilder.DropIndex(
                name: "ix_reviews_status_created_id",
                table: "reviews");

            migrationBuilder.DropIndex(
                name: "ix_products_search_newest",
                table: "products");

            migrationBuilder.DropIndex(
                name: "ix_products_search_price_asc",
                table: "products");

            migrationBuilder.DropIndex(
                name: "ix_products_search_price_desc",
                table: "products");

            migrationBuilder.DropIndex(
                name: "ix_products_updated_desc_id",
                table: "products");

            migrationBuilder.CreateIndex(
                name: "ix_products_min_price_cents",
                table: "products",
                column: "min_price_cents");

            migrationBuilder.CreateIndex(
                name: "ix_products_published_at",
                table: "products",
                column: "published_at");
        }
    }
}
