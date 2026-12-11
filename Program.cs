using _5000Hours.Components;
using _5000Hours.Configuration;
using _5000Hours.Data;
using _5000Hours.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

const string importWikiArgument = "--import-tarkov-wiki";
const string syncPricesArgument = "--sync-tarkov-prices";
var importWikiRequested = args.Contains(importWikiArgument, StringComparer.Ordinal);
var syncPricesRequested = args.Contains(syncPricesArgument, StringComparer.Ordinal);
var builderArguments = args
    .Where(argument => !StringComparer.Ordinal.Equals(argument, importWikiArgument)
        && !StringComparer.Ordinal.Equals(argument, syncPricesArgument))
    .ToArray();
var builder = WebApplication.CreateBuilder(builderArguments);

// Add services to the container.
builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

var databasePathSetting = builder.Configuration["Catalog:DatabasePath"]
    ?? Path.Combine("App_Data", "5000Hours.db");
var databasePath = Path.GetFullPath(databasePathSetting, builder.Environment.ContentRootPath);
Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);

var imageDirectorySetting = builder.Configuration["Catalog:ImageDirectory"]
    ?? Path.Combine("App_Data", "images");
var imageDirectory = Path.GetFullPath(imageDirectorySetting, builder.Environment.ContentRootPath);
Directory.CreateDirectory(imageDirectory);

builder.Services.AddDbContextFactory<CatalogDbContext>(options =>
    options.UseSqlite($"Data Source={databasePath}"));
builder.Services.AddOptions<WikiSyncOptions>()
    .Bind(builder.Configuration.GetSection("WikiSync"))
    .Validate(options => Uri.TryCreate(options.ApiUrl, UriKind.Absolute, out _),
        "WikiSync:ApiUrl must be an absolute URL.")
    .Validate(options => options.DailyRunHourUtc is >= 0 and <= 23,
        "WikiSync:DailyRunHourUtc must be between 0 and 23.")
    .ValidateOnStart();
builder.Services.AddHttpClient("tarkov-wiki", (serviceProvider, client) =>
{
    var options = serviceProvider.GetRequiredService<IOptions<WikiSyncOptions>>().Value;
    client.BaseAddress = new Uri(options.ApiUrl);
    client.DefaultRequestHeaders.UserAgent.ParseAdd("5000Hours/1.0");
    client.Timeout = TimeSpan.FromSeconds(60);
});
builder.Services.AddHttpClient("tarkov-price-data", client =>
{
    client.BaseAddress = new Uri("https://json.tarkov.dev/");
    client.DefaultRequestHeaders.UserAgent.ParseAdd("5000Hours/1.0");
    client.Timeout = TimeSpan.FromSeconds(120);
});
builder.Services.AddSingleton<WikiRecentChangesClient>();
builder.Services.AddSingleton<WikiChangeMonitor>();
builder.Services.AddSingleton<WikiCatalogApiClient>();
builder.Services.AddSingleton<TarkovTraderPriceSyncClient>();
builder.Services.AddSingleton<WikiCatalogImporter>();
builder.Services.AddSingleton<QuizQuestionGenerator>();
builder.Services.AddHostedService<DailyWikiSyncService>();
builder.Services.AddSingleton<SyncClockService>();
builder.Services.AddHostedService(serviceProvider =>
    serviceProvider.GetRequiredService<SyncClockService>());

var app = builder.Build();

await using (var scope = app.Services.CreateAsyncScope())
{
    var dbContextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<CatalogDbContext>>();
    await using var dbContext = await dbContextFactory.CreateDbContextAsync();
    await dbContext.Database.MigrateAsync();
}

if (importWikiRequested)
{
    var importer = app.Services.GetRequiredService<WikiCatalogImporter>();
    await importer.ImportInitialCatalogAsync(CancellationToken.None);
    return;
}

if (syncPricesRequested)
{
    var priceSync = app.Services.GetRequiredService<TarkovTraderPriceSyncClient>();
    await priceSync.SyncPricesAsync(CancellationToken.None);
    return;
}

// Configure the HTTP request pipeline.
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    // The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
    app.UseHsts();
}
app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
app.UseHttpsRedirection();

app.UseAntiforgery();

app.MapStaticAssets();
app.MapGet("/catalog-images/{pageId:long}", async (
    long pageId,
    IDbContextFactory<CatalogDbContext> dbContextFactory,
    HttpContext httpContext,
    CancellationToken cancellationToken) =>
{
    await using var dbContext = await dbContextFactory.CreateDbContextAsync(cancellationToken);
    var storageKey = await dbContext.CatalogItems
        .Where(item => item.PageId == pageId)
        .Select(item => item.ImageStorageKey)
        .FirstOrDefaultAsync(cancellationToken);
    if (string.IsNullOrWhiteSpace(storageKey))
    {
        return Results.NotFound();
    }

    var imagePath = Path.Combine(imageDirectory, Path.GetFileName(storageKey));
    if (!File.Exists(imagePath))
    {
        return Results.NotFound();
    }

    var contentType = Path.GetExtension(imagePath).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".webp" => "image/webp",
        ".gif" => "image/gif",
        ".svg" => "image/svg+xml",
        _ => null
    };
    if (contentType is null)
    {
        return Results.NotFound();
    }

    httpContext.Response.Headers["X-Content-Type-Options"] = "nosniff";
    httpContext.Response.Headers["Cache-Control"] = "public, max-age=86400";
    if (contentType == "image/svg+xml")
    {
        httpContext.Response.Headers["Content-Security-Policy"] = "default-src 'none'; sandbox";
    }

    return Results.File(imagePath, contentType);
});
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.Run();
