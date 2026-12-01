using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Bloom.Fulfillment.Data.Migrations
{
    /// <inheritdoc />
    public partial class CursorPaging : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "ix_return_requests_created_id",
                table: "return_requests",
                columns: new[] { "created_at", "id" });

            migrationBuilder.CreateIndex(
                name: "ix_return_requests_status_created_id",
                table: "return_requests",
                columns: new[] { "status", "created_at", "id" });

            migrationBuilder.CreateIndex(
                name: "ix_pack_tasks_created_id",
                table: "pack_tasks",
                columns: new[] { "created_at", "id" },
                filter: "NOT cancelled_before_arrival");

            migrationBuilder.CreateIndex(
                name: "ix_pack_tasks_status_created_id",
                table: "pack_tasks",
                columns: new[] { "status", "created_at", "id" },
                filter: "NOT cancelled_before_arrival");

            migrationBuilder.CreateIndex(
                name: "ix_delivery_failures_created_shipment",
                table: "delivery_failures",
                columns: new[] { "created_at", "shipment_id" });

            migrationBuilder.CreateIndex(
                name: "ix_delivery_failures_status_created_shipment",
                table: "delivery_failures",
                columns: new[] { "status", "created_at", "shipment_id" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_return_requests_created_id",
                table: "return_requests");

            migrationBuilder.DropIndex(
                name: "ix_return_requests_status_created_id",
                table: "return_requests");

            migrationBuilder.DropIndex(
                name: "ix_pack_tasks_created_id",
                table: "pack_tasks");

            migrationBuilder.DropIndex(
                name: "ix_pack_tasks_status_created_id",
                table: "pack_tasks");

            migrationBuilder.DropIndex(
                name: "ix_delivery_failures_created_shipment",
                table: "delivery_failures");

            migrationBuilder.DropIndex(
                name: "ix_delivery_failures_status_created_shipment",
                table: "delivery_failures");
        }
    }
}
