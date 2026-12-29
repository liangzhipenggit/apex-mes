using System.Globalization;
using Mes.BLL;
using Mes.Common;
using Mes.Models;
using Iot = Mes.Models.Industrial;

namespace Mes.WinUI;

public abstract class IndustrialPage : SecureForm
{
    private readonly string _permission;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 3000 };
    private readonly DataGridView _devices = new();
    private readonly DataGridView _points = new();
    private readonly TableLayoutPanel _body = new() { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2 };
    private readonly Label _summary = Line();
    private readonly Label _details = Line();
    private readonly AntdUI.Button _refresh;
    private bool _busy, _binding, _ready;

    protected readonly PageToolbar Toolbar = new();
    protected Form Host => TopLevelControl as Form ?? this;
    protected DeviceState? SelectedDevice => _devices.CurrentRow?.Tag as DeviceState;
    protected DevicePoint? SelectedPoint => _points.CurrentRow?.Tag as DevicePoint;
    protected string? SelectAfterRefresh;

    private protected IndustrialPage(string title, string permission)
    {
        Text = title;
        _permission = permission;
        var mode = Line();
        mode.Dock = DockStyle.Fill;
        mode.Text = AppHost.DemoMode ? $"演示模式 · {title}" : title;
        mode.ForeColor = AppHost.DemoMode ? Color.DarkOrange : UiTheme.Primary;
        Toolbar.LeftHost.Controls.Add(mode);
        _refresh = PageToolbar.ActionButton("刷新", permission, AntdUI.TTypeMini.Default, iconSvg: MenuIcons.Action.Refresh);
        _refresh.Click += async (_, _) => await RefreshStatusAsync(true);
        Toolbar.AddActions(_refresh);

        UiChrome.StyleGrid(_devices);
        _devices.Columns.Add(Column("设备码", 125));
        if (permission != Iot.Control)
            _devices.Columns.Add(Column("驱动", 148));
        _devices.Columns.AddRange(Column("串口 / 站号", 115), Column("采集", 72),
            Column("通讯状态", 152), Column("最后成功时间", 182), Column("周期 (秒)", 100));
        UiChrome.StyleGrid(_points);
        _points.Columns.AddRange(Column("测点", 140), Column("地址", 78), Column("类型", 90),
            Column("当前值", 100), Column("单位", 78), Column("质量", 85), Column("采样时间", 182),
            Column("访问", 75), Column("倍率", 80), Column("下限", 86), Column("上限", 86));
        _devices.CurrentCellChanged += (_, _) => { if (!_binding && !Disposing) ShowPoints(); };
        _points.CurrentCellChanged += (_, _) => { if (!_binding && !Disposing) UpdateActions(_ready); };

        _body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        _body.RowStyles.Add(new RowStyle(SizeType.Percent, 46));
        _body.RowStyles.Add(new RowStyle(SizeType.Percent, 54));
        _body.Controls.Add(GridCard(_summary, _devices), 0, 0);
        _body.Controls.Add(GridCard(_details, _points), 0, 1);
        Controls.Add(_body);
        Controls.Add(Toolbar);
        _timer.Tick += async (_, _) =>
        {
            if (Visible) await RefreshStatusAsync(false);
        };
    }

    protected override async void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        UpdateActions(false);
        if (!AppSession.HasPermission(_permission))
        {
            SetSummary("当前账号无此页面的访问权限。", true);
            return;
        }
        _timer.Start();
        await RefreshStatusAsync(false);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _timer.Dispose();
        base.Dispose(disposing);
    }

    protected abstract void UpdateActions(bool ready);

    protected void SetFooter(Control footer)
    {
        footer.Dock = DockStyle.Bottom;
        Controls.Add(footer);
        _body.BringToFront();
    }

    private Task RefreshStatusAsync(bool interactive) => ExecuteAsync(_permission, null, interactive);

    // 刷新、弹窗和指令串行执行，确保确认期间选中的目标与版本不变。
    protected async Task ExecuteAsync(string permission, Func<Task<bool>>? action, bool interactive = true)
    {
        if (IsDisposed || !AppSession.HasPermission(_permission) || !AppSession.HasPermission(permission))
            return;
        if (_busy)
        {
            if (interactive) UiNotify.Info(Host, "正在更新设备状态，请稍后再操作。");
            return;
        }
        if (action != null && !_ready) return;
        _busy = true;
        try
        {
            var client = AppHost.IndustrialClient;
            if (!client.Connected)
            {
                _ready = false;
                SetSummary($"请点击登录，使用当前账号 {AppSession.UserName} 连接采集服务。", true);
                if (!interactive || !await LoginAsync() || IsDisposed) return;
                // 重新登录后只拉取新状态，不执行断线前的操作。
            }
            else if (action != null)
            {
                _body.Enabled = false;
                UpdateActions(false);
                try
                {
                    if (!await action()) return;
                }
                catch (Exception ex)
                {
                    if (!IsDisposed) UiNotify.Warn(Host, ex.Message);
                }
                if (IsDisposed) return;
            }

            var status = await client.StatusAsync();
            if (IsDisposed) return;
            var devices = status.Devices.Where(d => _permission != Iot.Control || d.Config.Driver == Iot.Plc).ToList();
            var selected = SelectAfterRefresh ?? SelectedDevice?.Config.Code;
            SelectAfterRefresh = null;
            _binding = true;
            Bind(_devices, devices, selected, d => d.Config.Code, d =>
            {
                var c = d.Config;
                var values = new List<object> { c.Code };
                if (_permission != Iot.Control) values.Add(c.Driver);
                values.AddRange([$"{c.Port} / {c.Station}", c.Enabled ? "启用" : "停用", d.Message,
                    LocalTime(d.LastGoodUtc), c.IntervalSeconds]);
                return values.ToArray();
            });
            _ready = true;
            ShowPoints();
            SetSummary($"{(devices.Count == 0 ? "暂无设备" : $"设备 {devices.Count} 台")}　待补传 {status.Pending} 条" +
                $"　刷新于 {DateTime.Now:HH:mm:ss}　{status.Warning}", !string.IsNullOrWhiteSpace(status.Warning));
        }
        catch (Exception ex)
        {
            _ready = false;
            if (!IsDisposed) SetSummary($"无法获取实时状态，已暂停操作：{ex.Message}", true);
        }
        finally
        {
            _binding = _busy = false;
            if (!IsDisposed)
            {
                _body.Enabled = true;
                _refresh.Text = AppHost.IndustrialClient.Connected ? "刷新" : "登录";
                UpdateActions(_ready);
            }
        }
    }

    private async Task<bool> LoginAsync()
    {
        using var login = new ElevationForm(serviceAccount: AppSession.UserName);
        if (login.ShowDialog(Host) != DialogResult.OK) return false;
        if (!string.Equals(login.Account, AppSession.UserName, StringComparison.OrdinalIgnoreCase))
        {
            UiNotify.Warn(Host, $"只能使用当前账号 {AppSession.UserName} 登录。");
            return false;
        }
        try
        {
            await AppHost.IndustrialClient.LoginAsync(new Credentials(AppSession.UserName, login.Password));
        }
        catch (Exception ex)
        {
            if (!IsDisposed) UiNotify.Warn(Host, $"采集服务登录失败：{ex.Message}");
            return false;
        }
        return true;
    }

    private void ShowPoints()
    {
        _binding = true;
        var device = SelectedDevice;
        _details.Text = device == null ? "请选择设备查看测点" : $"{device.Config.Code}　测点 {device.Config.Points.Count} 个";
        var latest = device?.Samples.GroupBy(s => s.PointCode, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.MaxBy(s => s.SampleUtc), StringComparer.OrdinalIgnoreCase);
        Bind(_points, device?.Config.Points ?? [], SelectedPoint?.Code, p => p.Code, p =>
        {
            var sample = latest?.GetValueOrDefault(p.Code);
            var name = device?.Config.Driver == Iot.Hz ? (p.Code == "Temperature" ? "温度" : "湿度") : p.Code;
            return [name, p.Address, p.Type, sample?.Value?.ToString() ?? "—", p.Unit,
                sample?.Quality == "Good" ? "正常" : sample?.Quality ?? "—", LocalTime(sample?.SampleUtc),
                p.Writable ? "可写" : "只读", p.Scale, p.Min?.ToString() ?? "—", p.Max?.ToString() ?? "—"];
        });
        _binding = false;
        UpdateActions(_ready);
    }

    // 就地更新数值，避免轮询重建表格导致滚动、选择或输入焦点跳回首行。
    private static void Bind<T>(DataGridView grid, List<T> items, string? selected,
        Func<T, string> code, Func<T, object[]> values)
    {
        if (grid.RowCount != items.Count) grid.RowCount = items.Count;
        int index = 0;
        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (code(item) == selected) index = i;
            var row = grid.Rows[i];
            row.Tag = item;
            var cells = values(item);
            for (int j = 0; j < cells.Length; j++)
                if (!Equals(row.Cells[j].Value, cells[j])) row.Cells[j].Value = cells[j];
        }
        if (items.Count > 0 && grid.CurrentRow?.Index != index) grid.CurrentCell = grid[0, index];
    }

    private void SetSummary(string text, bool warning)
    {
        _summary.Text = text;
        _summary.ForeColor = warning ? Color.DarkRed : UiTheme.TextPrimary;
    }

    private static string LocalTime(DateTime? utc) => utc?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") ?? "—";

    protected static Label Line() => new()
    {
        Dock = DockStyle.Top, Height = 34, TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true,
        BackColor = Color.Transparent, ForeColor = UiTheme.TextPrimary, Font = UiTheme.UiFont(), UseMnemonic = false
    };

    private static Control GridCard(Label title, DataGridView grid)
    {
        var card = UiChrome.CreateCard();
        card.Margin = new Padding(0, UiTheme.SpaceSm, 0, 0);
        card.Controls.Add(grid);
        card.Controls.Add(title);
        return card;
    }

    internal static DataGridViewTextBoxColumn Column(string title, int width) => new()
    {
        HeaderText = title, FillWeight = width, MinimumWidth = width, SortMode = DataGridViewColumnSortMode.NotSortable
    };

    internal static bool TryNumber(string text, out decimal number) =>
        decimal.TryParse(text.Trim(), NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
            CultureInfo.CurrentCulture, out number);
}
