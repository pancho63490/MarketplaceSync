using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace MarketplaceSync.Web.Migrations
{
    /// <inheritdoc />
    public partial class AddPublishingOperations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "DamagedStock",
                table: "ProductVariants",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.CreateTable(
                name: "ListingIncidents",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    OrganizationId = table.Column<Guid>(type: "uuid", nullable: false),
                    ProductId = table.Column<int>(type: "integer", nullable: false),
                    MarketplaceAccountId = table.Column<int>(type: "integer", nullable: true),
                    Kind = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    Source = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    Message = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    RawError = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: true),
                    Times = table.Column<int>(type: "integer", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    LastAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ResolvedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Resolution = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ListingIncidents", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ListingIncidents_Products_ProductId",
                        column: x => x.ProductId,
                        principalTable: "Products",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "ProductMerges",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    OrganizationId = table.Column<Guid>(type: "uuid", nullable: false),
                    KeptProductId = table.Column<int>(type: "integer", nullable: false),
                    RemovedProductId = table.Column<int>(type: "integer", nullable: false),
                    RemovedTitle = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                    SnapshotJson = table.Column<string>(type: "text", nullable: false),
                    UnitsMoved = table.Column<int>(type: "integer", nullable: false),
                    CreatedByUserId = table.Column<string>(type: "character varying(450)", maxLength: 450, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ProductMerges", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ListingIncidents_OrganizationId_ResolvedAt_LastAt",
                table: "ListingIncidents",
                columns: new[] { "OrganizationId", "ResolvedAt", "LastAt" });

            migrationBuilder.CreateIndex(
                name: "IX_ListingIncidents_ProductId",
                table: "ListingIncidents",
                column: "ProductId");

            migrationBuilder.CreateIndex(
                name: "IX_ProductMerges_OrganizationId_CreatedAt",
                table: "ProductMerges",
                columns: new[] { "OrganizationId", "CreatedAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ListingIncidents");

            migrationBuilder.DropTable(
                name: "ProductMerges");

            migrationBuilder.DropColumn(
                name: "DamagedStock",
                table: "ProductVariants");
        }
    }
}
