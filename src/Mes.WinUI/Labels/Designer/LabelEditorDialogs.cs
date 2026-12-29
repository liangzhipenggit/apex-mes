using System.Drawing.Imaging;
using System.Text.RegularExpressions;
using Mes.Models;

namespace Mes.WinUI;

internal static class LabelEditorDialogs
{
    private static Form Dialog(string title, Size size, string accept, out FlowLayoutPanel footer)
    {
        var dialog = new Form
        {
            Text = title, ClientSize = size, StartPosition = FormStartPosition.CenterParent,
            MinimizeBox = false, MaximizeBox = false, ShowInTaskbar = false,
            FormBorderStyle = FormBorderStyle.FixedDialog, BackColor = UiTheme.CardBack, Padding = new Padding(14)
        };
        footer = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom, Height = 48, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(0, 6, 0, 0)
        };
        var cancel = new Button { Text = "取消", DialogResult = DialogResult.Cancel, Size = new Size(88, 36) };
        var ok = new Button
        {
            Text = accept, Size = new Size(112, 36), DialogResult = DialogResult.OK,
            BackColor = UiTheme.Primary, ForeColor = Color.White, FlatStyle = FlatStyle.Flat
        };
        footer.Controls.AddRange([cancel, ok]);
        dialog.CancelButton = cancel;
        dialog.Controls.Add(footer);
        return dialog;
    }

    internal static bool Settings(Form owner, LabelDesign design, string title)
    {
        using var dialog = Dialog(title, new Size(450, 260), "确定", out _);
        var name = new TextBox { MaxLength = 100, Text = design.Name };
        static NumericUpDown Length(float value) => new()
        {
            DecimalPlaces = 2, Minimum = 0.1m, Maximum = 200, Value = Math.Clamp((decimal)value, 0.1m, 200)
        };
        var width = Length(design.Width);
        var height = Length(design.Height);
        int y = 4;
        FormUi.AddField(dialog, "模板名称", name, ref y, 260);
        FormUi.AddField(dialog, "宽度 (mm)", width, ref y, 150);
        FormUi.AddField(dialog, "高度 (mm)", height, ref y, 150);
        dialog.Shown += (_, _) => { name.Focus(); name.SelectAll(); };
        dialog.FormClosing += (_, e) =>
        {
            if (dialog.DialogResult != DialogResult.OK || !string.IsNullOrWhiteSpace(name.Text)) return;
            e.Cancel = true;
            UiNotify.Warn(dialog, "请填写模板名称。");
            name.Focus();
        };
        if (dialog.ShowDialog(owner) != DialogResult.OK) return false;
        design.Name = name.Text.Trim();
        design.Width = (float)width.Value;
        design.Height = (float)height.Value;
        return true;
    }

    internal static bool Fields(Form owner, LabelDesign design)
    {
        using var dialog = Dialog("字段管理", new Size(820, 460), "应用字段", out var footer);
        var hint = new Label
        {
            Dock = DockStyle.Top, Height = 58, ForeColor = UiTheme.TextPrimary,
            Text = "在末行添加字段。标识以字母或下划线开头，可含数字，最多 64 位。更名会同步替换占位符。\r\n" +
                   "默认值填 {Today} 表示打印当天。勾选「扫码」允许扫码枪录入该字段。"
        };
        var grid = new DataGridView();
        UiChrome.StyleGrid(grid);
        grid.ReadOnly = false;
        grid.AllowUserToAddRows = grid.AllowUserToDeleteRows = true;
        grid.SelectionMode = DataGridViewSelectionMode.CellSelect;
        grid.Columns.AddRange(
            new DataGridViewTextBoxColumn { HeaderText = "字段标识", FillWeight = 170 },
            new DataGridViewTextBoxColumn { HeaderText = "显示名称", FillWeight = 160 },
            new DataGridViewTextBoxColumn { HeaderText = "默认值", FillWeight = 190 },
            new DataGridViewCheckBoxColumn { HeaderText = "必填", FillWeight = 85 },
            new DataGridViewCheckBoxColumn { HeaderText = "扫码", FillWeight = 85 });
        foreach (DataGridViewColumn column in grid.Columns) column.SortMode = DataGridViewColumnSortMode.NotSortable;
        foreach (var field in design.Fields)
        {
            int row = grid.Rows.Add(field.Key, field.Caption, field.DefaultValue, field.Required, field.Scan);
            grid.Rows[row].Tag = field.Key;
        }
        var remove = new Button { Text = "删除当前行", Size = new Size(116, 36) };
        remove.Click += (_, _) =>
        {
            if (grid.CurrentRow is { IsNewRow: false } row) grid.Rows.Remove(row);
        };
        footer.Controls.Add(remove);
        dialog.Controls.Add(hint);
        dialog.Controls.Add(grid);
        grid.BringToFront();

        dialog.FormClosing += (_, e) =>
        {
            if (dialog.DialogResult != DialogResult.OK) return;
            if (!grid.EndEdit()) { e.Cancel = true; return; }
            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var rename = new Dictionary<string, string>();
            var fields = new List<LabelField>();
            foreach (DataGridViewRow row in grid.Rows)
            {
                if (row.IsNewRow) continue;
                string key = row.Cells[0].Value?.ToString()?.Trim() ?? "";
                if (!Regex.IsMatch(key, @"\A[A-Za-z_][A-Za-z0-9_]{0,63}\z") || !keys.Add(key))
                {
                    e.Cancel = true;
                    grid.CurrentCell = row.Cells[0];
                    UiNotify.Warn(dialog, $"第 {row.Index + 1} 行：字段标识为空、格式错误或重复。");
                    return;
                }
                string caption = row.Cells[1].Value?.ToString()?.Trim() ?? "";
                fields.Add(new LabelField
                {
                    Key = key, Caption = caption.Length == 0 ? key : caption,
                    DefaultValue = row.Cells[2].Value?.ToString() ?? "",
                    Required = row.Cells[3].Value is true, Scan = row.Cells[4].Value is true
                });
                if (row.Tag is string old && old != key) rename["{" + old + "}"] = "{" + key + "}";
            }
            if (rename.Count > 0)
                foreach (var item in design.Elements)
                    item.Text = Regex.Replace(item.Text, @"\{[^{}]+\}", m => rename.GetValueOrDefault(m.Value, m.Value));
            design.Fields = fields;
        };
        return dialog.ShowDialog(owner) == DialogResult.OK;
    }

    internal static byte[]? ImageBytes(Form owner)
    {
        using var file = new OpenFileDialog
        {
            Title = "选择嵌入图片（最大 2 MB，最多 400 万像素）",
            Filter = "PNG / JPEG 图片|*.png;*.jpg;*.jpeg"
        };
        if (file.ShowDialog(owner) != DialogResult.OK) return null;
        try
        {
            using var input = file.OpenFile();
            if (input.Length is <= 0 or > 2 * 1024 * 1024) throw new InvalidDataException("图片不能为空或超过 2 MB。");
            var bytes = new byte[(int)input.Length];
            input.ReadExactly(bytes);
            using var stream = new MemoryStream(bytes, writable: false);
            using var image = Image.FromStream(stream);
            if (image.RawFormat.Guid != ImageFormat.Png.Guid && image.RawFormat.Guid != ImageFormat.Jpeg.Guid)
                throw new InvalidDataException("仅支持 PNG 或 JPEG 图片。");
            if ((long)image.Width * image.Height > 4_000_000)
                throw new InvalidDataException("图片超过 400 万像素，请缩小后再导入。");
            return bytes;
        }
        catch (Exception ex)
        {
            UiNotify.Warn(owner, $"图片导入失败：{ex.Message}");
            return null;
        }
    }

    internal static bool Preview(Form owner, LabelDesign design, int dpi, bool publish)
    {
        using var bitmap = LabelRenderer.Render(design, design.Defaults(sample: true), dpi);
        using var dialog = Dialog($"示例预览 · {design.Name} · {dpi} DPI", new Size(710, 500),
            publish ? "确认发布" : "确定", out _);
        var picture = new PictureBox
        {
            Dock = DockStyle.Fill, BackColor = UiTheme.PageBack, Image = bitmap, SizeMode = PictureBoxSizeMode.Zoom
        };
        dialog.Controls.Add(new Label
        {
            Dock = DockStyle.Top, Height = 38,
            Text = publish ? "发布后将启用新版本，替换打印端当前使用的版本。请确认示例内容和布局。" : "已通过示例数据校验。实际打印时会按录入内容和打印机分辨率重新校验。"
        });
        dialog.Controls.Add(picture);
        picture.BringToFront();
        return dialog.ShowDialog(owner) == DialogResult.OK;
    }
}
