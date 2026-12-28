using System.Text.Json;
using MarketplaceSync.Services.MercadoLibre;
using MarketplaceSync.Web.Data;
using MarketplaceSync.Web.Models;
using MarketplaceSync.Web.Models.Inventory;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceSync.Services.Products;

public sealed record DuplicateProduct(int Id, string Title, string? ImageUrl, string Skus, int Stock, int Movements, string? ItemId, DateTime CreatedAt);

/// <summary><see cref="Blocker"/>: por qué no se puede unir con el que se queda (null = sí se puede).</summary>
public sealed record DuplicateMatch(DuplicateProduct Product, string? Blocker);

public sealed record DuplicateGroup(string Reason, DuplicateProduct Keep, IReadOnlyList<DuplicateMatch> Others);

/// <summary>
/// Encuentra productos repetidos (mismo código de barras, mismo anuncio de origen o misma marca y número de parte) y los une:
/// se queda el publicado y recibe piezas, movimientos, lotes, compras, preguntas y datos del otro. Nunca toca Mercado Libre.
/// </summary>
public sealed class DuplicateProductService
{
    private readonly AppDbContext _context;
    private readonly IStockSyncScheduler _stockSync;

    public DuplicateProductService(AppDbContext context, IStockSyncScheduler stockSync)
    {
        _context = context;
        _stockSync = stockSync;
    }

