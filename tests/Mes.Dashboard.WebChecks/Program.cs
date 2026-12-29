using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Mes.Dashboard.Web;
using Mes.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

var checks = 0;
void Check(bool ok, string name)
{
    if (!ok) throw new InvalidOperationException("检查失败：" + name);
    checks++;
}

void MustReject(Action configure, string name)
{
    try { configure(); }
    catch (InvalidOperationException) { checks++; return; }
    throw new InvalidOperationException("未拒绝：" + name);
}

const string sql = "Server=localhost;Database=Test;Integrated Security=true;Encrypt=true;";
_ = Deployment.Connection(sql); // 只解析连接串，不初始化 DAL 或建立连接。
foreach (var invalid in new[] { "", "invalid", sql + "Encrypt=false", sql + "TrustServerCertificate=true",
    sql + "Persist Security Info=true", sql + "User ID=sa" })
    MustReject(() => Deployment.Connection(invalid), "不安全的数据库配置");

const string account = "Server=localhost;Database=Test;User ID=viewer;Encrypt=True;TrustServerCertificate=False;";
MustReject(() => Deployment.Connection(account), "缺少本机密码");
_ = Deployment.Connection(sql, _ => throw new Exception("集成身份不应读取本机密码"));
_ = Deployment.Connection(account + "Password=test-only;", _ => throw new Exception("完整连接串必须优先"));
MustReject(() => Deployment.Connection(account + "TrustServerCertificate=true",
    _ => throw new Exception("不应为不安全目标读取密码")), "跳过证书验证");

if (OperatingSystem.IsWindows())
{
    var directory = Directory.CreateTempSubdirectory("mes-password-checks-");
    try
    {
        var target = new SqlConnectionStringBuilder(account);
        var store = new DashboardPassword(target, directory.FullName);
        Check(store.Load() == null, "初始无保存的密码");
        MustReject(() => store.Save(" "), "空密码");
#if WINDOWS
        if (Environment.UserInteractive) PasswordDialogChecks.Run(target, store, Check);
#endif
        var temporaryPassword = Guid.NewGuid() + ";\"=测试";
        store.Save(temporaryPassword);
        var savedPassword = new DashboardPassword(target, directory.FullName).Load();
        var connected = Deployment.Connection(account, _ => savedPassword!);
        var parsed = new SqlConnectionStringBuilder(connected);
        Check(parsed.Password == temporaryPassword && !parsed.TrustServerCertificate &&
            parsed.ApplicationIntent == ApplicationIntent.ReadOnly, "DPAPI 读回、特殊字符和只读连接");
        var encrypted = directory.GetFiles("*.dpapi").Single();
        Check(File.ReadAllBytes(encrypted.FullName).AsSpan().IndexOf(
            System.Text.Encoding.UTF8.GetBytes(temporaryPassword)) < 0, "文件不含明文密码");
        target.DataSource = "another-host";
        Check(new DashboardPassword(target, directory.FullName).Load() == null, "跨服务器隔离");
        store.Save("second-test-only");
        Check(store.Load() == "second-test-only", "更新本机密码");
        File.WriteAllBytes(encrypted.FullName, [1, 2, 3]);
        MustReject(() => store.Load(), "损坏的加密文件");
    }
    finally { directory.Delete(true); }
}

var builder = WebApplication.CreateSlimBuilder();
builder.Configuration.Sources.Clear();
builder.Configuration.AddInMemoryCollection();
builder.Logging.ClearProviders();
foreach (var url in new[] { "http://localhost:7543", "https://0.0.0.0:7543", "https://192.168.1.2:7543" })
{
    builder.Configuration["urls"] = url;
    MustReject(() => Deployment.ConfigureHttps(builder), "不安全的站点配置");
}
builder.Configuration["urls"] = null;

// 仅此检查进程使用临时自签名证书和假后端。客户端只信任此证书，且不使用代理。
using var rsa = RSA.Create(2048);
var request = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
var san = new SubjectAlternativeNameBuilder();
san.AddIpAddress(IPAddress.Loopback);
request.CertificateExtensions.Add(san.Build());
using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
var sqlCert = builder.Configuration.GetSection("Dashboard:SqlCertificate");
string ConfiguredSql(string connection = sql) => Deployment.Connection(connection,
    _ => throw new Exception("无效证书配置不应读取本机密码"), sqlCert);
