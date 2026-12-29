using System.ComponentModel;
using Mes.Models;

namespace Mes.WinUI;

public sealed partial class LabelDesignerForm
{
    private readonly LabelCanvas _canvas = new();
    private readonly ListBox _templates = new()
    {
        Dock = DockStyle.Fill, BorderStyle = BorderStyle.None, IntegralHeight = false,
        Sorted = true, HorizontalScrollbar = true
    };
    private readonly Label _summary = Heading("", 54);
    private readonly Label _status = Heading("", 30);
    private readonly ComboBox _elements = Selector(), _fields = Selector();
    private readonly TextBox _content = new() { Dock = DockStyle.Fill, Multiline = true, ScrollBars = ScrollBars.Vertical };
    private readonly PropertyGrid _properties = new()
    {
        Dock = DockStyle.Fill, ToolbarVisible = false, HelpVisible = false,
        PropertySort = PropertySort.NoSort, LineColor = UiTheme.Border, ViewBorderColor = UiTheme.Border
    };
    private readonly Button _image = new() { Text = "更换内嵌图片", Dock = DockStyle.Fill };
    private readonly Panel _valuePanel = new() { Height = 116, Dock = DockStyle.Bottom };
    private readonly ToolStripButton _publish = new("发布"), _disable = new("停用"), _discard = new("放弃修改"),
        _copy = new("复制"), _delete = new("删除"), _undo = new("撤销"), _redo = new("重做");
    private readonly ToolStripDropDownButton _align = new("对齐纸张");

    private static Label Heading(string text, int height = 34) => new()
    {
        Text = text, Dock = DockStyle.Top, Height = height, AutoEllipsis = true, UseMnemonic = false,
        ForeColor = UiTheme.Primary, TextAlign = ContentAlignment.MiddleLeft, BackColor = UiTheme.CardBack
    };

    private static ComboBox Selector() => new() { Dock = DockStyle.Top, DropDownStyle = ComboBoxStyle.DropDownList };

    private static string Caption(LabelKind kind) => kind switch
    {
        LabelKind.Text => "文本", LabelKind.Code128 => "Code 128", LabelKind.Qr => "二维码",
        LabelKind.Image => "图片", LabelKind.Line => "直线", LabelKind.Rectangle => "矩形", _ => "未知"
    };

    private static ToolStrip Bar() => new()
    {
        Dock = DockStyle.Top, GripStyle = ToolStripGripStyle.Hidden, BackColor = UiTheme.CardBack,
        Padding = new Padding(4, 3, 4, 3), RenderMode = ToolStripRenderMode.System, Font = UiTheme.ShellFont()
    };

    private void BuildLayout()
    {
        SuspendLayout();
        var left = new Panel { Dock = DockStyle.Left, Width = 188, BackColor = UiTheme.CardBack, Padding = new Padding(8) };
        left.Controls.Add(_templates);
        left.Controls.Add(Heading("模板库"));
        left.Controls.Add(Toolbox());
        _templates.SelectedIndexChanged += (_, _) => SwitchTemplate();
        _canvas.Selected += item => Inspect(item);
        _canvas.Edited += () => Commit(_selected);
        _canvas.Dropped += Add;
        _status.Dock = DockStyle.Bottom;
        _status.Padding = new Padding(9, 0, 0, 0);
        Controls.Add(_canvas);
        Controls.Add(Inspector());
        Controls.Add(left);
        Controls.Add(_status);
        Controls.Add(EditBar());
        Controls.Add(TemplateBar());
        ResumeLayout();
    }

    private ToolStrip TemplateBar()
    {
        var bar = Bar();
        var save = new ToolStripButton("保存草稿") { BackColor = UiTheme.Primary, ForeColor = Color.White };
        save.Click += async (_, _) => await SaveAsync();
        _publish.Click += async (_, _) => await SaveAsync(publish: true);
        _disable.Click += async (_, _) => await DisableAsync();
        _discard.Click += (_, _) =>
        {
            if (!CanDiscard()) return;
            Open(_template, _history.SavedCopy());
        };
        var dpi = new ToolStripDropDownButton($"{_dpi} DPI");
        foreach (int value in new[] { 203, 300, 600 })
            dpi.DropDownItems.Add($"{value} DPI", null, (_, _) => { _dpi = value; dpi.Text = $"{value} DPI"; });
        bar.Items.Add("新建", null, (_, _) => New(false));
        bar.Items.Add("物料示例", null, (_, _) => New(true));
        bar.Items.Add("刷新", null, async (_, _) => await ReloadAsync());
        bar.Items.Add(new ToolStripSeparator());
        bar.Items.Add(save);
        bar.Items.Add("另存为", null, async (_, _) => await SaveAsync(copy: true));
        bar.Items.Add(_discard);
        bar.Items.Add(new ToolStripSeparator());
        bar.Items.Add(dpi);
        bar.Items.Add("示例预览", null, (_, _) => _ = RunAsync(() =>
        {
            LabelEditorDialogs.Preview(Host, Document, _dpi, false);
            return Task.CompletedTask;
        }));
        bar.Items.Add(_publish);
        bar.Items.Add(_disable);
        return bar;
    }

