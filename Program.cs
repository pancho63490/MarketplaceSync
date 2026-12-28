using MarketplaceSync.Web.Data;
using MarketplaceSync.Web.Services;
using MarketplaceSync.Services.Interfaces;
using MarketplaceSync.Services.MercadoLibre;
using MarketplaceSync.Services.Auth;
using MarketplaceSync.Services.Jobs;
using MarketplaceSync.Services.Inventory;
using MarketplaceSync.Services.MarketInsights;
using MarketplaceSync.Services.CrossBorder;
using MarketplaceSync.Services.Ai;
using MarketplaceSync.Services.Monitor;
using MarketplaceSync.Services.Purchasing;
using MarketplaceSync.Web.Services.Tenancy;
using Hangfire.PostgreSql;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

using Hangfire;
using Hangfire.MemoryStorage;

var builder = WebApplication.CreateBuilder(args);
var migrateOnly = args.Contains("--migrate", StringComparer.OrdinalIgnoreCase);
var migrateAndRun = args.Contains("--migrate-and-run", StringComparer.OrdinalIgnoreCase);

var databaseConnectionString = ResolveDatabaseConnectionString();

string ResolveDatabaseConnectionString()
{
    var explicitConnectionString =
        Environment.GetEnvironmentVariable("ConnectionStrings__DefaultConnection");
    if (!string.IsNullOrWhiteSpace(explicitConnectionString))
        return explicitConnectionString;

    var databaseUrl = Environment.GetEnvironmentVariable("DATABASE_URL");
    if (!string.IsNullOrWhiteSpace(databaseUrl))
    {
        if (!Uri.TryCreate(databaseUrl, UriKind.Absolute, out var uri) ||
            (uri.Scheme != "postgres" && uri.Scheme != "postgresql"))
        {
            throw new InvalidOperationException("DATABASE_URL must be a PostgreSQL URL.");
        }

        var credentials = uri.UserInfo.Split(':', 2);
        if (credentials.Length != 2 || string.IsNullOrWhiteSpace(uri.AbsolutePath.Trim('/')))
            throw new InvalidOperationException("DATABASE_URL must include a database name and credentials.");

        var parsedConnectionString = new Npgsql.NpgsqlConnectionStringBuilder
        {
            Host = uri.Host,
            Port = uri.Port > 0 ? uri.Port : 5432,
            Database = Uri.UnescapeDataString(uri.AbsolutePath.Trim('/')),
            Username = Uri.UnescapeDataString(credentials[0]),
            Password = Uri.UnescapeDataString(credentials[1])
        };

        foreach (var parameter in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var pair = parameter.Split('=', 2);
            if (pair.Length == 2 && Uri.UnescapeDataString(pair[0]).Equals("sslmode", StringComparison.OrdinalIgnoreCase))
                parsedConnectionString.SslMode = Enum.Parse<Npgsql.SslMode>(Uri.UnescapeDataString(pair[1]), true);
        }

        return parsedConnectionString.ConnectionString;
    }

    var configuredConnectionString = builder.Configuration.GetConnectionString("DefaultConnection");
    if (string.IsNullOrWhiteSpace(configuredConnectionString))
        throw new InvalidOperationException("Configure ConnectionStrings:DefaultConnection or DATABASE_URL.");

    return configuredConnectionString;
}

var renderPort = Environment.GetEnvironmentVariable("PORT");
if (int.TryParse(renderPort, out var port))
{
    builder.WebHost.UseUrls($"http://0.0.0.0:{port}");
}

MarketplaceSync.Services.Auth.SecretCipher.Configure(builder.Configuration["Security:EncryptionKey"]);

builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseNpgsql(databaseConnectionString));