    public async Task<IReadOnlyList<DuplicateGroup>> FindAsync(Guid org, CancellationToken cancellationToken = default)
    {
        var products = await _context.Products.AsNoTracking().AsSplitQuery()
            .Where(p => p.OrganizationId == org && p.Status != "Archived")
            .Include(p => p.Variants).Include(p => p.MarketplacePublications)
            .OrderBy(p => p.Id).ToListAsync(cancellationToken);
        var movements = await _context.InventoryMovements.AsNoTracking().Where(m => m.OrganizationId == org)
            .GroupBy(m => m.ProductVariant.ProductId).Select(g => new { g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.Key, x => x.Count, cancellationToken);

        var groups = new List<DuplicateGroup>();
        var used = new HashSet<int>();
        foreach (var (reason, key) in new (string, Func<Product, string?>)[]
                 {
                     ("Mismo código de barras", Barcode),
                     ("Mismo anuncio de la tienda", SourceKey),
                     ("Misma marca y número de parte", PartKey)
                 })
        {
            foreach (var same in products.Where(p => !used.Contains(p.Id)).GroupBy(p => key(p)).Where(g => g.Key is not null && g.Count() > 1))
            {
                // Colores o medidas distintas del mismo anuncio son variantes separadas, no repetidos.
                var list = same.GroupBy(Distinction).Where(g => g.Count() > 1 || g.Key == "").SelectMany(g => g).ToList();
                if (list.Count < 2)
                    continue;
                var keep = list.OrderByDescending(p => ItemId(p) is not null)
                    .ThenByDescending(p => movements.GetValueOrDefault(p.Id)).ThenBy(p => p.Id).First();
                list.ForEach(p => used.Add(p.Id));
                groups.Add(new DuplicateGroup(reason, Row(keep), list.Where(p => p != keep)
                    .Select(p => new DuplicateMatch(Row(p), Blocker(keep, p))).ToList()));
            }
        }
        return groups;

        DuplicateProduct Row(Product p) => new(p.Id, string.IsNullOrWhiteSpace(p.Title) ? "Producto sin título" : p.Title, p.ImageUrl,
            string.Join(", ", p.Variants.Where(v => v.IsActive).Select(v => v.Sku)), p.Variants.Where(v => v.IsActive).Sum(v => v.Stock),
            movements.GetValueOrDefault(p.Id), ItemId(p), p.CreatedAt);
    }

    /// <summary>Une dos productos en una sola operación. Regresa el error o null si quedó.</summary>
    public async Task<string?> MergeAsync(Guid org, int keepId, int removeId, string? userId, CancellationToken cancellationToken = default)
    {
        if (keepId == removeId)
            return "Elige dos productos distintos.";
        await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);
        var ids = new[] { keepId, removeId };
        await _context.Database.ExecuteSqlInterpolatedAsync($"""SELECT 1 FROM "Products" WHERE "Id" = ANY({ids}) ORDER BY "Id" FOR UPDATE""", cancellationToken);
        await _context.Database.ExecuteSqlInterpolatedAsync($"""SELECT 1 FROM "ProductVariants" WHERE "ProductId" = ANY({ids}) ORDER BY "Id" FOR UPDATE""", cancellationToken);
        var products = await _context.Products.Include(p => p.Variants).Include(p => p.MarketplacePublications)
            .Where(p => p.OrganizationId == org && ids.Contains(p.Id)).ToListAsync(cancellationToken);
        var keep = products.FirstOrDefault(p => p.Id == keepId);
        var remove = products.FirstOrDefault(p => p.Id == removeId);
        if (keep is null || remove is null)
            return "Uno de los productos ya no existe. Actualiza la página.";
        if (!SameProduct(keep, remove))
            return "Estos productos ya no coinciden. Actualiza la página.";
        if (Blocker(keep, remove) is { } blocker)
            return blocker;

        var units = remove.Variants.Sum(v => v.Stock);
        MergeCost(keep, remove);
        _context.ProductMerges.Add(new ProductMerge
        {
            OrganizationId = org, KeptProductId = keep.Id, RemovedProductId = remove.Id, RemovedTitle = remove.Title,
            UnitsMoved = units, CreatedByUserId = userId, SnapshotJson = Snapshot(remove)
        });

        foreach (var variant in remove.Variants.ToList())
        {
            var target = keep.Variants.FirstOrDefault(v => Attributes(v) == Attributes(variant));
            if (target is null)
            {
                variant.ProductId = keep.Id; // el SKU pasa completo, con su historial
                variant.Product = keep;
                variant.UpdatedAt = DateTime.UtcNow;
                continue;
            }

            // El mismo SKU repetido: se suman las piezas y todo lo que apuntaba al otro.
            await _context.InventoryMovements.Where(m => m.ProductVariantId == variant.Id)
                .ExecuteUpdateAsync(u => u.SetProperty(m => m.ProductVariantId, target.Id), cancellationToken);
            await _context.InventoryLots.Where(l => l.ProductVariantId == variant.Id)
                .ExecuteUpdateAsync(u => u.SetProperty(l => l.ProductVariantId, target.Id), cancellationToken);
            await _context.SupplyTripItems.Where(i => i.ProductVariantId == variant.Id)
                .ExecuteUpdateAsync(u => u.SetProperty(i => i.ProductVariantId, target.Id), cancellationToken);
            await _context.PurchaseListItems.Where(i => i.ProductVariantId == variant.Id)
                .ExecuteUpdateAsync(u => u.SetProperty(i => i.ProductVariantId, target.Id).SetProperty(i => i.Sku, target.Sku), cancellationToken);
            target.Stock += variant.Stock;
            target.DamagedStock += variant.DamagedStock;
            target.IsActive |= variant.IsActive;
            target.Barcode ??= variant.Barcode;
            target.Price ??= variant.Price;
            target.UpdatedAt = DateTime.UtcNow;
            _context.InventoryMovements.Add(new InventoryMovement
            {
                OrganizationId = org, ProductVariantId = target.Id, Type = "ProductMerge", QuantityDelta = 0, StockAfter = target.Stock,
                Notes = $"Se unió el SKU repetido {variant.Sku} con sus {variant.Stock} piezas", CreatedByUserId = userId, CreatedAt = DateTime.UtcNow
            });
            _context.ProductVariants.Remove(variant);
        }

        // Los borradores sin publicar solo pasan si el que se queda no tiene uno para esa cuenta.
        foreach (var draft in remove.MarketplacePublications.ToList())
        {
            if (keep.MarketplacePublications.Any(p => p.Marketplace == draft.Marketplace && p.MarketplaceAccountId == draft.MarketplaceAccountId))
                _context.MarketplacePublications.Remove(draft);
            else
            {
                draft.ProductId = keep.Id;
                draft.Product = keep;
            }
        }

        keep.SourceGtin ??= remove.SourceGtin;
        keep.SatProductCode ??= remove.SatProductCode;
        keep.CompatibilityJson ??= remove.CompatibilityJson;
        keep.CompatibilityCount ??= remove.CompatibilityCount;
        keep.Description = string.IsNullOrWhiteSpace(keep.Description) ? remove.Description : keep.Description;
        keep.ImageUrl = string.IsNullOrWhiteSpace(keep.ImageUrl) ? remove.ImageUrl : keep.ImageUrl;
        keep.Brand = string.IsNullOrWhiteSpace(keep.Brand) ? remove.Brand : keep.Brand;
        keep.Model = string.IsNullOrWhiteSpace(keep.Model) ? remove.Model : keep.Model;
        if (keep.SourcePrice is not > 0)
        {
            keep.SourcePrice = remove.SourcePrice;
            keep.SourceCurrency = remove.SourceCurrency;
        }
        if (string.IsNullOrWhiteSpace(keep.SourceUrl))
            keep.SourceUrl = remove.SourceUrl;
        keep.UpdatedAt = DateTime.UtcNow;
        await _context.SaveChangesAsync(cancellationToken);

        await _context.SupplyTripItems.Where(i => i.ProductId == remove.Id).ExecuteUpdateAsync(u => u.SetProperty(i => i.ProductId, keep.Id), cancellationToken);
        await _context.PurchaseCandidates.Where(c => c.ProductId == remove.Id).ExecuteUpdateAsync(u => u.SetProperty(c => c.ProductId, keep.Id), cancellationToken);
        await _context.BuyerQuestions.Where(q => q.ProductId == remove.Id).ExecuteUpdateAsync(u => u.SetProperty(q => q.ProductId, keep.Id), cancellationToken);
        await _context.AgentSteps.Where(s => s.ProductId == remove.Id).ExecuteUpdateAsync(u => u.SetProperty(s => s.ProductId, keep.Id), cancellationToken);
        await _context.ListingIncidents.Where(i => i.ProductId == remove.Id).ExecuteUpdateAsync(u => u.SetProperty(i => i.ProductId, keep.Id), cancellationToken);
        await _context.Products.Where(p => p.Id == remove.Id).ExecuteDeleteAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        if (ItemId(keep) is not null && units != 0)
            _stockSync.RequestPush(new[] { keep.Id });
        return null;
    }