    private ToolStrip EditBar()
    {
        var bar = Bar();
        _undo.Click += (_, _) => Inspect(_history.Move(-1));
        _redo.Click += (_, _) => Inspect(_history.Move(1));
        _copy.Click += (_, _) => Duplicate();
        _delete.Click += (_, _) => DeleteSelection();
        string[] names = ["左对齐", "水平居中", "右对齐", "顶对齐", "垂直居中", "底对齐"];
        foreach (var (index, name) in names.Index())
            _align.DropDownItems.Add(name, null, (_, _) => Align(index < 3, index % 3 * 0.5f));
        var zoom = new ToolStripLabel();
        _canvas.ZoomChanged += value => zoom.Text = value;
        var grid = new ToolStripButton("网格") { CheckOnClick = true, Checked = true };
        grid.CheckedChanged += (_, _) => { _canvas.Grid = grid.Checked; _canvas.Invalidate(); };
        var snap = new ToolStripButton("吸附 1 mm") { CheckOnClick = true };
        snap.CheckedChanged += (_, _) => _canvas.Snap = snap.Checked;
        bar.Items.AddRange(new ToolStripItem[] { _undo, _redo, _copy, _delete, _align, new ToolStripSeparator(), grid, snap });
        bar.Items.Add("－", null, (_, _) => _canvas.Zoom(1 / 1.2f));
        bar.Items.Add(zoom);
        bar.Items.Add("＋", null, (_, _) => _canvas.Zoom(1.2f));
        bar.Items.Add("适应", null, (_, _) => _canvas.Zoom(0));
        return bar;
    }