// Las llaves de la sesión viven en la base: el disco del servidor se borra en cada despliegue o reinicio.
builder.Services.AddDataProtection().SetApplicationName("MarketplaceSync");
builder.Services.AddSingleton<Microsoft.Extensions.Options.IConfigureOptions<Microsoft.AspNetCore.DataProtection.KeyManagement.KeyManagementOptions>>(services =>
    new Microsoft.Extensions.Options.ConfigureOptions<Microsoft.AspNetCore.DataProtection.KeyManagement.KeyManagementOptions>(options =>
        options.XmlRepository = new DatabaseKeyRepository(services.GetRequiredService<IServiceScopeFactory>())));

// Cinco contraseñas equivocadas seguidas: hay que esperar 15 minutos.
builder.Services.AddIdentity<IdentityUser, IdentityRole>(options =>
    {
        options.Lockout.MaxFailedAccessAttempts = 5;
        options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
        options.Lockout.AllowedForNewUsers = true;
    })
    .AddEntityFrameworkStores<AppDbContext>()
    .AddErrorDescriber<SpanishIdentityErrorDescriber>()
    .AddDefaultTokenProviders();
builder.Services.Configure<DataProtectionTokenProviderOptions>(options => options.TokenLifespan = PasswordRecoveryService.LinkLifetime);
builder.Services.AddHostedService<PasswordRecoveryService>();

builder.Services.ConfigureApplicationCookie(options =>
{
    options.LoginPath = "/Account/Login";
    options.LogoutPath = "/Account/Logout";
    options.AccessDeniedPath = "/Account/AccessDenied";

    options.Cookie.Name = "MarketplaceSync.Auth";

    options.ExpireTimeSpan = TimeSpan.FromHours(8);

    options.SlidingExpiration = true;
});

builder.Services.AddHttpClient();
builder.Services.AddHttpClient("ScraperClient", client =>
{
    client.DefaultRequestHeaders.TryAddWithoutValidation(
        "User-Agent",
        "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36");
    client.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "en-US,en;q=0.9");
    client.Timeout = TimeSpan.FromSeconds(15);
});
builder.Services.AddMemoryCache();
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<IOrganizationContext, OrganizationContext>();

builder.Services.AddScoped<IMercadoLibreService, MercadoLibreService>();

builder.Services.AddScoped<
    IMercadoLibreOrderSyncService,
    MercadoLibreOrderSyncService>();

builder.Services.AddScoped<
    IMercadoLibreAuthService,
    MercadoLibreAuthService>();

