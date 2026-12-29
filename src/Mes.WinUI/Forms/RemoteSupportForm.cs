using Mes.BLL;
using Mes.Common;
using Mes.Models;

namespace Mes.WinUI;

public sealed class RemoteSupportForm : SecureForm
{
    private readonly AntdUI.Input _ip = new() { PlaceholderText = "例如 192.168.1.20" };
    private readonly AntdUI.Input _port = new() { Text = WindowsSupportClient.DefaultPort };
    private readonly Label _status = FormUi.Section("", 0, 0);
    private readonly RemoteSupportLauncher _launcher = new();
    private readonly AntdUI.Button _connect = PageToolbar.ActionButton("连接远程桌面", RemoteSupport.Rdp,
        AntdUI.TTypeMini.Primary, 180, "DesktopOutlined");
    private readonly AntdUI.Button _assist = PageToolbar.ActionButton("打开快速助手", RemoteSupport.QuickAssist,
        AntdUI.TTypeMini.Default, 180, "CustomerServiceOutlined");
    private bool _busy;

    public RemoteSupportForm()
    {
        Text = "远程支持";
        var page = new Panel { Dock = DockStyle.Fill, Padding = new Padding(UiTheme.SpaceLg),
            AutoScroll = true, BackColor = UiTheme.PageBack };
        Controls.Add(page);
        var view = AppSession.IsAuthenticated && AppSession.HasPermission(RemoteSupport.View);
        var rdp = view && AppSession.HasPermission(RemoteSupport.Rdp);
        var assist = view && AppSession.HasPermission(RemoteSupport.QuickAssist);

        if (assist)
        {
            var card = Section("现场协助 · Windows 快速助手", 216);
            card.Controls.Add(Description("双方需联网，无需填写 IP。支持人员登录后选择“帮助他人”，将临时安全码告知现场人员。\n" +
                "现场人员输入安全码并同意共享桌面。需要操作时，请另行请求控制并等待对方确认。", 52, 74));
            _assist.Location = new Point(20, 138);
            _assist.Click += async (_, _) => await LaunchAsync(_launcher.Assist);
            card.Controls.Add(_assist);
            page.Controls.Add(card);
        }
        if (rdp)
        {
            var card = Section("远程桌面 · RDP", 258);
            card.Controls.Add(Description("目标电脑须已启用远程桌面。由 Windows 验证账号，连接后现场屏幕可能被锁定。", 52, 54));
            var inputs = new FlowLayoutPanel
            {
                Location = new Point(16, 110), Size = new Size(580, 54),
                WrapContents = false, BackColor = Color.Transparent
            };
            _ip.Size = new Size(236, UiTheme.ControlHeight);
            _port.Size = new Size(100, UiTheme.ControlHeight);
            inputs.Controls.AddRange(FormUi.Caption("目标 IP", 0, 0, 76), _ip, FormUi.Caption("端口", 0, 0, 62), _port);
            _connect.Location = new Point(20, 176);
            _connect.Click += async (_, _) => await LaunchAsync(() => _launcher.Connect(_ip.Text, _port.Text,
                target => UiNotify.Confirm(TopLevelControl as Form,
                    $"目标：{target}\n连接可能锁定现场屏幕。请确认已获授权，且不会影响正在进行的操作。",
                    AppHost.DemoMode ? "模拟连接远程桌面" : "确认连接远程桌面")));
            card.Controls.AddRange(inputs, _connect);
            page.Controls.Add(card);
        }

        _status.Dock = DockStyle.Top;
        _status.Height = 68;
        _status.Font = UiTheme.UiFont();
        _status.Text = !rdp && !assist ? "当前账号没有远程支持操作权限。" :
            AppHost.DemoMode ? "演示模式：仅模拟启动，不会打开 Windows 客户端。" : "请按现场需求选择支持方式。";
        _status.ForeColor = AppHost.DemoMode ? Color.DarkOrange : UiTheme.TextPrimary;
        page.Controls.Add(_status);
    }

    private static AntdUI.Panel Section(string title, int height)
    {
        var card = UiChrome.CreateCard(DockStyle.Top, 0);
        card.MinimumSize = new Size(600, height);
        card.Height = height;
        card.Controls.Add(FormUi.Section(title, 20, 14, 550));
        return card;
    }

    private static Label Description(string text, int top, int height) => new()
    {
        Text = text, Bounds = new Rectangle(22, top, 548, height),
        Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
        Font = UiTheme.UiFont(), ForeColor = UiTheme.TextPrimary, BackColor = Color.Transparent
    };

    private async Task LaunchAsync(Func<ApiResult> launch)
    {
        if (_busy) return;
        _busy = true;
        _connect.Enabled = _assist.Enabled = false;
        try
        {
            var result = launch();
            _status.ForeColor = result.Success ? UiTheme.Primary : Color.DarkRed;
            _status.Text = result.Message;
            // 过滤一次双击产生的第二次提交。
            await Task.Delay(SystemInformation.DoubleClickTime);
        }
        finally
        {
            _busy = false;
            if (!IsDisposed) _connect.Enabled = _assist.Enabled = true;
        }
    }
}
