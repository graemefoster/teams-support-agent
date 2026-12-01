using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Options;

namespace TeamsSupport.Web;

/// <summary>Serves the built companion SPA with an <c>index.html</c> fallback for client routes.</summary>
public static class SpaHosting
{
    /// <summary>
    /// Serves the SPA from <c>WEB_DIST</c>, else <c>wwwroot</c>, else <c>../../web/dist</c>,
    /// when that folder exists.
    /// </summary>
    public static WebApplication UseCompanionSpa(this WebApplication app)
    {
        var root = SpaRoot(app);
        if (!Directory.Exists(root))
        {
            return app;
        }
        var files = new PhysicalFileProvider(root);
        app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = files });
        app.UseStaticFiles(new StaticFileOptions { FileProvider = files });
        app.MapFallbackToFile("{**path:nonfile}", "index.html", new StaticFileOptions { FileProvider = files });
        return app;
    }

    /// <summary>Chooses the SPA folder.</summary>
    private static string SpaRoot(WebApplication app)
    {
        var configured = app.Services.GetRequiredService<IOptions<BrokerHostOptions>>().Value.WebDist;
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return Path.GetFullPath(configured);
        }
        return Directory.Exists(app.Environment.WebRootPath)
            ? app.Environment.WebRootPath
            : Path.GetFullPath(Path.Combine(app.Environment.ContentRootPath, "..", "..", "web", "dist"));
    }
}
