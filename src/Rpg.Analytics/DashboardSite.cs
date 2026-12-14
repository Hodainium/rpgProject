using Microsoft.AspNetCore.Http.Headers;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using Rpg.Contracts.Analytics;

namespace Rpg.Analytics;

/// <summary>
/// Spec live-dashboard L3, L18 (slice 7, PR 2): Analytics serves the dashboard's built files from <c>Analytics:DashboardPath</c>,
/// on the same origin as its API, so there is no CORS, no proxy and no other container. The files are anonymous (sign-in happens
/// in the page); every API route keeps its own role check. Page paths without a file fall back to <c>index.html</c>, never under
/// <c>/api/</c>, <c>/health/</c> or <c>/metrics</c> (F14). With no path set, or a folder that does not exist, there is no site
/// and no <c>dashboard-config</c> (F15). Files are read from disk on every request, so a rebuild goes live without a restart.
/// </summary>
public static class DashboardSite
{
    public const string ConfigPath = "/api/v1/analytics/dashboard-config";
    public const string IndexFile = "index.html";

    /// <summary>Hashed build output (Vite's <c>assets/</c>): its names change with its content, so it is cached for a year.</summary>
    public static readonly PathString AssetsPath = new("/assets");

    /// <summary>The paths the page fallback never answers (F14).</summary>
    private static readonly PathString[] Reserved = [new("/api"), new("/health"), new("/metrics")];

    public static bool IsReserved(PathString path) => Reserved.Any(path.StartsWithSegments);

    /// <summary>The site's folder, absolute (a relative path is under the content root); null when not set or not there.</summary>
    public static string? ResolveRoot(AnalyticsOptions options, IHostEnvironment environment)
    {
        if (string.IsNullOrWhiteSpace(options.DashboardPath))
        {
            return null;
        }

        var root = Path.GetFullPath(Path.Combine(environment.ContentRootPath, options.DashboardPath));
        return Directory.Exists(root) ? root : null;
    }

    /// <summary>What the dashboard reads before it can sign in (L18): the realm, the public client id and the Grafana link.</summary>
    public static DashboardConfig Config(DashboardOptions dashboard, AuthOptions auth) => new(
        string.IsNullOrWhiteSpace(dashboard.Authority) ? auth.Issuer : dashboard.Authority.TrimEnd('/'),
        dashboard.ClientId,
        string.IsNullOrWhiteSpace(dashboard.GrafanaUrl) ? null : dashboard.GrafanaUrl);

    /// <summary>
    /// The page's Content-Security-Policy (L3): scripts, styles, fonts and images from its own origin only; connections to its own
    /// origin and to Keycloak's (the token endpoint); never framed. Inline styles are allowed (React's and the chart's
    /// <c>style</c> attributes); inline scripts are not.
    /// </summary>
    public static string ContentSecurityPolicy(string authority)
    {
        var keycloak = new Uri(authority).GetLeftPart(UriPartial.Authority);
        return "default-src 'none'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; font-src 'self'; "
               + $"connect-src 'self' {keycloak}; form-action 'self' {keycloak}; base-uri 'none'; frame-ancestors 'none'; object-src 'none'";
    }

    /// <summary>
    /// Before routing: the static files of <see cref="Resolve"/>'s site (not under the reserved paths). After the API routes: <see cref="MapDashboardSite"/>. Does
    /// nothing when there is no site.
    /// </summary>
    public static void UseDashboardFiles(this WebApplication app, Files? site)
    {
        if (site is null)
        {
            return;
        }

        var files = new StaticFileOptions
        {
            FileProvider = site.Provider,
            ContentTypeProvider = new FileExtensionContentTypeProvider(),
            OnPrepareResponse = context =>
            {
                if (context.File.Name == IndexFile)
                {
                    PageHeaders(context.Context.Response, site.Csp);
                }
                else
                {
                    FileHeaders(context.Context);
                }
            },
        };
        app.UseWhen(context => !IsReserved(context.Request.Path), branch => branch.UseStaticFiles(files));
    }

