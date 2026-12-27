using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MarketplaceSync.Web.Migrations
{
    /// <inheritdoc />
    public partial class SplitSharedShippingCost : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Ventas de un mismo carrito: cada una cargaba el envío completo. Se reparte según lo cobrado y se
            // regresa la diferencia a su ganancia, sin recalcular lo demás (dólar y costo del día quedan igual).
            migrationBuilder.Sql("""
                WITH carts AS (
                    SELECT "OrganizationId", "MarketplaceAccountId", "ShippingId", SUM("TotalAmount") AS total, MAX("SellerShippingCostMxn") AS cost
                    FROM "SalesOrders"
                    WHERE "Status" = 'paid' AND "ShippingId" IS NOT NULL AND "ShippingId" <> '' AND "SellerShippingCostMxn" IS NOT NULL
                    GROUP BY "OrganizationId", "MarketplaceAccountId", "ShippingId"
                    HAVING COUNT(*) > 1 AND SUM("TotalAmount") > 0 AND MAX("SellerShippingCostMxn") > 0
                       AND MIN("SellerShippingCostMxn") = MAX("SellerShippingCostMxn")
                )
                UPDATE "SalesOrders" o
                SET "SellerShippingCostMxn" = ROUND(c.cost * o."TotalAmount" / c.total, 2),
                    "RealProfitMxn" = o."RealProfitMxn" + c.cost - ROUND(c.cost * o."TotalAmount" / c.total, 2),
                    "MpExpectedNet" = o."MpExpectedNet" + c.cost - ROUND(c.cost * o."TotalAmount" / c.total, 2)
                FROM carts c
                WHERE o."OrganizationId" = c."OrganizationId" AND o."MarketplaceAccountId" = c."MarketplaceAccountId"
                  AND o."ShippingId" = c."ShippingId" AND o."Status" = 'paid' AND o."SellerShippingCostMxn" IS NOT NULL;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Corrección de datos: no se deshace.

        }
    }
}
