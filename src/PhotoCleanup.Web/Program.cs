using Microsoft.EntityFrameworkCore;
using PhotoCleanup.Core.Data;
using PhotoCleanup.Core.Options;
using PhotoCleanup.Core.Safety;
using PhotoCleanup.Core.Video;
using PhotoCleanup.Web.Components;
using PhotoCleanup.Web.Endpoints;
using PhotoCleanup.Web.Services;

var builder = WebApplication.CreateBuilder(args);

// Single-user tool bound to loopback. No authentication, and no listener reachable off-box.
builder.WebHost.UseUrls("http://127.0.0.1:5178");

// REQUIRED for the UI to be interactive.
//
// blazor.web.js is not a file in wwwroot - it is a "static web asset" contributed by the
// framework packages. WebApplicationBuilder wires those up automatically ONLY when the
// environment is Development. `dotnet run` without a launchSettings.json defaults to
// Production, in which case /_framework/blazor.web.js 404s, the interactive circuit never
// starts, and every page renders as inert prerendered HTML: buttons visibly present, clicks
// doing absolutely nothing, and no error anywhere. Calling this explicitly makes the app
// behave identically in every environment.
builder.WebHost.UseStaticWebAssets();

var connectionString = builder.Configuration.GetConnectionString("PhotoCleanup")
    ?? throw new InvalidOperationException("ConnectionStrings:PhotoCleanup is not configured.");

var options = builder.Configuration.GetSection(PhotoCleanupOptions.SectionName)
                                   .Get<PhotoCleanupOptions>() ?? new PhotoCleanupOptions();
if (options.CpuConcurrency <= 0) options.CpuConcurrency = Environment.ProcessorCount;
builder.Services.AddSingleton(options);

// A factory rather than a scoped context: the scan pipeline runs outside any request scope and
// needs to open and close contexts on its own schedule.
builder.Services.AddDbContextFactory<PhotoCleanupDbContext>(o => o
    .UseSqlServer(connectionString, sql => sql.CommandTimeout(0)));

builder.Services.AddSingleton<ScanCoordinator>();
builder.Services.AddSingleton<DashboardStats>();

// Singletons on purpose. Both create their own DbContext per operation from the factory above,
// so neither can be caught out by a Blazor circuit scope being disposed underneath a long call -
// moving thousands of files takes minutes.
builder.Services.AddSingleton<PlanBuilder>();
builder.Services.AddSingleton<QuarantineService>();
builder.Services.AddSingleton(sp => new FfmpegLocator(
    sp.GetRequiredService<PhotoCleanupOptions>().FfmpegDirectory));

builder.Services.AddRazorComponents().AddInteractiveServerComponents();

var app = builder.Build();

// Schema is applied on startup: this is a personal tool, not a deployment with a migration gate.
{
    var factory = app.Services.GetRequiredService<IDbContextFactory<PhotoCleanupDbContext>>();
    await using var db = await factory.CreateDbContextAsync();
    await db.Database.MigrateAsync();
}

app.UseStaticFiles();
app.UseAntiforgery();
app.MapThumbnails();
app.MapDiagnostics();
app.MapRazorComponents<App>().AddInteractiveServerRenderMode();

app.Run();