Check(new SqlConnectionStringBuilder(ConfiguredSql()).ServerCertificate == "", "缺省使用系统证书信任");
sqlCert["Mode"] = "System";
Check(ConfiguredSql() == Deployment.Connection(sql), "System 保持原连接设置");
MustReject(() => ConfiguredSql(sql + "Server Certificate=other.cer"), "连接串覆盖证书策略");
sqlCert["Mode"] = "Unknown";
MustReject(() => ConfiguredSql(account), "无效证书模式");
sqlCert["Mode"] = "Custom";
MustReject(() => ConfiguredSql(account), "未指定证书");
sqlCert["Path"] = "server.cer";
MustReject(() => ConfiguredSql(account), "相对证书路径");
var certDirectory = Directory.CreateTempSubdirectory("mes-sql-cert-");
try
{
    var path = Path.Combine(certDirectory.FullName, "sql server.cer");
    sqlCert["Path"] = path;
    MustReject(() => ConfiguredSql(account), "证书不存在");
    File.WriteAllText(path, "invalid");
    MustReject(() => ConfiguredSql(account), "证书损坏");
    using var expired = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-2), DateTimeOffset.UtcNow.AddDays(-1));
    File.WriteAllBytes(path, expired.Export(X509ContentType.Cert));
    MustReject(() => ConfiguredSql(account), "证书过期");
    File.WriteAllBytes(path, generated.Export(X509ContentType.Cert));
    using var connection = new SqlConnection(ConfiguredSql());
    var pinned = new SqlConnectionStringBuilder(connection.ConnectionString);
    Check(pinned.ServerCertificate == path && !pinned.TrustServerCertificate &&
          pinned.Encrypt == SqlConnectionEncryptOption.Mandatory &&
          pinned.ApplicationIntent == ApplicationIntent.ReadOnly, "Custom 向驱动传入精确匹配证书且保持加密和只读意图");
    MustReject(() => ConfiguredSql(account + "TrustServerCertificate=true"), "Custom 禁止跳过校验");
    MustReject(() => ConfiguredSql(account + "Encrypt=false"), "Custom 禁止关闭加密");
    sqlCert["Mode"] = "System";
    MustReject(() => ConfiguredSql(account), "System 不静默忽略指定的证书");
}
finally { certDirectory.Delete(true); }

// Windows Schannel 需要由系统密钥提供程序承载私钥。不持久化证书，也不导入信任库。
using var cert = X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pfx), null);
builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0, l => l.UseHttps(cert)));
var backend = new FakeBackend();
await using var app = DashboardSite.Build(builder, backend);
await app.StartAsync();
using var client = new HttpClient(new HttpClientHandler
{
    UseProxy = false, UseCookies = false, AllowAutoRedirect = false,
    ServerCertificateCustomValidationCallback = (_, presented, _, _) => cert.Equals(presented)
}) { BaseAddress = new Uri(app.Urls.Single()) };

async Task<HttpResponseMessage> Send(string path, int expected, object? post = null, bool header = true, string? origin = null)
{
    using var message = new HttpRequestMessage(post == null ? HttpMethod.Get : HttpMethod.Post, path);
    if (post != null) message.Content = post as HttpContent ?? JsonContent.Create(post);
    if (header) message.Headers.Add("X-Dashboard", "1");
    if (origin != null) message.Headers.Add("Origin", origin);
    var response = await client.SendAsync(message);
    Check((int)response.StatusCode == expected, $"{path} 预期 {expected}，实际 {(int)response.StatusCode}");
    Check(response.Headers.CacheControl?.NoStore == true, "禁止缓存");
    return response;
}

using var home = await Send("/", 200);
var csp = home.Headers.GetValues("Content-Security-Policy").Single();
Check(csp.Contains("script-src 'self';") && csp.Contains("style-src 'self' 'unsafe-inline';")
      && csp.Contains("default-src 'none'"), "CSP");
Check(await home.Content.ReadAsStringAsync() == await client.GetStringAsync("/index.html"), "首页");
foreach (var path in new[] { "/app.js", "/viewer.js", "/style.css", "/vendor/echarts.min.js", "/vendor/echarts-LICENSE.txt" })
    (await Send(path, 200)).Dispose();
foreach (var path in new[] { "/designer.js", "/bindings.js", "/vendor/gridstack-all.js", "/vendor/gridstack.min.css",
    "/API.md", "/api/save", "/api/publish", "/api/reports/invalid" })
    (await Send(path, 404)).Dispose();

const string reports = "/api/reports";
var snapshot = $"{reports}/{backend.Id}";
const string login = "/api/login";
var input = new { account = "viewer", password = "test-only" };
await Send(reports, 401);
await Send(snapshot, 401);
await Send(login, 403, input, header: false);
await Send(login, 403, input, origin: "https://different.invalid");
await Send(login, 415, new StringContent("{}"));
await Send(login, 401, new { account = "viewer", password = "wrong" });
await Send(login, 403, input);
backend.Permissions = [DashboardPermissions.View];

