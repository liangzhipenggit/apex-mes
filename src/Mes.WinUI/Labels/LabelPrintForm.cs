using System.Drawing.Imaging;
using Mes.BLL;
using Mes.Common;
using Mes.Models;

namespace Mes.WinUI;

/// <summary>正常打印和日志重打共用预览/确认流程，后者只接受日志中冻结的内容。</summary>
public sealed class LabelPrintForm : SecureForm, ITabCloseGuard
{
    private readonly LabelPrintLog? _source;
    private readonly LabelSnapshot? _original;
    private readonly ComboBox _templates = Choice();
    private readonly ComboBox _printers = Choice();
    private readonly NumericUpDown _copies = new() { Minimum = 1, Maximum = 999, Value = 1 };
    private readonly TextBox _reason = new() { MaxLength = 300, PlaceholderText = "必填，例如：原标签破损" };
    private readonly TableLayoutPanel _fields = new() { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2 };
    private readonly Dictionary<string, TextBox> _editors = [];
    private readonly PictureBox _image = new() { Dock = DockStyle.Fill, SizeMode = PictureBoxSizeMode.Zoom, BackColor = UiTheme.PageBack };
    private readonly Label _description = new() { Dock = DockStyle.Top, Height = 54, TextAlign = ContentAlignment.MiddleLeft };
    private readonly Label _notice = new() { Dock = DockStyle.Bottom, Height = 64, TextAlign = ContentAlignment.MiddleLeft };
    private readonly AntdUI.Button _submit;
    private readonly Panel _workspace = new() { Dock = DockStyle.Fill, BackColor = UiTheme.PageBack };
    private LabelDesign? _design;
    private LabelSnapshot? _preview;
    private bool _busy;

    public LabelPrintForm() : this(null) { }