    private static string? Blocker(Product keep, Product remove)
    {
        if (ItemId(remove) is not null)
            return "Los dos tienen publicación en Mercado Libre. Decide cuál se queda y finaliza la otra allá; así no se pierden sus ventas ni su historial.";
        if (keep.MarketplacePublications.Concat(remove.MarketplacePublications).Any(p => p.PublishingStartedAt != null))
            return "Uno de los dos se está publicando. Espera 3 minutos.";
        var known = keep.Variants.Select(Attributes).ToHashSet();
        var extra = remove.Variants.Where(v => !known.Contains(Attributes(v))).ToList();
        if (extra.Count == 0)
            return null;
        if (ItemId(keep) is not null)
            return known.Count == 0
                ? "Primero usa “Controlar stock desde la app” en la publicación que se queda; si no, las piezas no quedarían ligadas."
                : "Tienen variantes distintas y uno ya está publicado. Iguala los atributos en SKU y variantes.";
        // Un SKU sin atributos junto a otros con color o medida no se podría publicar.
        return known.Concat(extra.Select(Attributes)).Distinct().Count() > 1 && known.Concat(extra.Select(Attributes)).Contains("")
            ? "Uno tiene variantes y el otro no. Ponle atributos al SKU que no tiene (SKU y variantes) y vuelve a intentar."
            : null;
    }