    /// <summary><c>dashboard-config</c> (anonymous) and the page fallback, mapped after every API route.</summary>
    public static void MapDashboardSite(this WebApplication app, Files? site)
    {
        if (site is null)
        {
            return;
        }

        app.MapGet(ConfigPath, (IOptions<AnalyticsOptions> options, IOptions<AuthOptions> auth) =>
            Results.Ok(Config(options.Value.Dashboard, auth.Value))).AllowAnonymous();

        // A page path (no file extension: the "nonfile" constraint) is the app's own route: index.html answers it. A missing asset
        // ("/assets/x.js") is a plain 404. GET and HEAD only, so a POST to a mapped API route still answers 405.
        app.MapFallback("{*path:nonfile}", (HttpContext context) =>
        {
            if (IsReserved(context.Request.Path))
            {
                return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Not found");
            }

            var index = site.Provider.GetFileInfo(IndexFile);
            if (!index.Exists || index.PhysicalPath is null)
            {
                return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Not found",
                    detail: "The dashboard is not built (tools/dashboard.sh build).");
            }

            PageHeaders(context.Response, site.Csp);
            return Results.File(index.PhysicalPath, "text/html; charset=utf-8");
        }).WithMetadata(new HttpMethodMetadata([HttpMethods.Get, HttpMethods.Head])).AllowAnonymous();
    }

    private static void PageHeaders(HttpResponse response, string csp)
    {
        var headers = response.Headers;
        headers.CacheControl = "no-cache";
        headers.ContentSecurityPolicy = csp;
        headers.XContentTypeOptions = "nosniff";
        headers["Referrer-Policy"] = "no-referrer";
    }

    private static void FileHeaders(HttpContext context)
    {
        var headers = context.Response.GetTypedHeaders();
        headers.CacheControl = context.Request.Path.StartsWithSegments(AssetsPath)
            ? new CacheControlHeaderValue { Public = true, MaxAge = TimeSpan.FromDays(365), Extensions = { new NameValueHeaderValue("immutable") } }
            : new CacheControlHeaderValue { NoCache = true };
        context.Response.Headers.XContentTypeOptions = "nosniff";
    }

    /// <summary>The site's files and its policy; resolved once at start (<see cref="Resolve"/>).</summary>
    public sealed record Files(PhysicalFileProvider Provider, string Csp);

    /// <summary>The site of this application, or null when there is none (logged either way when a path is set).</summary>
    public static Files? Resolve(WebApplication app)
    {
        var options = app.Services.GetRequiredService<IOptions<AnalyticsOptions>>().Value;
        var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(DashboardSite));
        if (ResolveRoot(options, app.Environment) is { } root)
        {
            var config = Config(options.Dashboard, app.Services.GetRequiredService<IOptions<AuthOptions>>().Value);
            logger.LogInformation("Serving the dashboard from {Root}", root);
            return new Files(new PhysicalFileProvider(root), ContentSecurityPolicy(config.Authority));
        }

        if (!string.IsNullOrWhiteSpace(options.DashboardPath))
        {
            logger.LogWarning("Analytics:DashboardPath {Path} is not a folder: no dashboard is served", options.DashboardPath);
        }

        return null;
    }
}

/// <summary>Configuration section <c>Analytics:Dashboard</c> (spec live-dashboard 3.5): what <c>dashboard-config</c> answers.</summary>
public sealed class DashboardOptions
{
    /// <summary>The Keycloak realm the dashboard signs in at; empty: the realm Analytics validates tokens against (<c>Auth:Authority</c>).</summary>
    public string Authority { get; set; } = "";

    /// <summary>The dashboard's public client (L5).</summary>
    public string ClientId { get; set; } = "rpg-dashboard";

    /// <summary>The header's "Open Grafana" link; empty hides it.</summary>
    public string GrafanaUrl { get; set; } = "http://127.0.0.1:3000/d/rpg-overview";

    /// <summary>Null when valid: absolute http(s) URLs (the Grafana link lands in an <c>href</c>), a client id.</summary>
    public string? Problem() =>
        !string.IsNullOrWhiteSpace(Authority) && !IsHttpUrl(Authority) ? "Analytics:Dashboard:Authority is an absolute http(s) URL."
        : string.IsNullOrWhiteSpace(ClientId) ? "Analytics:Dashboard:ClientId is set."
        : !string.IsNullOrWhiteSpace(GrafanaUrl) && !IsHttpUrl(GrafanaUrl) ? "Analytics:Dashboard:GrafanaUrl is an absolute http(s) URL or empty."
        : null;

    private static bool IsHttpUrl(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https";
}
