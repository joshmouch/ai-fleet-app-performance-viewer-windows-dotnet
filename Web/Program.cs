using PerformanceViewer.Web;
using PerformanceViewer;
using Microsoft.Extensions.Configuration.Json;

var builder = WebApplication.CreateBuilder(args);
var validationFile = builder.Configuration["Validation:SettingsFile"] ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
    "AIFleetPerformanceViewerShell", "Validation", "appsettings.json");
if (File.Exists(validationFile))
{
    var settings = new JsonConfigurationSource { Path = validationFile, Optional = true };
    settings.ResolveFileProvider();
    builder.Configuration.Sources.Insert(0, settings);
}
var port = builder.Configuration.GetValue("ViewerPort", 5217);
builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
builder.Configuration["AllowedHosts"] = "localhost;127.0.0.1";
builder.Services.AddRazorComponents().AddInteractiveServerComponents();
builder.Services.AddSingleton<WindowSources>();
builder.Services.AddSingleton<ValidationProviders>();
builder.Services.AddHttpClient("validation")
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddHttpClient("file-history").ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddSingleton<PerformanceViewer.Components.IFileHistory, ClickHouseFileHistory>();
builder.Services.AddHttpClient("metric-history").ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddSingleton<PerformanceViewer.Components.IMetricTimelines, PrometheusTimelines>();
builder.Services.AddResponseCompression(options =>
{
    // dotnet watch injects its browser refresh script into the development HTML response.
    if (builder.Environment.IsDevelopment())
        options.MimeTypes = Microsoft.AspNetCore.ResponseCompression.ResponseCompressionDefaults.MimeTypes
            .Where(type => !type.Equals("text/html", StringComparison.OrdinalIgnoreCase));
});
builder.Services.AddHostedService(services => services.GetRequiredService<WindowSources>());
var app = builder.Build();
app.UseResponseCompression();
app.UseAntiforgery();
app.MapStaticAssets();
app.MapGet("/api/validation", (ValidationProviders providers) => providers.List());
app.MapPost("/api/validation/{provider}", async (string provider, bool? extended, ValidationProviders providers, CancellationToken stop) =>
{
    if (!providers.Contains(provider) || extended == true && provider != "resource-monitor-disk")
        return Results.NotFound();
    return Results.Json(await providers.RunAsync(provider, stop, extended == true));
});
app.MapGet("/api/history/sources", (PerformanceViewer.Components.IFileHistory history, CancellationToken stop) => history.SourcesAsync(stop));
app.MapGet("/api/history/window", async (string source, DateTimeOffset at, PerformanceViewer.Components.IFileHistory history, CancellationToken stop) =>
{
    try
    {
        var window = await history.ReadAsync(source, at, stop);
        return window == null ? Results.NoContent() : Results.Json(window);
    }
    catch (KeyNotFoundException) { return Results.NotFound(); }
    catch (InvalidDataException e) { return Results.Problem(e.Message, statusCode: 422); }
    catch (ArgumentOutOfRangeException) { return Results.BadRequest(); }
    catch (HttpRequestException) { return Results.Problem("History database unavailable.", statusCode: 503); }
});
app.MapGet("/api/metrics/{resource}", async (string resource, PerformanceViewer.Components.IMetricTimelines history, CancellationToken stop) =>
{
    if (resource is not ("cpu" or "disk")) return Results.NotFound();
    try
    {
        var result = await history.ReadAsync(resource == "disk", stop);
        return result == null ? Results.NoContent() : Results.Json(result);
    }
    catch (Exception ex) when (ex is HttpRequestException or InvalidDataException or System.Text.Json.JsonException)
    { return Results.Problem("Metric history is unavailable.", statusCode: 503); }
});
app.MapGet("/api/windows", (WindowSources sources, HttpContext context) =>
{
    var snapshot = sources.Read();
    context.Response.Headers.CacheControl = "private, no-cache";
    context.Response.Headers.ETag = snapshot.Tag;
    if (context.Request.GetTypedHeaders().IfNoneMatch?.Any(t => t.Tag == snapshot.Tag || t.Tag == "*") == true)
        return Results.StatusCode(StatusCodes.Status304NotModified);
    return Results.Json(snapshot.Windows);
});
app.MapGet("/_viewer/info", () => Results.Text("performance-viewer"));
if (builder.Configuration["ViewerInstance"] is { Length: > 0 } instance)
{
    bool Owned(HttpContext context) => string.Equals(context.Request.Headers["X-Viewer-Instance"], instance, StringComparison.Ordinal);
    app.MapGet("/_viewer/ready", (HttpContext context) =>
    {
        if (!Owned(context)) return Results.NotFound();
        context.Response.Headers[ViewerStartupProtocol.Header] = ViewerStartupProtocol.Version;
        return Results.Text(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
    });
    app.MapPost("/_viewer/exit", (HttpContext context) =>
    {
        if (!Owned(context)) return Results.NotFound();
        context.Response.OnCompleted(() =>
        {
            app.Lifetime.StopApplication();
            return Task.CompletedTask;
        });
        return Results.NoContent();
    });
}
app.MapRazorComponents<App>().AddInteractiveServerRenderMode();
app.Run();