builder.Services.AddScoped<MarketplaceJobsService>();
builder.Services.AddScoped<IInventoryService, InventoryService>();
builder.Services.AddScoped<IMercadoLibreBestSellerService, MercadoLibreBestSellerService>();
builder.Services.AddScoped<IMercadoLibreFeeService, MercadoLibreFeeService>();
builder.Services.AddSingleton<IMarketOpportunityAnalyzer, MarketOpportunityAnalyzer>();
builder.Services.AddScoped<IMarketRankingHistoryService, MarketRankingHistoryService>();
builder.Services.AddScoped<ICrossBorderPricingService, CrossBorderPricingService>();
builder.Services.AddHttpClient(ClaudeClient.HttpClientName, client =>
{
    client.Timeout = TimeSpan.FromSeconds(60);
});
builder.Services.AddSingleton<MarketplaceSync.Services.Ai.AiKeyStore>();
builder.Services.AddScoped<ClaudeClient>();
builder.Services.AddScoped<IProductAiEnricherService, ClaudeProductAiEnricherService>();
builder.Services.AddScoped<MarketplaceSync.Services.MercadoLibre.MercadoLibreListingClient>();
builder.Services.AddScoped<MarketplaceSync.Services.MercadoLibre.PublishGuard>();
builder.Services.AddScoped<MarketplaceSync.Services.MercadoLibre.CatalogMarketService>();
builder.Services.AddScoped<IListingAutopilotService, ListingAutopilotService>();
builder.Services.AddScoped<MarketplaceSync.Services.MercadoLibre.MercadoLibreItemEditorService>();
builder.Services.AddScoped<MarketplaceSync.Services.Metrics.MetricsService>();
builder.Services.AddScoped<MarketplaceSync.Services.Navigation.NavBadgeService>();
builder.Services.AddScoped<MarketplaceSync.Services.Agents.ImportAgentService>();
builder.Services.AddScoped<MarketplaceSync.Services.PostSale.PostSaleService>();
builder.Services.AddScoped<MarketplaceSync.Services.PostSale.BuyerBlacklistService>();
builder.Services.AddScoped<MarketplaceSync.Services.PostSale.ReturnRestockService>();
builder.Services.AddScoped<MarketplaceSync.Services.Photos.PhotoStudioService>();
builder.Services.AddScoped<MarketplaceSync.Services.Automation.AutomationService>();
builder.Services.AddScoped<MarketplaceSync.Services.MarketInsights.CompetitorService>();
builder.Services.AddScoped<MarketplaceSync.Services.Shipping.ShippingLabelService>();
builder.Services.AddScoped<MarketplaceSync.Services.MercadoLibre.IMercadoLibreListingSyncService, MarketplaceSync.Services.MercadoLibre.MercadoLibreListingSyncService>();
builder.Services.AddScoped<MarketplaceSync.Services.MercadoLibre.IStockSyncScheduler, MarketplaceSync.Services.MercadoLibre.StockSyncScheduler>();
builder.Services.AddScoped<MarketplaceSync.Services.Ai.ProductTitleTranslator>();
builder.Services.AddScoped<MarketplaceSync.Services.Inventory.InventoryLotService>();
builder.Services.AddScoped<MarketplaceSync.Services.Inventory.InventoryStatusService>();
builder.Services.AddScoped<MarketplaceSync.Services.Publishing.PublishReviewService>();
builder.Services.AddScoped<MarketplaceSync.Services.Publishing.ListingIncidentService>();
builder.Services.AddScoped<MarketplaceSync.Services.Products.DuplicateProductService>();
builder.Services.AddScoped<MarketplaceSync.Services.Products.VariantSplitService>();
builder.Services.AddScoped<MarketplaceSync.Services.Inventory.AppStockControlService>();
builder.Services.AddScoped<MarketplaceSync.Services.MarketInsights.CategoryDiscoveryService>();
builder.Services.AddScoped<MarketplaceSync.Services.Purchasing.RadarAutoPrepareService>();
builder.Services.AddHttpClient(MarketplaceSync.Services.Notifications.TelegramClient.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(20));
builder.Services.AddScoped<MarketplaceSync.Services.Notifications.TelegramClient>();
builder.Services.AddScoped<MarketplaceSync.Services.Notifications.TelegramNotificationService>();
builder.Services.AddScoped<MarketplaceSync.Services.MercadoLibre.IMercadoLibreQuestionService, MarketplaceSync.Services.MercadoLibre.MercadoLibreQuestionService>();

builder.Services.AddScoped<ISourcePriceMonitorService, SourcePriceMonitorService>();
builder.Services.AddScoped<SourceSearchQueryBuilder>();
builder.Services.AddScoped<IPurchaseRadarService, PurchaseRadarService>();

builder.Services.AddScoped<MarketplaceDetectorService>();

builder.Services.AddScoped<ProductExtractorService>();

