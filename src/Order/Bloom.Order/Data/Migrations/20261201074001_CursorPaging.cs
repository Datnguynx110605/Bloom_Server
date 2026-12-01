using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Bloom.Order.Data.Migrations
{
    /// <inheritdoc />
    public partial class CursorPaging : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "ix_orders_created_id",
                table: "orders",
                columns: new[] { "created_at", "id" });

            migrationBuilder.CreateIndex(
                name: "ix_orders_status_created_id",
                table: "orders",
                columns: new[] { "status", "created_at", "id" });

            migrationBuilder.CreateIndex(
                name: "ix_coupons_created_id",
                table: "coupons",
                columns: new[] { "created_at", "id" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_orders_created_id",
                table: "orders");

            migrationBuilder.DropIndex(
                name: "ix_orders_status_created_id",
                table: "orders");

            migrationBuilder.DropIndex(
                name: "ix_coupons_created_id",
                table: "coupons");
        }
    }
}