async Task SignIn()
{
    using var result = await Send(login, 204, input, origin: client.BaseAddress!.GetLeftPart(UriPartial.Authority));
    var cookie = result.Headers.GetValues("Set-Cookie").Single();
    Check(cookie.StartsWith("__Host-") && new[] { "secure", "httponly", "samesite=strict", "path=/" }
        .All(x => cookie.Contains(x, StringComparison.OrdinalIgnoreCase)), "安全会话 Cookie");
    client.DefaultRequestHeaders.Remove("Cookie");
    client.DefaultRequestHeaders.Add("Cookie", cookie.Split(';')[0]);
}

await SignIn();
var list = await (await Send(reports, 200)).Content.ReadFromJsonAsync<JsonElement>();
Check(list.GetArrayLength() == 1 && list[0].GetProperty("id").GetGuid() == backend.Id
      && list[0].GetProperty("published").GetBoolean(), "仅已发布版本");
await Send(reports, 405, new { });
await Send($"{reports}/{Guid.Empty}", 404);
await Send(snapshot, 403);
backend.Permissions.Add(DashboardPermissions.Orders);
await Send(snapshot, 403);
backend.Permissions.Add("mes:iot:report");
var data = await (await Send(snapshot, 200)).Content.ReadFromJsonAsync<JsonElement>();
Check(data.GetProperty("report").GetProperty("version").GetInt32() == 7 &&
    data.GetProperty("data").GetProperty("LineA").GetProperty("rows")[0].GetProperty("value").GetInt32() == 12
    && data.GetProperty("asOfUtc").GetDateTime().Kind == DateTimeKind.Utc, "快照字段与组件 ID");
backend.Permissions.Remove(DashboardPermissions.Orders);
await Send(snapshot, 403);
backend.Unavailable = true;
using var error = await Send(snapshot, 503);
Check(!error.ToString().Contains("sensitive") && !(await error.Content.ReadAsStringAsync()).Contains("sensitive"), "异常脱敏");
backend.Unavailable = false;
backend.Permissions.Clear();
await Send(reports, 403);
backend.Permissions = [DashboardPermissions.View];
await Send(reports, 401);
await SignIn();
backend.Permissions = null;
await Send(snapshot, 401);
backend.Permissions = [DashboardPermissions.View];
await SignIn();
await Send("/api/logout", 403, new { }, header: false);
await Send(reports, 200);
var logout = await Send("/api/logout", 204, new { });
Check(logout.Headers.GetValues("Set-Cookie").Single().Contains("expires=", StringComparison.OrdinalIgnoreCase), "清除 Cookie");
await Send(reports, 401); // 客户端仍发旧 Cookie，服务端会话必须已失效。
for (var i = 0; i < 5; i++) await Send(login, 401, new { account = "viewer", password = "wrong" });
await Send(login, 429, input);
await app.StopAsync();
Console.WriteLine($"通过 {checks} 项本地 HTTPS 检查（隔离身份和查询，未连接数据库）。");

sealed class FakeBackend : IDashboardBackend
{
    internal Guid Id { get; } = Guid.NewGuid();
    internal List<string>? Permissions { get; set; } = [];
    internal bool Unavailable { get; set; }

    public Task<SessionUser?> VerifyAsync(string account, string password) =>
        Task.FromResult<SessionUser?>(account == "viewer" && password == "test-only" ? new(1, account, null) : null);

    public Task<List<string>?> PermissionsAsync(SessionUser user) => Task.FromResult(Permissions?.ToList());

    public Task<List<DashboardInfo>> PublishedAsync(List<string> permissions) =>
        Task.FromResult<List<DashboardInfo>>([new(Id, "发布", 7, true, DateTime.UtcNow),
            new(Guid.NewGuid(), "草稿", 8, false, DateTime.UtcNow)]);

    public Task<DashboardSnapshot> SnapshotAsync(List<string> permissions, Guid id, CancellationToken ct)
    {
        if (id != Id) throw new KeyNotFoundException();
        if (Unavailable) throw new InvalidOperationException("sensitive");
        if (!permissions.Contains(DashboardPermissions.Orders) || !permissions.Contains("mes:iot:report"))
            throw new UnauthorizedAccessException();
        return Task.FromResult(new DashboardSnapshot(new(Id, 7, new("发布", [])),
            new() { ["LineA"] = new([new("产量", 12)], "件") }, DateTime.UtcNow));
    }
}