builder.Services.AddScoped<EbayApiService>();
builder.Services.AddScoped<MarketplaceSync.Services.Products.SourceBarcodeService>();
builder.Services.AddScoped<MarketplaceSync.Services.Products.BarcodeLookupService>();
builder.Services.AddScoped<MarketplaceSync.Services.Products.AttributeAutoFillService>();
builder.Services.AddScoped<MarketplaceSync.Services.CrossBorder.ExchangeRateService>();
builder.Services.AddScoped<MarketplaceSync.Services.Automation.PublicationEconomics>();
builder.Services.AddScoped<MarketplaceSync.Services.Automation.BotActionService>();
builder.Services.AddScoped<MarketplaceSync.Services.Automation.RepricingService>();
builder.Services.AddScoped<MarketplaceSync.Services.Automation.WeeklyPurchaseService>();
builder.Services.AddScoped<MarketplaceSync.Services.Automation.OrderProfitService>();
builder.Services.AddScoped<MarketplaceSync.Services.MercadoLibre.CompatibilityService>();
builder.Services.AddScoped<MarketplaceSync.Services.Finance.FinanceReportService>();
builder.Services.AddScoped<MarketplaceSync.Services.MercadoLibre.PromotionService>();
builder.Services.AddScoped<MarketplaceSync.Services.Invoicing.FacturamaClient>();
builder.Services.AddScoped<MarketplaceSync.Services.Invoicing.InvoicingService>();
builder.Services.AddScoped<MarketplaceSync.Services.MercadoLibre.AdsService>();
builder.Services.AddScoped<MarketplaceSync.Services.MercadoLibre.BulkEditService>();
builder.Services.AddScoped<MarketplaceSync.Services.Ai.TitleQuality>();
builder.Services.AddScoped<MarketplaceSync.Services.Automation.HealthMonitorService>();
builder.Services.AddScoped<MarketplaceSync.Services.Purchasing.SupplyTripService>();
builder.Services.AddScoped<MarketplaceSync.Services.Purchasing.PackageTrackingService>();
builder.Services.AddScoped<MarketplaceSync.Services.Finance.MercadoPagoService>();
builder.Services.AddScoped<MarketplaceSync.Services.MercadoLibre.CatalogCompetitionService>();
builder.Services.AddScoped<MarketplaceSync.Services.MercadoLibre.ListingQualityService>();
builder.Services.AddScoped<MarketplaceSync.Services.MercadoLibre.AutoPriceService>();
builder.Services.AddScoped<MarketplaceSync.Services.MercadoLibre.ReviewService>();
builder.Services.AddScoped<MarketplaceSync.Services.MercadoLibre.QuantityPriceService>();
builder.Services.AddScoped<MarketplaceSync.Services.PostSale.MessageTemplateService>();
builder.Services.AddScoped<MarketplaceSync.Services.Notifications.TelegramAssistantService>();

builder.Services.AddScoped<MercadoLibreCategoryService>();

builder.Logging.AddProvider(new JobProblemLoggerProvider());
builder.Services.AddSingleton<JobRunFilter>();
builder.Services.AddHangfire((services, config) =>
{
    if (builder.Environment.IsDevelopment())
    {
        config.UseMemoryStorage();
    }
    else
    {
        config.UsePostgreSqlStorage(options =>
            options.UseNpgsqlConnection(databaseConnectionString));
    }
    config.UseFilter(services.GetRequiredService<JobRunFilter>());
});

builder.Services.AddHangfireServer();
builder.Services.AddHostedService<HangfireRecurringJobsRegistrationService>();

builder.Services.AddControllersWithViews();

builder.Services.AddSession();

var app = builder.Build();

if (migrateOnly || migrateAndRun)
{
    await using var scope = app.Services.CreateAsyncScope();
    var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    await dbContext.Database.MigrateAsync();
    var encrypted = await MarketplaceSync.Services.Auth.SecretCipher.EncryptExistingAsync(dbContext);
    if (encrypted > 0)
        app.Logger.LogInformation("Encrypted {Count} stored credentials.", encrypted);

    if (migrateOnly)
        return;
}

// La llave de IA puesta en la app queda lista desde el arranque.
await using (var scope = app.Services.CreateAsyncScope())
{
    try
    {
        await app.Services.GetRequiredService<MarketplaceSync.Services.Ai.AiKeyStore>().LoadAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }
    catch (Exception exception)
    {
        app.Logger.LogWarning(exception, "Could not read the saved AI key; using the server variable if there is one.");
    }
}

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Home/Error");

    app.UseHsts();
}

app.UseHttpsRedirection();

app.UseStaticFiles();

app.UseRouting();

app.UseSession();

app.UseAuthentication();

app.UseAuthorization();

if (app.Environment.IsDevelopment())
{
    app.UseHangfireDashboard("/hangfire");
}

app.MapControllers();

app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Home}/{action=Index}/{id?}");

app.Run();
