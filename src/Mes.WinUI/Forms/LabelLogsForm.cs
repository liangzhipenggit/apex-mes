using Mes.BLL;
using Mes.Common;
using Mes.Models;

namespace Mes.WinUI;

public sealed class LabelLogsForm : SecureForm
{
    private readonly DateTimePicker _from = DateField(DateTime.Today.AddDays(-6));
    private readonly DateTimePicker _to = DateField(DateTime.Today);
    private readonly AntdUI.Input _template = Filter("模板名称");
    private readonly AntdUI.Input _material = Filter("物料编码");
    private readonly AntdUI.Input _barcode = Filter("条码");
    private readonly AntdUI.Input _printer = Filter("打印机");
    private readonly ComboBox _status = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 122 };
    private readonly DataGridView _grid = new();
    private readonly AntdUI.Pagination _pager = new() { PageSize = 30, Dock = DockStyle.Fill, ShowSizeChanger = false };
    private readonly AntdUI.Button _details = PageToolbar.ActionButton("查看详情", LabelPermissions.Logs, AntdUI.TTypeMini.Default);
    private readonly AntdUI.Button _reprint = PageToolbar.ActionButton("重打", LabelPermissions.Reprint,
        AntdUI.TTypeMini.Primary, iconSvg: MenuIcons.Action.Print);
    private readonly Label _summary = FormUi.Hint("", 0, 0, 780);
    private LabelLogFilter? _filter;
    private bool _busy;
    private LabelPrintLog? Current => _grid.CurrentRow?.DataBoundItem as LabelPrintLog;

    public LabelLogsForm()
    {
        Text = "打印日志";
        Font = UiTheme.UiFont();
        var toolbar = new PageToolbar { Height = 130 };
        var search = PageToolbar.ActionButton("查询", LabelPermissions.Logs, AntdUI.TTypeMini.Primary, iconSvg: MenuIcons.Action.Search);
        _status.Items.AddRange(["全部状态", LabelSubmission.Submitted, LabelSubmission.Failed,
            LabelSubmission.Unknown, LabelSubmission.Simulated, LabelSubmission.Preview,
            LabelSubmission.LegacySuccess, LabelSubmission.LegacyFailure]);
        _status.SelectedIndex = 0;
        var filters = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill, AutoScroll = true, Padding = new Padding(0, 10, 0, 4), BackColor = Color.Transparent
        };
        filters.Controls.AddRange(_from, FormUi.Caption("至", 0, 0, 24), _to, _status, _template, _material, _barcode, _printer);
        filters.SetFlowBreak(_status, true);
        toolbar.LeftHost.Controls.Add(filters);
        toolbar.AddActions(search, _details, _reprint);
        search.Click += async (_, _) => await QueryAsync(1);
        _details.Click += async (_, _) => await OpenAsync(false);
        _reprint.Click += async (_, _) => await OpenAsync(true);

        UiChrome.StyleGrid(_grid);
        void Column(string property, string title, int width)
        {
            _grid.Columns.Add(new DataGridViewTextBoxColumn
            {
                DataPropertyName = property, HeaderText = title, MinimumWidth = width, FillWeight = width,
                SortMode = DataGridViewColumnSortMode.NotSortable
            });
        }
        Column(nameof(LabelPrintLog.Id), "任务", 76);
        Column(nameof(LabelPrintLog.CreateTime), "时间", 172);
        _grid.Columns[1].DefaultCellStyle.Format = "yyyy-MM-dd HH:mm:ss";
        Column(nameof(LabelPrintLog.Status), "状态", 116);
        Column(nameof(LabelPrintLog.TemplateName), "模板", 122);
        Column(nameof(LabelPrintLog.TemplateVersion), "版本", 70);
        Column(nameof(LabelPrintLog.Barcode), "条码", 132);
        Column(nameof(LabelPrintLog.MaterialCode), "物料编码", 105);
        Column(nameof(LabelPrintLog.BatchNo), "批次", 85);
        Column(nameof(LabelPrintLog.Copies), "份数", 68);
        Column(nameof(LabelPrintLog.Engine), "方式", 95);
        Column(nameof(LabelPrintLog.PrinterName), "打印机", 115);
        Column(nameof(LabelPrintLog.OperatorName), "操作人", 100);
        Column(nameof(LabelPrintLog.OriginalId), "原任务", 86);
        _grid.SelectionChanged += (_, _) => SelectionChanged();
        _grid.CellDoubleClick += async (_, e) => { if (e.RowIndex >= 0) await OpenAsync(false); };
        _summary.Dock = DockStyle.Bottom;
        _summary.Height = 48;
        _summary.AutoEllipsis = true;
        _summary.UseMnemonic = false;
        var card = UiChrome.CreateCard();
        card.Controls.AddRange(_grid, _summary);
        var bottom = UiChrome.CreatePagerBar();
        bottom.Controls.Add(_pager);
        _pager.ValueChanged += async (_, e) => { if (!_busy && e.Current > 0) await QueryAsync(e.Current); };
        Controls.AddRange(card, bottom, toolbar);
    }

    private static DateTimePicker DateField(DateTime date) => new()
    {
        Value = date, Format = DateTimePickerFormat.Custom, CustomFormat = "yyyy-MM-dd",
        Width = 140, Margin = new Padding(3, 10, 3, 10)
    };
    private static AntdUI.Input Filter(string placeholder) => new()
    {
        PlaceholderText = placeholder, AllowClear = true, Size = new Size(124, UiTheme.ControlHeight)
    };

    protected override async void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        await QueryAsync(1);
    }

    private void SelectionChanged()
    {
        var item = Current;
        _details.Enabled = item != null && !_busy;
        _reprint.Enabled = _details.Enabled && item is { TemplateId: not null, IsPreview: false }
            && AppSession.HasPermission(LabelPermissions.Print) && AppSession.HasPermission(LabelPermissions.Reprint);
        _summary.Text = (AppHost.DemoMode ? "演示模式 · " : "") +
            (item == null ? "暂无记录" : $"#{item.Id}  {item.Message}  {item.ReprintReason}");
    }

    private async Task QueryAsync(int page)
    {
        if (_busy) return;
        _busy = true;
        try
        {
            var filter = new LabelLogFilter(_from.Value.Date, _to.Value.Date.AddDays(1),
                _template.Text.Trim(), _material.Text.Trim(), _barcode.Text.Trim(), _printer.Text.Trim(),
                _status.SelectedIndex > 0 ? _status.Text : "");
            if (_filter != filter) page = 1;
            var result = await AppHost.Labels.LogsAsync(filter, page, _pager.PageSize);
            if (IsDisposed) return;
            _filter = filter;
            foreach (var item in result.Items)
            {
                item.TemplateName ??= item.TemplatePath;
                item.OperatorName ??= item.CreateUserId?.ToString();
            }
            _grid.DataSource = result.Items;
            _pager.Total = result.Total;
            _pager.Current = page;
        }
        catch (Exception ex) { if (!IsDisposed) UiNotify.Warn(this, $"查询标签日志失败：{ex.Message}"); }
        finally
        {
            _busy = false;
            if (!IsDisposed) SelectionChanged();
        }
    }

    private async Task OpenAsync(bool reprint)
    {
        if (_busy || Current is not { } row) return;
        if (reprint && !_reprint.Enabled) return;
        _busy = true;
        try
        {
            var log = await AppHost.Labels.DetailAsync(row.Id);
            if (IsDisposed) return;
            if (reprint)
            {
                // 重打的重打仍从最初任务取原图，避免多个 DPI 来回缩放。
                if (log.OriginalId.HasValue) log = await AppHost.Labels.DetailAsync(log.OriginalId.Value);
                if (IsDisposed) return;
                using var dialog = new LabelPrintForm(log);
                dialog.ShowDialog(this);
            }
            else ShowDetails(log);
        }
        catch (Exception ex) { if (!IsDisposed) UiNotify.Warn(this, ex.Message); }
        finally
        {
            _busy = false;
            if (!IsDisposed) SelectionChanged();
        }
        if (reprint && !IsDisposed) await QueryAsync(1);
    }

    private void ShowDetails(LabelPrintLog log)
    {
        using var dialog = new Form
        {
            Text = $"打印任务 #{log.Id} · {log.TemplateName ?? log.Engine}",
            StartPosition = FormStartPosition.CenterParent, Size = new Size(960, 580),
            MinimumSize = new Size(680, 420), BackColor = UiTheme.CardBack, Padding = new Padding(16)
        };
        var snapshot = string.IsNullOrEmpty(log.SnapshotJson) ? null : LabelService.Snapshot(log);
        using var bitmap = snapshot == null ? null : LabelRenderer.Restore(snapshot, snapshot.Printer.Dpi);
        var text = $"操作人：{log.OperatorName ?? log.CreateUserId?.ToString()}\r\n时间：{log.CreateTime:yyyy-MM-dd HH:mm:ss}\r\n" +
            $"打印机：{log.PrinterName}  {log.Engine}\r\n份数：{log.Copies}\r\n结果：{log.Status} {log.Message}\r\n";
        if (log.OriginalId != null) text += $"原任务：#{log.OriginalId}\r\n重打原因：{log.ReprintReason}\r\n";
        if (snapshot == null)
            text += $"\r\n物料：{log.MaterialCode}\r\n批次：{log.BatchNo}\r\n条码：{log.Barcode}\r\n模板：{log.TemplatePath}\r\n此记录无原图快照，不能重打。";
        else
        {
            var p = snapshot.Printer;
            text += $"目标：{(p.Mode == LabelMode.USB ? p.Queue : $"{p.Ip}:{p.Port}")}\r\n" +
                $"v{log.TemplateVersion}  ·  {snapshot.Design.Width} × {snapshot.Design.Height} mm  ·  {p.Dpi} dpi\r\n\r\n";
            foreach (var f in snapshot.Design.Fields)
                text += $"{f.Caption} ({f.Key})：{snapshot.Values.GetValueOrDefault(f.Key)}\r\n";
        }
        dialog.Controls.AddRange(new PictureBox { Image = bitmap, Dock = DockStyle.Fill, SizeMode = PictureBoxSizeMode.Zoom },
            new TextBox { Dock = DockStyle.Left, Width = 330, Text = text, Multiline = true, ReadOnly = true,
                Font = UiTheme.UiFont(), ScrollBars = ScrollBars.Vertical, BackColor = UiTheme.CardBack, BorderStyle = BorderStyle.None });
        dialog.ShowDialog(this);
    }
}
