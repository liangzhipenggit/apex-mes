using Mes.DAL;
using Mes.Dashboard.Web;

bool configurePassword = args is ["--set-db-password"];
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = configurePassword ? [] : args,
    EnvironmentName = Environments.Production,
    ContentRootPath = AppContext.BaseDirectory
});

// 不记录请求 URL、请求体、Cookie 或数据库异常原文。
builder.Logging.ClearProviders();
builder.Logging.AddSimpleConsole();
builder.Logging.Services.PostConfigure<LoggerFilterOptions>(options =>
{
    options.Rules.Clear();
    options.AddFilter((category, level) =>
        category == typeof(DashboardSite).FullName && level >= LogLevel.Warning);
});

var usedLocalPassword = false;
try
{
    if (!configurePassword) Deployment.ConfigureHttps(builder);
    var connection = Deployment.Connection(builder.Configuration.GetConnectionString("Default"), sql =>
    {
        if (!OperatingSystem.IsWindows())
            throw new InvalidOperationException("非 Windows 主机请通过 ConnectionStrings__Default 提供完整连接串。");
        usedLocalPassword = true;
        return DashboardPassword.Resolve(sql, configurePassword);



    }, builder.Configuration.GetSection("Dashboard:SqlCertificate"));
    if (configurePassword)
    {
        if (!usedLocalPassword)
            throw new InvalidOperationException("已使用集成身份或完整连接串。请先核对 ConnectionStrings__Default，本机密码未修改。");
        return;
    }
    SqlSugarSetup.Init(connection);
}
catch (OperationCanceledException) when (usedLocalPassword)
{
    return;
}
catch (InvalidOperationException ex)
{
    Console.Error.WriteLine(ex.Message);
    Environment.ExitCode = 1;
    return;
}
var app = DashboardSite.Build(builder, new MesBackend());
app.Lifetime.ApplicationStarted.Register(() =>
    Console.WriteLine($"看板站点已启动：{string.Join(", ", app.Urls)}（按 Ctrl+C 停止）"));
await app.RunAsync();