    internal LabelPrintForm(LabelPrintLog? source)
    {
        _source = source;
        _original = source == null ? null : LabelService.Snapshot(source);
        Text = source == null ? "标签打印" : $"重打标签 · 原任务 #{source.Id}";
        Font = UiTheme.UiFont();
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(1080, 680);
        AutoScroll = true;
        _workspace.MinimumSize = new Size(810, 480);
        _workspace.Padding = new Padding(10);
        var toolbar = new PageToolbar();
        var title = FormUi.Section((AppHost.DemoMode ? "演示模式 · " : "") + Text, 0, 0);
        title.Dock = DockStyle.Fill;
        toolbar.LeftHost.Controls.Add(title);
        var configure = PageToolbar.ActionButton("打印机配置", LabelPermissions.Configure, AntdUI.TTypeMini.Default, 142, "SettingOutlined");
        configure.Click += (_, _) => Configure();
        if (_source == null)
        {
            var legacy = PageToolbar.ActionButton("兼容打印", LabelPermissions.Print, AntdUI.TTypeMini.Default, 118);
            legacy.Enabled = !AppHost.DemoMode;
            legacy.Click += (_, _) =>
            {
                using var dialog = new LegacyLabelPrintForm();
                dialog.ShowDialog(this);
            };
            var refresh = PageToolbar.ActionButton("刷新", LabelPermissions.Print, AntdUI.TTypeMini.Default, iconSvg: MenuIcons.Action.Refresh);
            refresh.Click += async (_, _) => await LoadOptionsAsync();
            toolbar.AddActions(legacy, refresh);
        }
        toolbar.AddActions(configure);

        var left = new Panel { Dock = DockStyle.Left, Width = 395, Padding = new Padding(16), AutoScroll = true,
            BackColor = UiTheme.CardBack };
        _fields.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 110));
        _fields.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        left.Controls.Add(_fields);
        var right = UiChrome.CreateCard();
        var actions = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, Height = 56,
            BackColor = Color.Transparent, Padding = new Padding(0, 6, 0, 0)
        };
        var preview = PageToolbar.ActionButton("生成预览", LabelPermissions.Print, AntdUI.TTypeMini.Default, 128, MenuIcons.Action.Eye);
        preview.Click += (_, _) => Preview();
        _submit = PageToolbar.ActionButton(_source == null ? "确认打印" : "确认重打",
            _source == null ? LabelPermissions.Print : LabelPermissions.Reprint,
            AntdUI.TTypeMini.Primary, 138, MenuIcons.Action.Print);
        _submit.Enabled = false;
        _submit.Click += async (_, _) => await SubmitAsync();
        actions.Controls.AddRange(_submit, preview);
        right.Controls.AddRange(_image, _description, _notice, actions);
        _workspace.Controls.AddRange(right, left, toolbar);
        Controls.Add(_workspace);
        _templates.SelectedIndexChanged += (_, _) => { if (!_busy) BuildFields(); };
        _printers.SelectedIndexChanged += (_, _) => ResetPreview();
        FormClosing += (_, e) => { if (_busy && _source != null) e.Cancel = true; };
    }

    private static ComboBox Choice() => new() { DropDownStyle = ComboBoxStyle.DropDownList, DropDownWidth = 335 };

    protected override async void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        await LoadOptionsAsync();
    }

    private async Task LoadOptionsAsync()
    {
        if (_busy) return;
        _busy = true;
        _workspace.Enabled = false;
        try
        {
            ResetPreview();
            if (_original == null)
            {
                var oldId = (_templates.SelectedItem as LabelTemplate)?.Id;
                var list = await AppHost.Labels.ListAsync(true);
                if (IsDisposed) return;
                _templates.Items.Clear();
                _templates.Items.AddRange(list.ToArray());
                if (list.Count > 0) _templates.SelectedIndex = Math.Max(0, list.FindIndex(t => t.Id == oldId));
            }
            LoadPrinters((_printers.SelectedItem as LabelPrinter)?.Name);
            BuildFields();
            if (_original != null && _printers.SelectedItem != null) Preview();
        }
        catch (Exception ex)
        {
            if (!IsDisposed) Notify("加载失败，请确认已执行标签管理升级脚本。" + ex.Message, true);
        }
        finally
        {
            _busy = false;
            if (!IsDisposed) _workspace.Enabled = true;
        }
    }

    private void LoadPrinters(string? name)
    {
        ResetPreview();
        var list = LabelPrinters.Load();
        _printers.Items.Clear();
        _printers.Items.AddRange(list.ToArray());
        // 另一工位上同名打印机的 IP 或队列可能不同，重打时不能默认改发到其他设备。
        if (name != null) _printers.SelectedIndex = list.FindIndex(p => p.Name == name);
        else if (_original != null) _printers.SelectedIndex = list.IndexOf(_original.Printer);
        else if (list.Count == 1) _printers.SelectedIndex = 0;
    }

    private void Configure()
    {
        if (!AppSession.HasPermission(LabelPermissions.Configure)) return;
        try
        {
            using var dialog = new LabelPrinterDialog((_printers.SelectedItem as LabelPrinter)?.Name);
            if (dialog.ShowDialog(this) == DialogResult.OK)
            {
                LoadPrinters(dialog.SelectedName);
                ResetPreview();
            }
        }
        catch (Exception ex) { Notify(ex.Message, true); }
    }

    private void BuildFields()
    {
        _fields.SuspendLayout();
        try
        {
            foreach (Control c in _fields.Controls.Cast<Control>().ToArray())
            {
                _fields.Controls.Remove(c);
                if (c != _templates && c != _printers && c != _copies && c != _reason) c.Dispose();
            }
            _fields.RowStyles.Clear();
            _fields.RowCount = 0;
            _editors.Clear();
            var template = _templates.SelectedItem as LabelTemplate;
            _design = _original?.Design ?? template?.Load(true);
            if (_source == null) Row("已发布模板", _templates);
            else Row("原始模板", new Label { Text = $"{_design!.Name} · v{_source.TemplateVersion}", AutoSize = true });
            Row("打印机", _printers);
            Row("打印份数", _copies);
            if (_source != null) Row("重打原因 *", _reason);
            if (_design != null)
            {
                var values = _original?.Values ?? _design.Defaults();
                foreach (var f in _design.Fields)
                {
                    var input = new TextBox
                    {
                        Text = values.GetValueOrDefault(f.Key) ?? "", ReadOnly = _source != null,
                        PlaceholderText = f.Scan ? "扫码或输入" : f.Key
                    };
                    if (_source == null && f.Scan)
                        ScanCapture.Bind(input, _ => Task.CompletedTask,
                            new ScanCaptureOptions { ClearAfterRead = false, MinLength = 1 });
                    input.TextChanged += (_, _) => ResetPreview();
                    _editors.Add(f.Key, input);
                    Row((string.IsNullOrEmpty(f.Caption) ? f.Key : f.Caption) + (f.Required ? " *" : ""), input);
                }
            }
            ResetPreview();
        }
        finally { _fields.ResumeLayout(true); }
    }

    private void Row(string text, Control input)
    {
        int row = _fields.RowCount++;
        _fields.RowStyles.Add(new RowStyle(SizeType.Absolute, 48));
        var caption = FormUi.Caption(text, 0, 0);
        caption.Dock = DockStyle.Fill;
        caption.AutoEllipsis = true;
        input.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        _fields.Controls.Add(caption, 0, row);
        _fields.Controls.Add(input, 1, row);
    }

    private void Notify(string text, bool error = false)
    {
        _notice.ForeColor = error ? Color.Firebrick : UiTheme.Primary;
        _notice.Text = text;
    }

    private void ResetPreview()
    {
        _submit.Enabled = false;
        _preview = null;
        var previous = _image.Image;
        _image.Image = null;
        previous?.Dispose();
        _description.Text = _design == null ? "暂无已发布模板" : $"{_design.Name}   ·   {_design.Width} × {_design.Height} mm";
        Notify(_design == null ? "请在「标签模板设计」发布模板后刷新。" :
            _printers.Items.Count == 0 ? "请先配置打印机。未配置时仅可预览。" :
            _printers.SelectedItem == null ? "请明确选择目标打印机，再生成预览。" :
            "请生成预览，核对内容后再提交。扫码不会自动打印。");
    }

    private void Preview()
    {
        ResetPreview();
        if (_design == null) return;
        try
        {
            var printer = _printers.SelectedItem as LabelPrinter;
            var dpi = printer?.Dpi ?? _original?.Printer.Dpi ?? 203;
            if (_original == null)
            {
                // 跨夜运行时只刷新尚未手动修改的日期，不改变重打数据。
                foreach (var field in _design.Fields.Where(f => f.DefaultValue == "{Today}"))
                {
                    var editor = _editors[field.Key];
                    if (!editor.Modified) editor.Text = DateTime.Today.ToString("yyyy-MM-dd");
                }
            }
            var values = _original?.Values ?? _editors.ToDictionary(x => x.Key, x => x.Value.Text.Trim());
            var bitmap = _original == null ? LabelRenderer.Render(_design, values, dpi) : LabelRenderer.Restore(_original, dpi);
            _image.Image = bitmap;
            _description.Text += $"   ·   {dpi} dpi";
            if (printer == null) return;
            LabelTransport.Validate(printer);
            using var stream = new MemoryStream();
            bitmap.Save(stream, ImageFormat.Png);
            _preview = new(_design, values, printer, stream.ToArray());
            _submit.Enabled = true;
            Notify(_original != null && dpi != _original.Printer.Dpi
                ? "目标分辨率已改变，已按原尺寸转换并校验码值。请核对预览。"
                : $"已生成预览 · {Target(printer)}");
        }
        catch (Exception ex) { Notify(ex.Message, true); }
    }

    private static string Target(LabelPrinter p) => p.Mode == LabelMode.USB ? p.Queue : $"{p.Mode} {p.Ip}:{p.Port}";

    private async Task SubmitAsync()
    {
        if (_busy || _preview == null || _image.Image == null) return;
        var snapshot = _preview;
        var count = (int)_copies.Value;
        if (_source != null && string.IsNullOrWhiteSpace(_reason.Text)) { Notify("请先填写重打原因。", true); return; }
        var template = _templates.SelectedItem as LabelTemplate;
        var version = _source?.TemplateVersion ?? template!.Version;
        var id = _source?.TemplateId ?? template!.Id;
        if (!UiNotify.Confirm(TopLevelControl as Form,
            $"{snapshot.Design.Name} v{version} × {count} 份\n{snapshot.Printer.Name} · {Target(snapshot.Printer)}" +
            (_source == null ? "" : $"\n原任务 #{_source.Id}，重打原因：{_reason.Text}"),
            AppHost.DemoMode ? "确认模拟打印" : Text)) return;
        using var image = (Bitmap)_image.Image.Clone();
        _busy = true;
        _workspace.Enabled = false;
        try
        {
            var result = await AppHost.Labels.SubmitAsync(id, version, snapshot, count,
                () => LabelTransport.SendAsync(snapshot.Printer, image, count), _source?.Id, _reason.Text);
            if (IsDisposed) return;
            ResetPreview();
            var failed = result.Status is LabelSubmission.Failed or LabelSubmission.Unknown;
            Notify($"{result.Status}：{result.Message}", failed);
            if (_source != null || failed)
                UiNotify.Alert(TopLevelControl as Form, result.Message, result.Status,
                    failed ? AntdUI.TType.Warn : AntdUI.TType.Success);
            if (_source != null && result.Status != LabelSubmission.Failed)
            {
                _busy = false;
                DialogResult = DialogResult.OK;
            }
        }
        catch (Exception ex)
        {
            if (!IsDisposed) Notify($"未提交打印：{ex.Message}", true);
        }
        finally
        {
            _busy = false;
            if (!IsDisposed) _workspace.Enabled = true;
        }
    }

    public bool CanCloseTab()
    {
        if (!_busy) return true;
        UiNotify.Warn(TopLevelControl as Form, "请等待标签任务结束后再关闭。");
        return false;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _image.Image?.Dispose();
        base.Dispose(disposing);
    }
}
