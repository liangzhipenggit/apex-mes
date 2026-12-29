using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Data.SqlClient;

namespace Mes.Dashboard.Web;

internal static class Deployment
{
    internal static string Connection(string? value, Func<SqlConnectionStringBuilder, string>? localPassword = null,
        IConfiguration? sqlCertificate = null)
    {
        SqlConnectionStringBuilder sql;
        try
        {
            sql = new SqlConnectionStringBuilder(value);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or NotSupportedException or OverflowException)
        {
            // 解析异常可能包含配置值，不将原文带出。
            throw new InvalidOperationException("ConnectionStrings:Default 格式不正确，请检查 SQL Server 连接参数。");
        }
        if (string.IsNullOrWhiteSpace(sql.DataSource) || string.IsNullOrWhiteSpace(sql.InitialCatalog))
            throw new InvalidOperationException("请在网页项目 appsettings.json 的 ConnectionStrings:Default 中设置 Server 和 Database。");
        if (sql.Encrypt == SqlConnectionEncryptOption.Optional || sql.TrustServerCertificate ||
            sql.PersistSecurityInfo || !string.IsNullOrEmpty(sql.AttachDBFilename))
            throw new InvalidOperationException("看板要求加密连接、校验证书且不保留安全信息，请检查 SQL Server 连接设置。");
        if (sql.UserID.Trim().Equals("sa", StringComparison.OrdinalIgnoreCase) ||
            (!sql.IntegratedSecurity && string.IsNullOrWhiteSpace(sql.UserID)))
            throw new InvalidOperationException("请使用专用只读 SQL 账号或 Windows 集成身份，不能使用 sa。");
        ConfigureSqlCertificate(sql, sqlCertificate);

        // 先校验目标和传输设置。部署环境提供完整连接串或集成身份时不访问本机密码。
        if (!sql.IntegratedSecurity && string.IsNullOrWhiteSpace(sql.Password))
        {
            var password = localPassword?.Invoke(sql);
            if (string.IsNullOrWhiteSpace(password))
                throw new InvalidOperationException("缺少 SQL 登录密码，请使用 --set-db-password 配置。");
            sql.Password = password;
        }
        sql.ApplicationIntent = ApplicationIntent.ReadOnly;
        return sql.ConnectionString;
    }

    private static void ConfigureSqlCertificate(SqlConnectionStringBuilder sql, IConfiguration? settings)
    {
        if (!string.IsNullOrEmpty(sql.ServerCertificate))
            throw new InvalidOperationException("请从连接串移除 ServerCertificate，统一使用 Dashboard:SqlCertificate 配置。");

        var mode = settings?["Mode"]?.Trim() ?? "System";
        var path = settings?["Path"]?.Trim();
        if (mode.Equals("System", StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrEmpty(path))
                throw new InvalidOperationException("System 模式应清空 Dashboard:SqlCertificate:Path；指定服务器证书请选 Custom。");
            return;
        }
        if (!mode.Equals("Custom", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Dashboard:SqlCertificate:Mode 仅支持 System 或 Custom。");
        if (string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path) ||
            path.StartsWith(@"\\") || path.StartsWith("//"))
            throw new InvalidOperationException("Custom 模式需要在 Dashboard:SqlCertificate:Path 指定本机证书文件的绝对路径。");

        try
        {
            using var certificate = X509CertificateLoader.LoadCertificateFromFile(path);
            var now = DateTime.UtcNow;
            if (now < certificate.NotBefore.ToUniversalTime() || now > certificate.NotAfter.ToUniversalTime())
                throw new InvalidOperationException("SQL Server 证书尚未生效或已过期，请核对证书与系统时间。");
            // SqlClient 在 TLS 握手时精确匹配服务器叶证书，并非把它作为系统根证书导入。
            sql.ServerCertificate = path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException
                                   or ArgumentException or NotSupportedException)
        {
            throw new InvalidOperationException("无法读取 SQL Server 证书，请检查 Dashboard:SqlCertificate:Path、文件权限和证书格式（CER、DER 或 PEM）。");
        }
    }

    internal static void ConfigureHttps(WebApplicationBuilder builder)
    {
        var config = builder.Configuration;
        var url = config["urls"] ?? "https://localhost:7543";
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps
            || uri.Port <= 0 || uri.UserInfo != "" || uri.PathAndQuery != "/" || uri.Fragment != ""
            || config.GetSection("Kestrel:Endpoints").Exists() || !string.IsNullOrWhiteSpace(config["HTTP_PORTS"]))
            throw new InvalidOperationException("看板只允许单一 HTTPS 地址，不能配置 HTTP 或附加监听端点。");

        var localhost = uri.Host == "localhost";
        IPAddress? address = null;
        if (!localhost && (!IPAddress.TryParse(uri.Host, out address) || !IsInternal(address)))
            throw new InvalidOperationException("看板仅支持 localhost、回环地址或内网 IP。");

        var certificate = config["Dashboard:Certificate"];
        if (!localhost && !IPAddress.IsLoopback(address!) && string.IsNullOrWhiteSpace(certificate))
            throw new InvalidOperationException("内网部署必须配置 Dashboard:Certificate 为站点 HTTPS 证书路径。");

        builder.WebHost.PreferHostingUrls(false);
        builder.WebHost.ConfigureKestrel(server =>
        {
            // 不动态加载 Kestrel:Endpoints，避免热重载添加明文监听。
            server.Configure(new ConfigurationBuilder().Build(), reloadOnChange: false);
            server.AddServerHeader = false;
            server.Limits.MaxRequestBodySize = 8 * 1024;
            void Https(Microsoft.AspNetCore.Server.Kestrel.Core.ListenOptions listen)
            {
                if (string.IsNullOrWhiteSpace(certificate)) listen.UseHttps();
                else listen.UseHttps(certificate, config["Dashboard:CertificatePassword"]);
            }
            if (localhost) server.ListenLocalhost(uri.Port, Https);
            else server.Listen(address!, uri.Port, Https);
        });
    }

    private static bool IsInternal(IPAddress ip) =>
        IPAddress.IsLoopback(ip) || ip.GetAddressBytes() is
            [10, _, _, _] or [172, >= 16 and <= 31, _, _] or [192, 168, _, _]
            or [0xfc or 0xfd, ..] and { Length: 16 };
}
