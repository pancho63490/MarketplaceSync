using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MarketplaceSync.Web.Migrations
{
    /// <inheritdoc />
    public partial class AddInventoryReview : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "InventoryIssue",
                table: "SalesOrders",
                type: "character varying(300)",
                maxLength: 300,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "InventoryReconciledAt",
                table: "SalesOrders",
                type: "timestamp with time zone",
                nullable: true);

            // Las ventas que ya estaban en la app se dan por revisadas: su stock pudo corregirse a mano
            // y no deben descontarse ahora al volver a sincronizar.
            migrationBuilder.Sql(
                """UPDATE "SalesOrders" SET "InventoryReconciledAt" = now() WHERE lower("Status") IN ('paid', 'cancelled', 'invalid');""");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "InventoryIssue",
                table: "SalesOrders");

            migrationBuilder.DropColumn(
                name: "InventoryReconciledAt",
                table: "SalesOrders");
        }
    }
}