    /// <summary>Con costo real en los dos, queda el promedio según las piezas de cada uno.</summary>
    private static void MergeCost(Product keep, Product remove)
    {
        if (remove.RealLandedCostMxn is not > 0)
            return;
        var a = keep.Variants.Sum(v => Math.Max(0, v.Stock));
        var b = remove.Variants.Sum(v => Math.Max(0, v.Stock));
        if (keep.RealLandedCostMxn is not > 0)
            keep.RealLandedCostMxn = remove.RealLandedCostMxn;
        else if (b > 0)
            keep.RealLandedCostMxn = Math.Round((keep.RealLandedCostMxn.Value * a + remove.RealLandedCostMxn.Value * b) / (a + b), 2);
        else
            return;
        keep.RealLandedCostAt = DateTime.UtcNow;
        keep.RealLandedTripId ??= remove.RealLandedTripId;
    }

    private static bool SameProduct(Product a, Product b) =>
        new Func<Product, string?>[] { Barcode, SourceKey, PartKey }.Any(key => key(a) is { } value && value == key(b));

    private static string? ItemId(Product p) =>
        p.MarketplacePublications.Select(m => m.ExternalItemId).FirstOrDefault(id => !string.IsNullOrWhiteSpace(id));

    private static string? Barcode(Product p)
    {
        var codes = p.Variants.Where(v => v.IsActive).Select(v => v.Barcode).Append(p.SourceGtin)
            .Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c!.Trim().TrimStart('0')).Distinct().ToList();
        return codes.Count == 1 ? codes[0] : null;
    }

    private static string? SourceKey(Product p) =>
        !string.IsNullOrWhiteSpace(p.SourceProductId) ? $"{p.SourceMarketplace}:{p.SourceProductId}".ToUpperInvariant()
        : string.IsNullOrWhiteSpace(p.SourceUrl) ? null : p.SourceUrl.Trim().TrimEnd('/').ToUpperInvariant();

    private static string? PartKey(Product p)
    {
        var part = new string((p.Model ?? string.Empty).Where(char.IsLetterOrDigit).ToArray()).ToUpperInvariant();
        return string.IsNullOrWhiteSpace(p.Brand) || part.Length < 5 || !part.Any(char.IsDigit) ? null : $"{p.Brand.Trim().ToUpperInvariant()}:{part}";
    }

    /// <summary>Atributos que distinguen al producto (vacío si es un producto sencillo).</summary>
    private static string Distinction(Product p) =>
        string.Join("|", p.Variants.Where(v => v.IsActive).Select(Attributes).Where(a => a != "").OrderBy(a => a));

    private static string Attributes(ProductVariant variant)
    {
        try
        {
            var values = JsonSerializer.Deserialize<Dictionary<string, string>>(string.IsNullOrWhiteSpace(variant.AttributesJson) ? "{}" : variant.AttributesJson);
            return string.Join(";", (values ?? new()).OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase).Select(x => $"{x.Key}={x.Value}".ToUpperInvariant()));
        }
        catch (JsonException)
        {
            return variant.AttributesJson;
        }
    }

    private static string Snapshot(Product p) => JsonSerializer.Serialize(new
    {
        p.Id, p.Title, p.Description, p.Brand, p.Model, p.SourceUrl, p.SourceMarketplace, p.SourceProductId, p.SourceGtin, p.SourcePrice, p.SourceCurrency,
        p.RealLandedCostMxn, p.ImageUrl, p.OriginalImageUrl, p.CreatedAt,
        Skus = p.Variants.Select(v => new { v.Id, v.Sku, v.AttributesJson, v.Barcode, v.Price, v.Stock, v.DamagedStock, v.IsActive }),
        Borradores = p.MarketplacePublications.Select(m => new { m.MarketplaceAccountId, m.CategoryId, m.Price, m.Stock, m.ListingTypeId, m.Condition, m.AttributesJson })
    });
}
