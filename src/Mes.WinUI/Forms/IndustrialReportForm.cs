using Mes.BLL;
using Mes.Common;
using Mes.Models;
using Iot = Mes.Models.Industrial;

namespace Mes.WinUI;

public sealed class IndustrialReportForm : SecureForm
{
    private const int PageSize = 50;
    private const string TimeFormat = "yyyy-MM-dd HH:mm:ss";
    private readonly PageToolbar _toolbar = new() { Height = 112 };
    private readonly AntdUI.DatePicker _from = new() { Format = TimeFormat, Value = DateTime.Today };
    private readonly AntdUI.DatePicker _to = new() { Format = TimeFormat, Value = DateTime.Today.AddDays(1) };
    private readonly AntdUI.Input _device = new() { PlaceholderText = "全部设备", AllowClear = true };
    private readonly AntdUI.Input _point = new() { PlaceholderText = "全部测点", AllowClear = true };
    private readonly DataGridView _statistics = new();
    private readonly DataGridView _details = new();
    private readonly AntdUI.Pagination _pager = new()
    {
        Dock = DockStyle.Fill, PageSize = PageSize, ShowSizeChanger = false
    };
    private IndustrialReportFilter? _applied;
    private int _page = 1;
    private bool _busy;

    public IndustrialReportForm()
    {
        Text = "历史报表";
        var left = _toolbar.LeftHost;
        _from.SetBounds(44, 8, 204, UiTheme.ControlHeight);
        _to.SetBounds(294, 8, 204, UiTheme.ControlHeight);
        _device.SetBounds(44, 56, 204, UiTheme.ControlHeight);
        _point.SetBounds(294, 56, 204, UiTheme.ControlHeight);
        left.Controls.AddRange(FormUi.Caption("从", 0, 8, 40), _from, FormUi.Caption("至", 250, 8, 40), _to,
            FormUi.Caption("设备", 0, 56, 40), _device, FormUi.Caption("测点", 250, 56, 40), _point);
        var search = PageToolbar.ActionButton("查询", Iot.Report, AntdUI.TTypeMini.Primary,
            iconSvg: MenuIcons.Action.Search);
        var export = PageToolbar.ActionButton("导出全部", Iot.Export, AntdUI.TTypeMini.Default,
            124, "DownloadOutlined");
        search.Click += async (_, _) => await RunAsync(1);
        export.Click += async (_, _) => await RunAsync(1, export: true);
        _toolbar.AddActions(search, export);

        UiChrome.StyleGrid(_statistics);
        _statistics.Columns.AddRange(
            Column(nameof(SampleStatistics.DeviceCode), "设备编码", 120),
            Column(nameof(SampleStatistics.PointCode), "测点编码", 120),
            Column(nameof(SampleStatistics.Unit), "单位", 72),
            Column(nameof(SampleStatistics.Total), "总数", 72),
            Column(nameof(SampleStatistics.GoodCount), "有效数", 82),
            Column(nameof(SampleStatistics.Minimum), "最小值", 100),
            Column(nameof(SampleStatistics.Maximum), "最大值", 100),
            Column(nameof(SampleStatistics.Average), "平均值", 100));
        UiChrome.StyleGrid(_details);
        _details.Columns.AddRange(
            Column(nameof(DeviceSample.SampleUtc), "采样时间（本地）", 212),
            Column(nameof(DeviceSample.DeviceCode), "设备编码", 120),
            Column(nameof(DeviceSample.PointCode), "测点编码", 120),
            Column(nameof(DeviceSample.Value), "数值", 108),
            Column(nameof(DeviceSample.Unit), "单位", 72),
            Column(nameof(DeviceSample.Quality), "质量", 100));
        _details.CellFormatting += (_, e) =>
        {
            if (e.ColumnIndex == 0 && e.Value is DateTime utc)
            {
                e.Value = utc.ToLocalTime().ToString(TimeFormat + ".fff");
                e.FormattingApplied = true;
            }
        };

        var body = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, BackColor = Color.Transparent, ColumnCount = 1, RowCount = 2
        };
        body.RowStyles.Add(new RowStyle(SizeType.Percent, 42));
        body.RowStyles.Add(new RowStyle(SizeType.Percent, 58));
        var source = AppHost.DemoMode ? "演示数据 · " : "";
        body.Controls.Add(GridCard(_statistics, source + "全量统计 · 有效数、最小值、最大值和平均值仅计入有数值的 Good 采样"), 0, 0);
        body.Controls.Add(GridCard(_details, "采样明细 · 按本地时间筛选，含开始、不含结束；CSV 使用 UTC 时间"), 0, 1);
        var pagerBar = UiChrome.CreatePagerBar();
        pagerBar.Controls.Add(_pager);
        _pager.ValueChanged += async (_, e) =>
        {
            if (!_busy && e.Current != _page)
                await RunAsync(Math.Max(1, e.Current));
        };
        Controls.Add(body);
        Controls.Add(pagerBar);
        Controls.Add(_toolbar);
    }

    protected override async void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        if (!AppSession.HasPermission(Iot.Report))
        {
            _toolbar.Enabled = false;
            UiNotify.Warn(this, "没有查看历史报表的权限。");
            return;
        }
        await RunAsync(1);
    }

    private async Task RunAsync(int page, bool export = false)
    {
        if (_busy)
            return;
        _busy = true;
        _toolbar.Enabled = _pager.Enabled = false;
        try
        {
            if (_from.Value is not DateTime from || _to.Value is not DateTime to || from >= to)
            {
                UiNotify.Warn(this, "请选择开始和结束时间，结束时间须晚于开始时间。");
                return;
            }
            var filter = new IndustrialReportFilter(from.ToUniversalTime(), to.ToUniversalTime(),
                _device.Text?.Trim(), _point.Text?.Trim());
            if (export)
            {
                await ExportAsync(filter);
                return;
            }

            UseWaitCursor = true;
            if (filter != _applied)
                page = 1;
            var result = await AppHost.Reports.QueryAsync(filter, page, PageSize);
            if (IsDisposed)
                return;
            _statistics.DataSource = result.Statistics;
            _details.DataSource = result.Items;
            _applied = filter;
            _page = page;
            _pager.Total = (int)Math.Min(int.MaxValue, result.Total);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or ArgumentException)
        {
            if (!IsDisposed)
                UiNotify.Warn(this, ex.Message);
        }
        catch (Exception ex)
        {
            var action = export ? "导出历史报表" : "查询历史报表";
            ErrorLog.Write(ex, action);
            if (!IsDisposed)
                UiNotify.Error(this, $"{action}失败，详细信息已写入日志。");
        }
        finally
        {
            if (!IsDisposed)
            {
                _pager.Current = _page;
                _toolbar.Enabled = _pager.Enabled = true;
                UseWaitCursor = false;
            }
            _busy = false;
        }
    }

    private async Task ExportAsync(IndustrialReportFilter filter)
    {
        if (!AppSession.HasPermission(Iot.Report) || !AppSession.HasPermission(Iot.Export))
        {
            UiNotify.Warn(this, "没有导出历史报表的权限。");
            return;
        }
        using var dialog = new SaveFileDialog
        {
            Title = "导出全部符合筛选条件的采样明细",
            Filter = "CSV 文件 (*.csv)|*.csv",
            FileName = $"历史报表_{DateTime.Now:yyyyMMdd_HHmmss}.csv",
            DefaultExt = "csv",
            OverwritePrompt = true
        };
        if (dialog.ShowDialog(this) != DialogResult.OK)
            return;
        UseWaitCursor = true;
        var count = await AppHost.Reports.ExportCsvAsync(filter, dialog.FileName);
        if (!IsDisposed)
            UiNotify.Success(this, $"已导出 {count:N0} 条采样明细。");
    }

    private static Control GridCard(DataGridView grid, string caption)
    {
        var card = UiChrome.CreateCard();
        card.Margin = Padding.Empty;
        var hint = FormUi.Hint(caption, 0, 0, 640);
        hint.Dock = DockStyle.Top;
        card.Controls.Add(grid);
        card.Controls.Add(hint);
        return card;
    }

    private static DataGridViewTextBoxColumn Column(string property, string title, int width)
        => new()
        {
            DataPropertyName = property,
            HeaderText = title,
            FillWeight = width,
            MinimumWidth = Math.Min(width, 80),
            SortMode = DataGridViewColumnSortMode.NotSortable,
            DefaultCellStyle = { Format = "0.######" }
        };
}
