using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Threading.RateLimiting;
using Mes.Collector;
using Mes.DAL;
using Mes.Devices;
using Mes.Models;

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args, ContentRootPath = AppContext.BaseDirectory
});
var config = builder.Configuration;
var address = IPAddress.Parse(config["Service:Address"] ?? "127.0.0.1");
var port = config.GetValue("Service:Port", 7443);
var certificate = config["Service:Certificate"];
var connection = config.GetConnectionString("Default");
#if DEBUG
// 本机调试配置不进入仓库；不覆盖显式部署配置，也不用于局域网监听。
if (IPAddress.IsLoopback(address))
{
    var localPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "IndustrialMES", "Collector", "appsettings.json");
    using var local = new ConfigurationManager();
    local.AddJsonFile(localPath, optional: true, reloadOnChange: false);
    certificate ??= local["Service:Certificate"];
    connection ??= local.GetConnectionString("Default");
}
#endif
if (string.IsNullOrWhiteSpace(certificate))
    throw new InvalidOperationException("请配置 Service:Certificate 为 HTTPS 证书路径。");
if (string.IsNullOrWhiteSpace(connection))
    throw new InvalidOperationException("请为工业采集服务配置 ConnectionStrings:Default，连接到 MES 数据库。");
SqlSugarSetup.Init(connection);
builder.WebHost.ConfigureKestrel(server =>
{
    server.Limits.MaxRequestBodySize = 256 * 1024;
    server.Listen(address, port, listener =>
    {
#if DEBUG
        const string storePath = @"Cert:\CurrentUser\My\";
        if (IPAddress.IsLoopback(address) && certificate.StartsWith(storePath, StringComparison.OrdinalIgnoreCase))
        {
            using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
            store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
            var cert = store.Certificates.Find(X509FindType.FindByThumbprint, certificate[storePath.Length..],
                validOnly: false).OfType<X509Certificate2>().FirstOrDefault();
            if (cert == null || !cert.HasPrivateKey || cert.NotBefore > DateTime.Now || cert.NotAfter <= DateTime.Now ||
                !cert.MatchesHostname("localhost"))
                throw new InvalidOperationException("本机 HTTPS 证书不可用，请检查证书指纹、有效期、私钥和 localhost 域名。");
            listener.UseHttps(cert);
            return;
        }
#endif
        listener.UseHttps(certificate, config["Service:CertificatePassword"]);
    });
});
builder.Services.AddWindowsService(options => options.ServiceName = "MesIndustrial");
builder.Services.AddMemoryCache();
builder.Services.AddSingleton<Access>();
builder.Services.AddSingleton<DeviceBus>();
builder.Services.AddSingleton<IIndustrialStore, IndustrialStore>();
builder.Services.AddSingleton(_ =>
{
    var directory = config["Service:DataDirectory"] ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "IndustrialMES", "Collector");
    Directory.CreateDirectory(directory);
    return new LocalQueue(Path.Combine(directory, "queue.db"), config.GetValue("Service:MaxSamples", 500000));
});
builder.Services.AddSingleton<Collector>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<Collector>());
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = 429;
    options.AddPolicy("credentials", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 20, Window = TimeSpan.FromMinutes(1)
        }));
});

var app = builder.Build();
app.UseRateLimiter();
app.Use(async (context, next) =>
{
    if (!context.Request.IsHttps) { context.Response.StatusCode = 403; return; }
    context.Response.Headers.CacheControl = "no-store";
    try { await next(context); }
    catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { }
    catch (Exception ex) when (!context.Response.HasStarted)
    {
        var (status, message) = ex switch
        {
            BadHttpRequestException { StatusCode: 401 } => (401, "请重新登录采集服务。"),
            UnauthorizedAccessException => (403, "账号或授权无效，或没有操作权限。"),
            RequestRejected => (409, ex.Message),
            BadHttpRequestException => (400, "请求格式错误。"),
            _ => (503, "服务或数据库不可用，请检查采集服务日志。")
        };
        if (status == 503) app.Logger.LogError(ex, "采集接口调用失败 {Path}", context.Request.Path);
        context.Response.StatusCode = status;
        await context.Response.WriteAsJsonAsync(message);
    }
});

app.MapPost("/login", async (Credentials input, Access access) =>
    Results.Json(await access.LoginAsync(input))).RequireRateLimiting("credentials");
app.MapPost("/logout", (HttpContext ctx, Access access) => access.Logout(ctx));
app.MapGet("/status", async (HttpContext ctx, Access access, Collector collector) =>
{
    var actor = await access.AuthorizeAsync(ctx);
    if (!actor.Has(Industrial.Collect)) actor.Require(Industrial.Control);
    return collector.Status(actor.Has(Industrial.Collect));
});
app.MapPost("/devices", async (HttpContext ctx, DeviceConfig config, Access access, Collector collector) =>
{
    var actor = await access.AuthorizeAsync(ctx, Industrial.Collect, Industrial.Configure);
    await collector.SaveAsync(config, actor.Name);
});
app.MapPost("/probe", async (HttpContext ctx, DeviceAction action, Access access, Collector collector) =>
{
    await access.AuthorizeAsync(ctx, Industrial.Collect, Industrial.Configure);
    return await collector.ProbeAsync(action, ctx.RequestAborted);
});
app.MapPost("/run", async (HttpContext ctx, RunRequest action, Access access, Collector collector) =>
{
    var actor = await access.AuthorizeAsync(ctx, Industrial.Collect, Industrial.StartStop);
    await collector.RunAsync(action, actor.Name, ctx.RequestAborted);
});
app.MapPost("/write", async (HttpContext ctx, PlcRequest action, Access access, Collector collector) =>
{
    var actor = await access.AuthorizeAsync(ctx, Industrial.Control, Industrial.Write);
    if (!config.GetValue<bool>("Service:AllowPlcWrites"))
        throw new RequestRejected("服务端尚未开放 PLC 写入。");
    var approver = await Access.ApproveAsync(action.Approver);
    return await collector.WriteAsync(action, actor.Name, approver, ctx.RequestAborted);
}).RequireRateLimiting("credentials");
app.Run();
