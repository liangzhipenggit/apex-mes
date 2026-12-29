using System.Drawing.Printing;
using System.Text.Json;
using Mes.BLL;
using Mes.Common;
using Mes.Models;

namespace Mes.WinUI;

internal static class LabelPrinters
{
    private static string FileName => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "IndustrialMES",
        AppHost.DemoMode ? "demo-label-printers.json" : "label-printers.json");

    public static List<LabelPrinter> Load()
    {
        if (File.Exists(FileName))
            return JsonSerializer.Deserialize<List<LabelPrinter>>(File.ReadAllText(FileName)) ?? [];
        return AppHost.DemoMode
            ? [new LabelPrinter { Name = "演示标签机", Ip = "192.0.2.10" }] : [];
    }

    public static void Save(List<LabelPrinter> printers)
    {
        if (!AppSession.IsAuthenticated || !AppSession.HasPermission(LabelPermissions.Configure))
            throw new UnauthorizedAccessException("没有配置打印机的权限。");
        Directory.CreateDirectory(Path.GetDirectoryName(FileName)!);
        var temp = FileName + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(printers));
            File.Move(temp, FileName, true);
        }
        finally { File.Delete(temp); }
        AuditLog.Write($"{AppSession.UserName} 更新了本机标签打印机配置（{printers.Count} 台）。");
    }
}

internal sealed class LabelPrinterDialog : Form
{
    private readonly List<LabelPrinter> _printers = LabelPrinters.Load();
    private readonly ComboBox _profiles = Choice();
    private readonly TextBox _name = new() { MaxLength = 100 };
    private readonly ComboBox _mode = Choice();
    private readonly TextBox _ip = new();
    private readonly NumericUpDown _port = Number(1, 65535);
    private readonly ComboBox _queue = Choice();
    private readonly ComboBox _dpi = Choice();
    private readonly NumericUpDown _gap = Number(0, 50, 1);
    private readonly NumericUpDown _x = Number(-50, 50, 1);
    private readonly NumericUpDown _y = Number(-50, 50, 1);
    internal string? SelectedName { get; private set; }

    public LabelPrinterDialog(string? selected)
    {
        Text = "本机打印机配置";
        StartPosition = FormStartPosition.CenterParent;
        Font = UiTheme.UiFont();
        BackColor = UiTheme.CardBack;
        ClientSize = new Size(540, 580);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        _profiles.Items.Add("＋ 新增打印机");
        _profiles.Items.AddRange(_printers.ToArray());
        _mode.Items.AddRange(["网络直连 · TSPL", "网络直连 · ZPL", "USB · Windows 驱动"]);
        _dpi.Items.AddRange([203, 300, 600]);
        var form = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, Padding = new Padding(20) };
        form.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 135));
        form.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        void Row(string title, Control field)
        {
            var row = form.RowCount++;
            form.RowStyles.Add(new RowStyle(SizeType.Absolute, 44));
            var caption = FormUi.Caption(title, 0, 0);
            caption.Dock = DockStyle.Fill;
            field.Anchor = AnchorStyles.Left | AnchorStyles.Right;
            form.Controls.Add(caption, 0, row);
            form.Controls.Add(field, 1, row);
        }
        Row("配置", _profiles);
        Row("名称", _name);
        Row("打印方式", _mode);
        Row("IPv4 地址", _ip);
        Row("端口", _port);
        Row("打印队列", _queue);
        Row("分辨率 (dpi)", _dpi);
        Row("间隙 (mm)", _gap);
        Row("水平偏移 (mm)", _x);
        Row("垂直偏移 (mm)", _y);
        var actions = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 70, Padding = new Padding(16, 0, 16, 0),
            FlowDirection = FlowDirection.RightToLeft };
        var save = PageToolbar.ActionButton("保存", LabelPermissions.Configure, AntdUI.TTypeMini.Primary);
        var delete = PageToolbar.ActionButton("删除", LabelPermissions.Configure, AntdUI.TTypeMini.Error);
        actions.Controls.AddRange(save, delete);
        Controls.AddRange(form, actions);
        _mode.SelectedIndexChanged += (_, _) =>
        {
            var usb = _mode.SelectedIndex == (int)LabelMode.USB;
            _ip.Enabled = _port.Enabled = _gap.Enabled = !usb;
            _queue.Enabled = usb;
            if (!usb || _queue.Items.Count > 0) return;
            try
            {
                foreach (string printer in PrinterSettings.InstalledPrinters) _queue.Items.Add(printer);
            }
            catch (Exception ex) { UiNotify.Warn(this, $"无法枚举 Windows 打印队列：{ex.Message}"); }
        };
        _profiles.SelectedIndexChanged += (_, _) =>
        {
            var p = _profiles.SelectedItem as LabelPrinter ?? new();
            delete.Enabled = _profiles.SelectedIndex > 0;
            _name.Text = p.Name;
            _mode.SelectedIndex = (int)p.Mode;
            _ip.Text = p.Ip;
            _port.Value = p.Port;
            _dpi.SelectedItem = p.Dpi;
            _queue.SelectedIndex = _queue.FindStringExact(p.Queue);
            _gap.Value = (decimal)p.Gap;
            _x.Value = (decimal)p.OffsetX;
            _y.Value = (decimal)p.OffsetY;
        };
        _profiles.SelectedIndex = _printers.FindIndex(p => p.Name == selected) + 1;
        save.Click += (_, _) => Apply(false);
        delete.Click += (_, _) => Apply(true);
    }

    private void Apply(bool delete)
    {
        try
        {
            var updated = new List<LabelPrinter>(_printers);
            var index = _profiles.SelectedIndex - 1;
            if (index >= 0) updated.RemoveAt(index);
            if (delete)
            {
                if (index < 0 || !UiNotify.Confirm(this, "仅从本机配置中移除此打印机？", "删除打印机")) return;
            }
            else
            {
                var usb = _mode.SelectedIndex == (int)LabelMode.USB;
                var profile = new LabelPrinter
                {
                    Name = _name.Text.Trim(), Mode = (LabelMode)_mode.SelectedIndex,
                    Dpi = (int)_dpi.SelectedItem!, Ip = usb ? "" : _ip.Text.Trim(), Port = (int)_port.Value,
                    Queue = usb ? _queue.Text : "", Gap = usb ? 0 : (float)_gap.Value,
                    OffsetX = (float)_x.Value, OffsetY = (float)_y.Value
                };
                if (profile.Name.Length == 0 || updated.Any(p => p.Name.Equals(profile.Name, StringComparison.OrdinalIgnoreCase)))
                    throw new ArgumentException("请输入不重复的打印机名称。");
                LabelTransport.Validate(profile);
                updated.Add(profile);
                SelectedName = profile.Name;
            }
            LabelPrinters.Save(updated);
            DialogResult = DialogResult.OK;
        }
        catch (Exception ex) { UiNotify.Warn(this, ex.Message); }
    }

    private static ComboBox Choice() => new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private static NumericUpDown Number(int min, int max, int places = 0) => new()
    {
        Minimum = min, Maximum = max, DecimalPlaces = places, Increment = places == 0 ? 1 : 0.1m
    };
}
