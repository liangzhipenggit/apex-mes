using System.Text.RegularExpressions;
using Mes.BLL;
using Mes.Common;
using Mes.Models;
using Iot = Mes.Models.Industrial;

namespace Mes.WinUI;

internal sealed class IndustrialDeviceDialog : AntdUI.Window
{
    private readonly DeviceConfig? _original;
    private readonly AntdUI.Input _code = new() { PlaceholderText = "例如 PLC_01" };
    private readonly AntdUI.Select _driver = new() { List = true };
    private readonly AntdUI.Input _port = new() { PlaceholderText = "例如 COM1" };
    private readonly AntdUI.Input _baud = new();
    private readonly AntdUI.Select _parity = new() { List = true };
    private readonly AntdUI.Select _stop = new() { List = true };
    private readonly AntdUI.Input _station = new();
    private readonly AntdUI.Input _interval = new();
    private readonly DataGridView _points = new();
    private readonly AntdUI.Button _save = PageToolbar.ActionButton("保存", Iot.Configure,
        AntdUI.TTypeMini.Primary, iconSvg: MenuIcons.Action.Save);
    private bool _saving;
    internal string SavedCode { get; private set; } = "";

    internal IndustrialDeviceDialog(DeviceConfig? original)
    {
        _original = original;
        Text = original == null ? "新增设备" : "编辑设备";
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(960, 630);
        MinimumSize = new Size(850, 570);
        BackColor = UiTheme.CardBack;
        MinimizeBox = false;
        var header = UiChrome.CreateDialogHeader(Text, "设备码和点码：1–40 位英文字母、数字、下划线或短横线", true);

        var config = original ?? new DeviceConfig();
        _code.Text = config.Code;
        _code.Enabled = _driver.Enabled = original == null;
        _port.Text = config.Port;
        _baud.Text = config.Baud.ToString();
        _station.Text = config.Station.ToString();
        _interval.Text = config.IntervalSeconds.ToString();
        Choices(_driver, config.Driver, Iot.Hz, Iot.Plc);
        Choices(_parity, config.Parity, "None", "Odd", "Even", "Mark", "Space");
        Choices(_stop, config.StopBits.ToString(), "1", "2");

        var fields = new TableLayoutPanel
        {
            Dock = DockStyle.Top, Height = 158, Padding = new Padding(12, 8, 12, 0), ColumnCount = 6, RowCount = 3
        };
        for (int i = 0; i < 3; i++)
        {
            fields.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 92));
            fields.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f / 3));
            fields.RowStyles.Add(new RowStyle(SizeType.Percent, 100f / 3));
        }
        void Field(int index, string name, Control editor)
        {
            var caption = FormUi.Caption(name, 0, 0);
            caption.Dock = editor.Dock = DockStyle.Fill;
            fields.Controls.Add(caption, index % 3 * 2, index / 3);
            fields.Controls.Add(editor, index % 3 * 2 + 1, index / 3);
        }
        Field(0, "设备码", _code);
        Field(1, "驱动", _driver);
        Field(2, "串口", _port);
        Field(3, "波特率", _baud);
        Field(4, "校验位", _parity);
        Field(5, "停止位", _stop);
        Field(6, "站号", _station);
        Field(7, "周期 (秒)", _interval);

        var tools = new PageToolbar { Height = 68 };
        var hint = FormUi.Hint("", 0, 0, 500);
        hint.Dock = DockStyle.Fill;
        tools.LeftHost.Controls.Add(hint);
        var add = PageToolbar.ActionButton("新增点位", Iot.Configure, AntdUI.TTypeMini.Default);
        var remove = PageToolbar.ActionButton("删除点位", Iot.Configure, AntdUI.TTypeMini.Default);
        tools.AddActions(add, remove);
        UiChrome.StyleGrid(_points);
        _points.ReadOnly = false;
        _points.SelectionMode = DataGridViewSelectionMode.CellSelect;
        _points.EditMode = DataGridViewEditMode.EditOnEnter;
        _points.Columns.AddRange(IndustrialPage.Column("点码", 160), IndustrialPage.Column("地址", 86),
            new DataGridViewComboBoxColumn
            {
                HeaderText = "类型", MinimumWidth = 114, Items = { "Coil", "UInt16", "Int16" },
                FlatStyle = FlatStyle.Flat, SortMode = DataGridViewColumnSortMode.NotSortable
            },
            IndustrialPage.Column("倍率", 85), IndustrialPage.Column("单位", 82),
            new DataGridViewCheckBoxColumn { HeaderText = "可写", MinimumWidth = 78 },
            IndustrialPage.Column("下限", 92), IndustrialPage.Column("上限", 92));
        if (config.Driver == Iot.Plc)
            foreach (var point in config.Points) AddPoint(point);
        else
            AddPoint(new DevicePoint());
        add.Click += (_, _) =>
        {
            _points.EndEdit();
            int row = AddPoint(new DevicePoint());
            _points.CurrentCell = _points[0, row];
        };
        remove.Click += (_, _) =>
        {
            if (_points.CurrentRow is { } row) _points.Rows.Remove(row);
        };

        var body = new Panel { Dock = DockStyle.Fill, Padding = new Padding(18, 6, 18, 0) };
        var fixedPoints = FormUi.Caption("", 0, 0);
        fixedPoints.Dock = DockStyle.Fill;
        fixedPoints.TextAlign = ContentAlignment.TopLeft;
        fixedPoints.Padding = new Padding(12, 18, 0, 0);
        fixedPoints.Text = string.Join("\n\n", Iot.HzPoints().Select(p =>
            $"{(p.Code == "Temperature" ? "温度" : "湿度")}　{p.Code}　地址 {p.Address}　{p.Type}　倍率 {p.Scale}　{p.Unit}"));
        body.Controls.AddRange(_points, fixedPoints);
        void SwitchDriver()
        {
            bool plc = _driver.SelectedValue as string == Iot.Plc;
            add.Visible = remove.Visible = _points.Visible = plc;
            fixedPoints.Visible = !plc;
            hint.Text = plc ? "PLC 点位 · 地址 0–65535，Coil 倍率为 1，写入值为 0 或 1。" : "温湿度测点由驱动固定，只读。";
        }
        _driver.SelectedValueChanged += (_, _) => SwitchDriver();
        SwitchDriver();

        var footer = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom, Height = 70, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(12, 8, 12, 0)
        };
        var cancel = PageToolbar.ActionButton("取消", null, AntdUI.TTypeMini.Default);
        cancel.Click += (_, _) => Close();
        _save.Click += async (_, _) => await SaveAsync();
        FormClosing += (_, e) => e.Cancel = _saving;
        footer.Controls.AddRange(cancel, _save);
        Controls.AddRange(body, footer, tools, fields, header);
    }

    private static void Choices(AntdUI.Select list, string current, params string[] values)
    {
        foreach (var value in values)
        {
            var text = value switch
            {
                "None" => "无校验", "Odd" => "奇校验", "Even" => "偶校验",
                "Mark" => "标记校验", "Space" => "空格校验", _ => value
            };
            list.Items.Add(new AntdUI.SelectItem(text, value));
            if (value == current)
            {
                list.SelectedValue = value;
                list.Text = text;
            }
        }
    }

    private int AddPoint(DevicePoint p) => _points.Rows.Add(p.Code, p.Address, p.Type, p.Scale, p.Unit,
        p.Writable, p.Min?.ToString() ?? "", p.Max?.ToString() ?? "");

    private static bool ValidCode(string code) => Regex.IsMatch(code, @"\A[A-Za-z0-9_-]{1,40}\z");

    private List<DevicePoint> ReadPoints()
    {
        if (!_points.EndEdit() || _points.Rows.Count == 0) throw new FormatException("请至少配置一个有效的 PLC 点位。");
        var points = new List<DevicePoint>();
        var codes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (DataGridViewRow row in _points.Rows)
        {
            string Cell(int index) => row.Cells[index].Value?.ToString()?.Trim() ?? "";
            FormatException Error(string reason) => new($"第 {row.Index + 1} 行：{reason}");
            decimal? Limit(int index)
            {
                if (Cell(index).Length == 0) return null;
                if (!IndustrialPage.TryNumber(Cell(index), out var n)) throw Error("上下限必须是数字。");
                return n;
            }
            var code = Cell(0);
            if (!ValidCode(code) || !codes.Add(code)) throw Error("点码格式错误或重复。");
            if (!ushort.TryParse(Cell(1), out var address)) throw Error("地址必须是 0–65535 的整数。");
            var type = Cell(2);
            if (type is not ("Coil" or "UInt16" or "Int16")) throw Error("请选择点位类型。");
            if (!IndustrialPage.TryNumber(Cell(3), out var scale) || scale <= 0 || (type == "Coil" && scale != 1))
                throw Error("倍率必须大于 0，Coil 倍率必须为 1。");
            var min = Limit(6);
            var max = Limit(7);
            if (min > max) throw Error("下限不能大于上限。");
            points.Add(new DevicePoint
            {
                Code = code, Address = address, Type = type, Scale = scale, Unit = Cell(4),
                Writable = row.Cells[5].Value is true, Min = min, Max = max
            });
        }
        return points;
    }

    private DeviceConfig ReadConfig()
    {
        var code = _original?.Code ?? _code.Text.Trim();
        var driver = _original?.Driver ?? _driver.SelectedValue as string;
        if (!ValidCode(code)) throw new FormatException("设备码限 1–40 位英文字母、数字、下划线或短横线。");
        if (driver is not (Iot.Plc or Iot.Hz)) throw new FormatException("请选择设备驱动。");
        if (string.IsNullOrWhiteSpace(_port.Text) || !int.TryParse(_baud.Text, out int baud) || baud <= 0 ||
            _parity.SelectedValue is not string parity || !int.TryParse(_stop.SelectedValue as string, out int stop))
            throw new FormatException("请检查串口、波特率、校验位和停止位。");
        if (!int.TryParse(_station.Text, out int station) || station is < 1 or > 247)
            throw new FormatException("站号必须是 1–247 的整数。");
        if (!int.TryParse(_interval.Text, out int interval) || interval <= 0)
            throw new FormatException("采集周期必须为正整数秒。");
        return new DeviceConfig
        {
            Code = code, Driver = driver, Port = _port.Text.Trim().ToUpperInvariant(), Baud = baud,
            Station = station, Parity = parity, StopBits = stop, IntervalSeconds = interval,
            Version = _original?.Version ?? 0, Enabled = false, Points = driver == Iot.Hz ? Iot.HzPoints() : ReadPoints()
        };
    }

    private async Task SaveAsync()
    {
        if (_saving || !AppSession.HasPermission(Iot.Collect) || !AppSession.HasPermission(Iot.Configure)) return;
        if (_original?.Enabled == true)
        {
            UiNotify.Warn(this, "请先停用设备再编辑。");
            return;
        }
        try
        {
            var config = ReadConfig();
            _save.Loading = _saving = true;
            await AppHost.IndustrialClient.SaveAsync(config);
            SavedCode = config.Code;
            _saving = false;
            DialogResult = DialogResult.OK;
        }
        catch (Exception ex)
        {
            _save.Loading = _saving = false;
            UiNotify.Warn(this, ex.Message);
        }
    }
}
