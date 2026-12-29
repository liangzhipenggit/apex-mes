using System.Diagnostics;
using Mes.BLL;
using Mes.Common;
using Mes.Models;

namespace Mes.WinUI;

internal sealed class RemoteSupportLauncher(bool demo, Action<ProcessStartInfo> start)
{
    public RemoteSupportLauncher() : this(AppHost.DemoMode, WindowsSupportClient.Start) { }

    public ApiResult Connect(string address, string port, Func<string, bool> confirm)
    {
        if (!Allowed(RemoteSupport.Rdp)) return Denied("RDP");
        string target;
        try { target = WindowsSupportClient.Endpoint(address, port); }
        catch (FormatException ex)
        {
            // 不将未经校验的输入写入日志。
            Record("RDP", "目标地址或端口无效");
            return ApiResult.Fail(ex.Message);
        }

        var method = "RDP " + target;
        var user = AppSession.UserId;
        if (!confirm(target))
        {
            Record(method, "已取消");
            return ApiResult.Ok("已取消，未启动远程桌面。");
        }
        if (user != AppSession.UserId || !Allowed(RemoteSupport.Rdp)) return Denied(method);
        return Launch(method, WindowsSupportClient.Rdp(target),
            $"已请求启动远程桌面（{target}），请在 Windows 中完成验证。",
            "无法启动远程桌面，请检查本机是否安装并允许运行 Windows 远程桌面客户端。");
    }

    public ApiResult Assist()
    {
        const string method = "Windows 快速助手";
        if (!Allowed(RemoteSupport.QuickAssist)) return Denied(method);
        return Launch(method, WindowsSupportClient.QuickAssist(),
            "已请求打开快速助手，请按提示生成安全码并等待对方同意。",
            "无法打开快速助手。请尝试 Ctrl+Win+Q，若未安装请联系管理员安装 Windows 快速助手。");
    }

    private ApiResult Launch(string method, ProcessStartInfo info, string message, string failure)
    {
        if (demo)
        {
            Record(method, "模拟启动");
            return ApiResult.Ok($"演示模式：已模拟启动 {method}，未发起连接。");
        }
        try
        {
            start(info);
            Record(method, "已提交启动请求");
            return ApiResult.Ok(message);
        }
        catch (Exception ex)
        {
            Record(method, "启动失败");
            // 只记录诊断类型和错误码，不记录外部程序返回的自由文本。
            ErrorLog.Write(new InvalidOperationException($"{ex.GetType().Name} (0x{ex.HResult:X8})"),
                $"远程支持：{method} 启动失败");
            return ApiResult.Fail(failure);
        }
    }

    private static bool Allowed(string action) => AppSession.IsAuthenticated
        && AppSession.HasPermission(RemoteSupport.View) && AppSession.HasPermission(action);

    private ApiResult Denied(string method)
    {
        Record(method, "权限不足");
        return ApiResult.Fail("当前账号无权执行此操作，请联系管理员。");
    }

    private void Record(string method, string result)
    {
        var name = AppSession.UserName.ReplaceLineEndings(" ");
        AuditLog.Write($"远程支持{(demo ? "（演示）" : "")} | 操作人 {name} (ID {AppSession.UserId}) | {method} | {result}");
    }
}
