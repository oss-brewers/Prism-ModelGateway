using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace Prism.Gateway.Host;

/// <summary>Serves the operator console (src/Prism.Gateway.WebUI) under <c>/ui</c> when <c>Prism:Gateway:Host:WebUI</c> is true. The files are
/// static and need no authentication: the console calls <c>/manage</c> with the operator's own bearer token. A path under <c>/ui</c> that is not a
/// file falls back to the console's <c>index.html</c>, so a deep link works. Its responses carry a content security policy that allows only the
/// console's own origin.</summary>
internal static class WebUI
{
    /// <summary>The setting that switches the console on.</summary>
    public const string EnabledKey = "Prism:Gateway:Host:WebUI";

    /// <summary>The setting that names the folder of the built console; by default <c>wwwroot/ui</c> under the content root.</summary>
    public const string PathKey = "Prism:Gateway:Host:WebUIPath";

    /// <summary>The path the console is served under; the console is built with this base (vite.config.ts).</summary>
    public const string BasePath = "/ui";

    /// <summary>The headers of every response under <see cref="BasePath"/>.</summary>
    public static readonly IReadOnlyDictionary<string, string> SecurityHeaders = new Dictionary<string, string>
    {
        ["Content-Security-Policy"] = "default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self' data:; font-src 'self'; connect-src 'self'; " +
            "object-src 'none'; base-uri 'self'; form-action 'self'; frame-ancestors 'none'",
        ["X-Content-Type-Options"] = "nosniff",
        ["X-Frame-Options"] = "DENY",
        ["Referrer-Policy"] = "no-referrer",
        ["Cross-Origin-Opener-Policy"] = "same-origin",
        ["Permissions-Policy"] = "camera=(), microphone=(), geolocation=(), payment=()",
    };

    /// <summary>Maps the console when the configuration asks for it; otherwise maps nothing, so <c>/ui</c> answers 404.</summary>
    /// <param name="app">The application.</param>
    /// <returns>Whether the console was mapped.</returns>
    public static bool MapPrismGatewayWebUI(this WebApplication app)
    {
        if (!app.Configuration.GetValue(EnabledKey, false))
        {
            return false;
        }

        var root = app.Configuration[PathKey] is { Length: > 0 } configured
            ? Path.GetFullPath(configured, app.Environment.ContentRootPath)
            : Path.Combine(app.Environment.ContentRootPath, "wwwroot", "ui");
        if (!File.Exists(Path.Combine(root, "index.html")))
        {
            throw new InvalidOperationException($"{EnabledKey} is true, but the console is not built: {Path.Combine(root, "index.html")} does not exist. Build src/Prism.Gateway.WebUI, or set {PathKey}.");
        }

        var files = new PhysicalFileProvider(root);
        app.UseWhen(c => c.Request.Path.StartsWithSegments(BasePath), branch =>
        {
            branch.Use(async (context, next) =>
            {
                // /ui without its slash: the console's relative routes need the base with it.
                if (string.Equals(context.Request.Path.Value, BasePath, StringComparison.Ordinal))
                {
                    context.Response.Redirect(BasePath + "/" + context.Request.QueryString, permanent: false);
                    return;
                }

                context.Response.OnStarting(() =>
                {
                    foreach (var (name, value) in SecurityHeaders)
                    {
                        context.Response.Headers[name] = value;
                    }

                    return Task.CompletedTask;
                });
                await next(context);
            });
            branch.UseStaticFiles(new StaticFileOptions
            {
                FileProvider = files,
                RequestPath = BasePath,
                OnPrepareResponse = c =>
                {
                    // Hashed bundles never change; index.html and the rest are checked again, so a new release is picked up at once.
                    c.Context.Response.Headers.CacheControl = c.Context.Request.Path.StartsWithSegments(BasePath + "/assets")
                        ? "public, max-age=31536000, immutable"
                        : "no-cache";
                },
            });

            // A deep link: a path under /ui that no file answers gets the console, which routes on the client. A missing asset is a 404. This is the
            // end of the branch, not an endpoint, so a path with a dot in it (a tenant id) still reaches the console, and no gateway route is shadowed.
            branch.Run(async context =>
            {
                if (context.Request.Path.StartsWithSegments(BasePath + "/assets") || !HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method))
                {
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }

                context.Response.ContentType = "text/html; charset=utf-8";
                context.Response.Headers.CacheControl = "no-cache";
                await context.Response.SendFileAsync(files.GetFileInfo("index.html"));
            });
        });

        return true;
    }
}
