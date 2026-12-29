using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.SqlClient;

namespace Mes.Dashboard.Web;

[SupportedOSPlatform("windows")]
internal sealed class DashboardPassword
{
    private readonly string _path;
    private readonly byte[] _target;

    internal DashboardPassword(SqlConnectionStringBuilder sql, string? directory = null)
    {
        directory ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "IndustrialMES", "Dashboard");
        // 切换服务器、数据库或账号时，不能把原密码发往新目标。
        _target = SHA256.HashData(Encoding.UTF8.GetBytes($"{sql.DataSource}\0{sql.InitialCatalog}\0{sql.UserID}"));
        _path = Path.Combine(directory, Convert.ToHexString(_target) + ".dpapi");
    }

    internal string? Load()
    {
        if (!File.Exists(_path)) return null;
        try
        {
            var bytes = ProtectedData.Unprotect(File.ReadAllBytes(_path), _target, DataProtectionScope.CurrentUser);
            try { return Encoding.UTF8.GetString(bytes); }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        catch (CryptographicException)
        {
            throw new InvalidOperationException("无法解密看板密码，请使用当前 Windows 账号运行 --set-db-password 重新配置。");
        }
    }

    internal void Save(string password)
    {
        if (string.IsNullOrWhiteSpace(password)) throw new InvalidOperationException("密码不能为空，未保存。");
        var bytes = Encoding.UTF8.GetBytes(password);
        try
        {
            var encrypted = ProtectedData.Protect(bytes, _target, DataProtectionScope.CurrentUser);
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var temporary = _path + "." + Guid.NewGuid().ToString("N");
            try
            {
                File.WriteAllBytes(temporary, encrypted);
                File.Move(temporary, _path, overwrite: true);
            }
            finally { File.Delete(temporary); }
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal static string Resolve(SqlConnectionStringBuilder sql, bool replace)
    {
        var store = new DashboardPassword(sql);
        if (!replace && store.Load() is { } saved) return saved;
#if WINDOWS
        if (Environment.UserInteractive)
            return DashboardPasswordDialog.Prompt(sql, store, replace)
                ?? throw new OperationCanceledException("已取消本机密码配置。");
#endif
        throw new InvalidOperationException("无交互桌面。请先用相同 Windows 账号在桌面配置看板密码，或由部署环境提供 ConnectionStrings__Default。");
    }
}
