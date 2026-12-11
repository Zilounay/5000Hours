using _5000Hours.Components;
using _5000Hours.Configuration;
using _5000Hours.Data;
using _5000Hours.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);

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
builder.Services.AddSingleton<WikiRecentChangesClient>();
builder.Services.AddSingleton<WikiChangeMonitor>();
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
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.Run();
