using System.Security.Cryptography;
using System.Threading.RateLimiting;
using Mes.Models;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Caching.Memory;

namespace Mes.Dashboard.Web;

internal static class DashboardSite
{
    private const string CookieName = "__Host-MesDashboard";
    private static readonly CookieOptions Cookie = new()
    {
        HttpOnly = true, Secure = true, SameSite = SameSiteMode.Strict, Path = "/", IsEssential = true
    };
    private sealed record Credentials(string? Account, string? Password);

    internal static WebApplication Build(WebApplicationBuilder builder, IDashboardBackend backend)
    {
        builder.Services.AddMemoryCache(options => options.SizeLimit = 10000);
        builder.Services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.AddPolicy("login", context => RateLimitPartition.GetFixedWindowLimiter(
                context.Connection.RemoteIpAddress, _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = 10, Window = TimeSpan.FromMinutes(1)
                }));
        });

        var app = builder.Build();
        var log = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(DashboardSite).FullName!);
        var sessions = app.Services.GetRequiredService<IMemoryCache>();
        app.Use(async (context, next) =>
        {
            var headers = context.Response.Headers;
            headers.CacheControl = "no-store";
            headers.XContentTypeOptions = "nosniff";
            headers["Referrer-Policy"] = "no-referrer";
            headers.ContentSecurityPolicy = "default-src 'none'; base-uri 'none'; frame-ancestors 'none'; " +
                "form-action 'none'; script-src 'self'; style-src 'self' 'unsafe-inline'; connect-src 'self'; img-src 'self' data:";

            var request = context.Request;
            if (!request.IsHttps)
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            if (HttpMethods.IsPost(request.Method))
            {
                var origin = request.Headers.Origin.ToString();
                if (request.Headers["X-Dashboard"] != "1" ||
                    (origin.Length != 0 && !origin.Equals($"https://{request.Host}", StringComparison.OrdinalIgnoreCase)))
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }
                if (!request.HasJsonContentType())
                {
                    context.Response.StatusCode = StatusCodes.Status415UnsupportedMediaType;
                    return;
                }
            }

            try { await next(context); }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { }
            catch (Exception ex) when (!context.Response.HasStarted)
            {
                context.Response.StatusCode = ex switch
                {
                    UnauthorizedAccessException => StatusCodes.Status403Forbidden,
                    KeyNotFoundException => StatusCodes.Status404NotFound,
                    BadHttpRequestException bad => bad.StatusCode,
                    _ => StatusCodes.Status503ServiceUnavailable
                };
                if (context.Response.StatusCode == StatusCodes.Status503ServiceUnavailable)
                    log.LogError("看板请求失败，跟踪 ID：{TraceId}", context.TraceIdentifier);
            }
        });
        app.UseRateLimiter();

        void Invalidate(HttpContext context)
        {
            if (context.Request.Cookies[CookieName] is { } key) sessions.Remove(key);
            context.Response.Cookies.Delete(CookieName, Cookie);
        }

        app.MapPost("/api/login", async (HttpContext context, Credentials input) =>
        {
            if (string.IsNullOrWhiteSpace(input.Account) || input.Account.Trim().Length > 64 ||
                string.IsNullOrEmpty(input.Password)) return Results.Unauthorized();
            var user = await backend.VerifyAsync(input.Account, input.Password);
            if (user == null) return Results.Unauthorized();
            var permissions = await backend.PermissionsAsync(user);
            if (permissions == null) return Results.Unauthorized();
            if (!CanView(permissions)) return Results.StatusCode(StatusCodes.Status403Forbidden);

            if (context.Request.Cookies[CookieName] is { } old) sessions.Remove(old);
            var key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            sessions.Set(key, user, new MemoryCacheEntryOptions
            {
                Size = 1, SlidingExpiration = TimeSpan.FromMinutes(30),
                AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(8)
            });
            context.Response.Cookies.Append(CookieName, key, Cookie);
            return Results.NoContent();
        }).RequireRateLimiting("login");

        app.MapPost("/api/logout", (HttpContext context) =>
        {
            Invalidate(context);
            return Results.NoContent();
        });

        async Task<IResult> ReadAsync(HttpContext context, Guid? id)
        {
            var key = context.Request.Cookies[CookieName];
            if (key == null || !sessions.TryGetValue<SessionUser>(key, out var user) || user == null)
                return Results.Unauthorized();

            var permissions = await backend.PermissionsAsync(user);
            if (permissions == null || !CanView(permissions))
            {
                Invalidate(context);
                return permissions == null ? Results.Unauthorized() : Results.StatusCode(StatusCodes.Status403Forbidden);
            }
            if (id.HasValue)
                return Results.Ok(await backend.SnapshotAsync(permissions, id.Value, context.RequestAborted));

            var published = await backend.PublishedAsync(permissions);
            return Results.Ok(published.Where(report => report.Published));
        }

        app.MapGet("/api/reports", Task<IResult> (HttpContext context) => ReadAsync(context, null));
        app.MapGet("/api/reports/{id:guid}", (HttpContext context, Guid id) => ReadAsync(context, id));
        MapViewer(app);
        return app;
    }

    private static bool CanView(List<string> permissions) =>
        permissions.Contains(DashboardPermissions.View, StringComparer.OrdinalIgnoreCase);

    private static void MapViewer(WebApplication app)
    {
        // 不挂载通用静态文件目录，即使输出目录存在设计器残留文件也不能访问。
        var root = Path.Combine(AppContext.BaseDirectory, "wwwroot");
        void Map(string route, string file, string type) =>
            app.MapGet(route, () => Results.File(Path.Combine(root, file), type));

        Map("/", "index.html", "text/html; charset=utf-8");
        Map("/index.html", "index.html", "text/html; charset=utf-8");
        Map("/style.css", "style.css", "text/css");
        Map("/app.js", "app.js", "text/javascript");
        Map("/viewer.js", "viewer.js", "text/javascript");
        Map("/vendor/echarts.min.js", "vendor/echarts.min.js", "text/javascript");
        var vendor = Path.Combine(root, "vendor");
        foreach (var file in Directory.EnumerateFiles(vendor, "*.txt"))
            Map("/vendor/" + Path.GetFileName(file), file, "text/plain; charset=utf-8");
    }
}
