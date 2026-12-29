# 车间看板 HTTPS 站点

使用 .NET 10 SDK。在仓库根目录运行以下命令，构建产物写入独立临时目录。请先确认 `src/Mes.Dashboard.Assets/dist` 中的展示资源已生成。

```powershell
$out = Join-Path $env:TEMP 'Mes-Dashboard-Web'
dotnet run --project tests/Mes.Dashboard.WebChecks -c Release --artifacts-path $out
```

检查使用临时证书和随机回环端口，在单独的测试进程中替换身份和查询服务，无需数据库、已安装证书或外部服务。

## Windows 首次启动

1. 在 SQL Server 端先更换已暴露的 `mes_report` 密码。确认 [appsettings.json](appsettings.json) 的 `ConnectionStrings:Default` 使用正确的服务器、库名和专用只读账号。**不要填写密码**。该文件会复制到程序输出目录，不在 `wwwroot` 内。
2. 将 `Mes.Dashboard.Web` 设为 Visual Studio 启动项目，选择同名启动配置并按 F5。在「车间看板 · 数据库连接」窗口核对服务器、库名和账号，输入两次现有 SQL 密码，点击「保存并启动」。可粘贴或勾选「显示密码」核对，输入不一致时直接在窗口更正。取消则不写入密码、不启动站点。后续同一 Windows 用户启动不需要重复输入。浏览器打开 `https://localhost:7543/`，用有看板权限的 **MES 账号** 登录。
3. 更新本机保存的密码：在 Visual Studio 启动按钮旁的下拉框选择「配置看板数据库密码」，按 F5，在弹窗中点击「保存密码」。配置完成后切回 `Mes.Dashboard.Web` 启动站点。也可在仓库根目录用以下命令打开同一弹窗：

```powershell
dotnet run --project src/Mes.Dashboard.Web --no-launch-profile -- --set-db-password
```

该操作仅更新本机加密副本，不修改 SQL Server 密码、不尝试登录数据库。已发布的程序可运行 `.\Mes.Dashboard.Web.exe --set-db-password`。密码由 Windows DPAPI 按当前用户加密，保存在 `%LOCALAPPDATA%\IndustrialMES\Dashboard\`，按服务器、数据库、账号隔离；更换 Windows 账号、机器或连接目标后需重新配置。同一用户身份下的其他进程也能解密，请保护该 Windows 账号。

Windows 框架依赖部署需要 ASP.NET Core 和 .NET Desktop Runtime 10。密码窗口仅在启动站点的本机桌面显示，不通过网页收集数据库密码。无交互桌面的服务应预先以服务账号保存密码，或通过部署环境提供完整连接串。

## SQL Server 证书

数据库证书与站点 HTTPS 证书独立。修改 [appsettings.json](appsettings.json) 的 `Dashboard.SqlCertificate` 后重新启动看板。两种模式都要求加密和证书验证，连接串保留 `Encrypt=True;TrustServerCertificate=False`，不要再填写 `ServerCertificate`。

- `System`（默认）：`Path` 留空。使用操作系统信任链验证证书，`Server` 应与证书上的域名或 IP 匹配。若证书只包含 DNS 名，请用该域名并保留端口。
- `Custom`：SqlClient 在握手时精确匹配指定的 SQL Server 叶证书，适用于有固定自签名证书的实例。不会修改系统信任库。示例（仅替换 `Dashboard` 下的 `SqlCertificate`）：

```json
"SqlCertificate": {
  "Mode": "Custom",
  "Path": "C:\\MES\\Certificates\\sql-server.cer"
}
```

1. 由数据库管理员确认 SQL Server 实例实际绑定的证书，导出**不含私钥**的公钥证书（建议 DER 编码的 `.cer`，也支持 PEM）。不是根 CA、网页证书或 PFX。若实例只提供自动生成的 `SSL_Self_Signed_Fallback`，请先让管理员绑定稳定的服务器证书，避免实例重启后证书变化。
2. 通过可信渠道核对证书 SHA-256 指纹，将文件放在看板主机的本地绝对路径，位于源码和 `wwwroot` 之外；仅管理员能替换文件，站点账号只需读取。也可用环境变量 `Dashboard__SqlCertificate__Mode` 和 `Dashboard__SqlCertificate__Path`。
3. 启动时检查文件可读性、格式和有效期，实际匹配发生在连接数据库时。换证时同步更新文件并重启看板；不匹配时连接失败，不自动切换模式。

## 运行正式站点
可通过部署环境覆盖以下设置。不要把含密码的连接串、证书或密码放进源码、命令行或 `wwwroot`。

- `ConnectionStrings__Default`（可选，优先于 JSON）：完整的 SQL Server 连接串。使用集成身份或由部署环境提供密码时不会读取本机密码。非 Windows 部署须提供完整连接。使用 `Encrypt=True;TrustServerCertificate=False;Persist Security Info=False`，不允许 `sa`。仅授予身份/RBAC、已发布看板及看板数据源所需的查询权限。站点设置 `ApplicationIntent=ReadOnly`，这不能代替数据库授权。
- `ASPNETCORE_URLS`：默认 `https://localhost:7543`。只支持单个 HTTPS 回环或私网 IP 地址，例如 `https://192.168.1.20:7543`。不要配置额外 Kestrel 端点、HTTP 端口或公网转发。
- `Dashboard__Certificate`：带私钥的 PFX 绝对路径，`Dashboard__CertificatePassword` 为其密码。回环地址可使用本机 ASP.NET Core HTTPS 开发证书。私网监听必须显式提供证书，确保证书匹配访问域名且客户端信任签发方，并通过防火墙限制可访问网段。

```powershell
dotnet run --project src/Mes.Dashboard.Web -c Release --no-launch-profile --artifacts-path $out
```

会话保存在单进程内存中，空闲 30 分钟或累计 8 小时失效，重启后须重新登录。每个客户端 IP 每分钟最多发起 10 次登录。接口见 [API.md](API.md)。
