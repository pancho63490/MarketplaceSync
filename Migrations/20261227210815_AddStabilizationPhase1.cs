using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace MarketplaceSync.Web.Migrations
{
    /// <inheritdoc />
    public partial class AddStabilizationPhase1 : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "CostUsdToMxnRate",
                table: "SalesOrders",
                type: "numeric",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "ProductCostIsReal",
                table: "SalesOrders",
                type: "boolean",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "UsdToMxnRate",
                table: "PurchaseLists",
                type: "numeric",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "PurchasedUsdToMxnRate",
                table: "PurchaseCandidates",
                type: "numeric",
                nullable: true);

            migrationBuilder.AlterColumn<string>(
                name: "TelegramBotToken",
                table: "NotificationSettings",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "character varying(200)",
                oldMaxLength: 200,
                oldNullable: true);

            migrationBuilder.CreateTable(
                name: "JobRuns",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    Job = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    StartedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    FinishedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Status = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    Message = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_JobRuns", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_JobRuns_Job_Id",
                table: "JobRuns",
                columns: new[] { "Job", "Id" });

            // Lo que publica o gasta saldo de IA solo corre si el vendedor lo enciende.
            migrationBuilder.Sql("""UPDATE "CrossBorderSettings" SET "PublishOnReceipt" = false, "ImportAgentEnabled" = false""");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "JobRuns");

            migrationBuilder.DropColumn(
                name: "CostUsdToMxnRate",
                table: "SalesOrders");

            migrationBuilder.DropColumn(
                name: "ProductCostIsReal",
                table: "SalesOrders");

            migrationBuilder.DropColumn(
                name: "UsdToMxnRate",
                table: "PurchaseLists");

            migrationBuilder.DropColumn(
                name: "PurchasedUsdToMxnRate",
                table: "PurchaseCandidates");

            migrationBuilder.AlterColumn<string>(
                name: "TelegramBotToken",
                table: "NotificationSettings",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "character varying(500)",
                oldMaxLength: 500,
                oldNullable: true);
        }
    }
}