    private Panel Toolbox()
    {
        var panel = new Panel { Dock = DockStyle.Bottom, Height = 178 };
        var tools = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 3 };
        tools.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        tools.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        for (int i = 0; i < 3; i++) tools.RowStyles.Add(new RowStyle(SizeType.Percent, 100 / 3f));
        foreach (var kind in Enum.GetValues<LabelKind>())
        {
            var button = new Button
            {
                Text = Caption(kind), Dock = DockStyle.Fill, Font = UiTheme.ShellFont(9.5f),
                FlatStyle = FlatStyle.Flat, FlatAppearance = { BorderColor = UiTheme.Border }
            };
            Rectangle threshold = Rectangle.Empty;
            button.MouseDown += (_, e) =>
            {
                threshold = new Rectangle(e.Location, Size.Empty);
                threshold.Inflate(SystemInformation.DragSize.Width / 2, SystemInformation.DragSize.Height / 2);
            };
            button.MouseMove += (_, e) =>
            {
                if (e.Button != MouseButtons.Left || threshold.IsEmpty || threshold.Contains(e.Location)) return;
                threshold = Rectangle.Empty;
                button.Capture = false;
                button.DoDragDrop(kind.ToString(), DragDropEffects.Copy);
            };
            button.Click += (_, _) => Add(kind, new PointF(3, 3 + Document.Elements.Count % 5 * 4));
            tools.Controls.Add(button);
        }
        panel.Controls.Add(tools);
        panel.Controls.Add(Heading("工具箱 · 点击或拖入"));
        return panel;
    }

    private Panel Inspector()
    {
        var panel = new Panel { Dock = DockStyle.Right, Width = 248, BackColor = UiTheme.CardBack, Padding = new Padding(9) };
        var actions = new Panel { Dock = DockStyle.Top, Height = 36 };
        var settings = new Button { Text = "名称与尺寸", Dock = DockStyle.Fill };
        settings.Click += (_, _) =>
        {
            if (LabelEditorDialogs.Settings(Host, Document, "模板设置")) Commit(_selected);
        };
        var fields = new Button { Text = "字段管理", Dock = DockStyle.Right, Width = 102 };
        fields.Click += (_, _) =>
        {
            if (LabelEditorDialogs.Fields(Host, Document)) Commit(_selected);
        };
        actions.Controls.Add(settings);
        actions.Controls.Add(fields);
        _elements.SelectedIndexChanged += (_, _) =>
        {
            if (!_binding) Inspect(Document.Elements.ElementAtOrDefault(_elements.SelectedIndex));
        };
        _properties.PropertyValueChanged += (_, e) =>
        {
            if (_selected == null) return;
            if (e.ChangedItem?.PropertyDescriptor is { } property && property.GetValue(_selected) is float value &&
                (!float.IsFinite(value) || Math.Abs(value) > 1000))
            {
                property.SetValue(_selected, e.OldValue);
                _properties.Refresh();
                UiNotify.Warn(Host, "请输入绝对值不超过 1000 的有效数字。");
                return;
            }
            _history.Record(_selected);
            _canvas.Invalidate();
            UpdateActions();
        };
        _image.Click += (_, _) =>
        {
            if (_selected == null || LabelEditorDialogs.ImageBytes(Host) is not { } bytes) return;
            _selected.ImageBytes = bytes;
            Commit(_selected);
        };
        var insert = new Button { Text = "插入", Width = 62, Dock = DockStyle.Right };
        insert.Click += (_, _) =>
        {
            if (_fields.SelectedIndex < 0) return;
            _content.SelectedText = "{" + Document.Fields[_fields.SelectedIndex].Key + "}";
            _content.Focus();
        };
        _content.TextChanged += (_, _) =>
        {
            if (_binding || _selected == null) return;
            _selected.Text = _content.Text;
            _history.Record(_selected, merge: _typing);
            _typing = true;
            _canvas.Invalidate();
            UpdateActions();
        };
        _content.Leave += (_, _) => _typing = false;
        var row = new Panel { Dock = DockStyle.Bottom, Height = 32 };
        row.Controls.Add(_fields);
        row.Controls.Add(insert);
        _valuePanel.Controls.Add(_content);
        _valuePanel.Controls.Add(Heading("内容 · 可插入 {字段}"));
        _valuePanel.Controls.Add(row);
        _image.Dock = DockStyle.Bottom;
        _image.Height = 38;
        panel.Controls.Add(_properties);
        panel.Controls.Add(_image);
        panel.Controls.Add(_valuePanel);
        panel.Controls.Add(_elements);
        panel.Controls.Add(Heading("元素属性"));
        panel.Controls.Add(actions);
        panel.Controls.Add(_summary);
        return panel;
    }

    private void Inspect(LabelElement? item, bool fit = false)
    {
        _selected = item;
        _typing = false;
        _binding = true;
        try
        {
            _canvas.Bind(Document, item, fit);
            _elements.Items.Clear();
            foreach (var (index, element) in Document.Elements.Index())
                _elements.Items.Add($"{index + 1:00}   {Caption(element.Kind)}");
            _elements.SelectedIndex = item == null ? -1 : Document.Elements.IndexOf(item);
            _properties.SelectedObject = item == null ? null : new ElementProperties(item);
            _image.Visible = item?.Kind == LabelKind.Image;
            _valuePanel.Visible = item?.Kind is LabelKind.Text or LabelKind.Code128 or LabelKind.Qr;
            _content.Text = item?.Text ?? "";
            _fields.Items.Clear();
            foreach (var field in Document.Fields) _fields.Items.Add($"{field.Caption}  {{{field.Key}}}");
            if (_fields.Items.Count > 0) _fields.SelectedIndex = 0;
            UpdateActions();
        }
        finally { _binding = false; }
    }

    // 仅显示当前类型可用的属性，仍沿用模型的中文显示名及类型编辑器。
    private sealed class ElementProperties(LabelElement item) : CustomTypeDescriptor
    {
        public override object GetPropertyOwner(PropertyDescriptor? pd) => item;
        public override PropertyDescriptorCollection GetProperties() => GetProperties(null);
        public override PropertyDescriptorCollection GetProperties(Attribute[]? attributes) => new(
            TypeDescriptor.GetProperties(item).Cast<PropertyDescriptor>().Where(p => p.Name switch
            {
                nameof(item.X) or nameof(item.Y) or nameof(item.Width) or nameof(item.Height) => true,
                nameof(item.Stroke) => item.Kind is LabelKind.Line or LabelKind.Rectangle,
                nameof(item.FontName) or nameof(item.FontSize) or nameof(item.Bold) => item.Kind == LabelKind.Text,
                _ => false
            }).ToArray());
    }
}
