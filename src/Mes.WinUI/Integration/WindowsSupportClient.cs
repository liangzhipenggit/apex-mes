using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace Mes.WinUI;

internal static class WindowsSupportClient
{
    public const string DefaultPort = "3389";

    public static string Endpoint(string address, string portText)
    {
        address = address.Trim();
        // IPAddress.TryParse 还接受短写、十六进制和八进制；仅允许标准点分十进制。
        if (!IPAddress.TryParse(address, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork
            || ip.ToString() != address || ip.GetAddressBytes()[0] is 0 or >= 224)
            throw new FormatException("请输入有效的目标 IPv4 地址，例如 192.168.1.20。");

        if (!ushort.TryParse(portText.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port == 0)
            throw new FormatException("端口必须是 1 到 65535 之间的整数。");
        return $"{ip}:{port}";
    }

    public static ProcessStartInfo Rdp(string endpoint)
    {
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "mstsc.exe"))
        {
            UseShellExecute = false
        };
        info.ArgumentList.Add("/v:" + endpoint);
        info.ArgumentList.Add("/prompt");
        info.ArgumentList.Add("/public");
        return info;
    }

    public static ProcessStartInfo QuickAssist() =>
        new("ms-quick-assist://") { UseShellExecute = true };

    public static void Start(ProcessStartInfo info)
    {
        // 协议激活可能复用已有窗口，没有进程句柄不代表快速助手启动失败。
        using var process = Process.Start(info);
        if (process == null && !info.UseShellExecute)
            throw new InvalidOperationException("未能启动 Windows 远程桌面。");
    }
}
