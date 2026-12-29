using System.ComponentModel;
using System.Diagnostics;
using Mes.Common;
using Mes.Models;
using Mes.WinUI;

internal static class Program
{
    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    private static void Login(params string[] permissions) => AppSession.SignIn(42, "tester", "测试员", permissions);

    [STAThread]
    private static void Main()
    {
        const string ip = "192.0.2.18";
        const string sensitive = "private-test-value";
        var logs = new List<string>();
        var calls = new List<ProcessStartInfo>();
        AuditLog.Persist = logs.Add;
        ErrorLog.Persist = (ex, action) => logs.Add(action + ex);
        var launcher = new RemoteSupportLauncher(false, calls.Add);

        Check(!launcher.Assist().Success, "未登录应被拒绝");
        Login(RemoteSupport.Rdp);
        Check(!launcher.Connect(ip, "3389", _ => true).Success, "缺少页面权限");
        Login(RemoteSupport.View, RemoteSupport.QuickAssist);
        Check(!launcher.Connect(ip, "3389", _ => true).Success, "缺少 RDP 权限");
        Login(RemoteSupport.View, RemoteSupport.Rdp);
        Check(!launcher.Assist().Success && calls.Count == 0, "缺少快速助手权限");
        Console.WriteLine("通过：登录、页面和两个操作权限独立校验");

        static bool Unexpected(string _) => throw new Exception("无效输入触发了确认");
        foreach (var bad in new[] { "", "127.1", "010.0.0.1", "0x7f000001", "256.1.1.1", "localhost",
                     "::1", "0.0.0.0", "255.255.255.255", ip + "/f", ip + "\n" + sensitive })
            Check(!launcher.Connect(bad, "3389", Unexpected).Success, "接受了不规范 IPv4");
        foreach (var bad in new[] { "", "0", "-1", "+22", "65536", "1.5", "3389 /f", sensitive })
            Check(!launcher.Connect(ip, bad, Unexpected).Success, "接受了无效端口");
        launcher.Connect(ip, "3389", _ => false);
        Check(calls.Count == 0 && logs.Last().Contains("取消"), "取消不应启动");
        foreach (var port in new[] { WindowsSupportClient.DefaultPort, "1", "3390", "65535" })
        {
            var target = $"{ip}:{port}";
            var result = launcher.Connect(ip, port, confirmed => confirmed == target);
            var info = calls.Last();
            Check(result.Success && !info.UseShellExecute &&
                info.FileName == Path.Combine(Environment.SystemDirectory, "mstsc.exe") &&
                info.ArgumentList.SequenceEqual(["/v:" + target, "/prompt", "/public"]), "RDP 目标或参数错误");
            Check(logs.Last().Contains(target) && logs.Last().Contains("tester"), "审计缺少目标或操作人");
        }
        Check(calls.Count == 4 && WindowsSupportClient.DefaultPort == "3389", "默认端口或启动次数错误");
        Console.WriteLine("通过：IPv4、端口边界、取消、固定 RDP 启动参数");

        Login(RemoteSupport.View, RemoteSupport.Rdp, RemoteSupport.QuickAssist);
        Check(launcher.Assist().Success && calls.Last() is { UseShellExecute: true, FileName: "ms-quick-assist://" }
            && calls.Last().ArgumentList.Count == 0 && !logs.Last().Contains(ip), "快速助手不得传入 RDP 目标");
        var demo = new RemoteSupportLauncher(true, calls.Add);
        Check(demo.Assist().Success && demo.Connect(ip, "3389", _ => true).Success
            && calls.Count == 5 && logs.Last().Contains("模拟"), "演示模式不能启动应用");
        var unavailable = new RemoteSupportLauncher(false, _ => throw new Win32Exception(2, sensitive));
        var missing = unavailable.Assist();
        Check(!missing.Success && missing.Message.Contains("Ctrl+Win+Q"), "缺少快速助手时应提供操作提示");
        Check(!unavailable.Connect(ip, "3389", _ => true).Success && logs.Any(x => x.Contains("启动失败")),
            "缺少 RDP 客户端时应记录失败");
        Check(logs.All(x => !x.Contains(sensitive)), "未经校验的输入或外部异常内容写入了日志");
        Console.WriteLine("通过：快速助手、演示隔离、缺少客户端、日志脱敏");

        using var host = FormFactory.Create(RemoteSupport.FormKey);
        Check(host.Controls.OfType<RemoteSupportForm>().Count() == 1, "页面路由未注册");
        Console.WriteLine("通过：远程支持页面初始化。所有启动请求均已模拟。");
    }
}
