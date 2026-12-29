using Mes.BLL;
using Mes.Common;
using Mes.Models;

namespace Mes.WinUI;

public sealed partial class LabelDesignerForm : SecureForm, ITabCloseGuard
{
    private readonly LabelHistory _history = new();
    private LabelDesign Document => _history.Design;
    private LabelTemplate? _template;
    private LabelElement? _selected;
    private Form Host => TopLevelControl as Form ?? this;
    private bool _binding, _busy, _typing;
    private int _dpi = 203;

    public LabelDesignerForm()
    {
        Text = "标签模板设计";
        ClientSize = new Size(1120, 650);
        BuildLayout();
        Open(null, LabelDesign.Example());
    }

    protected override async void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        if (!AppSession.HasPermission(LabelPermissions.Design))
        {
            Enabled = false;
            UiNotify.Warn(Host, "当前账号没有标签设计权限。");
            return;
        }
        if (TopLevel) FormClosing += (_, args) => args.Cancel |= !CanCloseTab();
        _publish.Available = _disable.Available = AppSession.HasPermission(LabelPermissions.Publish);
        await ReloadAsync();
    }

    public bool CanCloseTab() => !_busy && !_canvas.Dragging && CanDiscard();

    private bool CanDiscard()
    {
        // 关闭页签或点击工具栏时，属性表的单元格可能还未失焦提交。
        if (_properties.ContainsFocus && !_canvas.Focus()) return false;
        return !_history.Dirty ||
            UiNotify.Confirm(Host, $"「{Document.Name}」尚未保存，确定放弃修改吗？", "未保存的标签");
    }

    private void UpdateActions()
    {
        bool dirty = _history.Dirty;
        _undo.Enabled = _history.CanUndo;
        _redo.Enabled = _history.CanRedo;
        _copy.Enabled = _delete.Enabled = _align.Enabled = _selected != null;
        _disable.Enabled = _template is { Enabled: true, Version: > 0 };
        _discard.Enabled = dirty;
        _summary.Text = $"{Document.Name}\r\n{Document.Width:0.##} × {Document.Height:0.##} mm · {Document.Fields.Count} 个字段";
        _status.ForeColor = dirty ? Color.DarkOrange : UiTheme.TextPrimary;
        _status.Text = _busy ? "正在处理，请稍候…" :
            dirty ? "● 未保存　Ctrl+S 保存草稿" :
            _template == null ? "新模板 · 尚未入库" :
            $"草稿已保存 · 修订 {_template.Revision}　{(_template.Version == 0 ? "未发布" : $"发布版 v{_template.Version} · {(_template.Enabled ? "启用" : "停用")}")}";
    }

    private async Task RunAsync(Func<Task> action)
    {
        if (_busy || _canvas.Dragging || !AppSession.HasPermission(LabelPermissions.Design)) return;
        _busy = true;
        try
        {
            _canvas.Focus();
            UpdateActions();
            Enabled = false;
            await action();
        }
        catch (Exception ex)
        {
            if (!IsDisposed) UiNotify.Error(Host, ex.Message);
        }
        finally
        {
            _busy = false;
            if (!IsDisposed) { Enabled = true; UpdateActions(); }
        }
    }

    private Task ReloadAsync() => RunAsync(async () =>
    {
        if (!CanDiscard()) return;
        var list = await AppHost.Labels.ListAsync();
        if (IsDisposed) return;
        var next = list.FirstOrDefault(t => t.Id == _template?.Id) ?? list.FirstOrDefault();
        var design = next?.Load() ?? LabelDesign.Example();
        _binding = true;
        _templates.Items.Clear();
        foreach (var item in list) _templates.Items.Add(item);
        Open(next, design);
    });

    private void Open(LabelTemplate? template, LabelDesign design)
    {
        _history.Reset(design);
        SelectTemplate(template);
        Inspect(null, fit: true);
    }

    private void SelectTemplate(LabelTemplate? template)
    {
        _binding = true;
        try
        {
            _template = template;
            if (template != null && !_templates.Items.Contains(template))
            {
                var old = _templates.Items.Cast<LabelTemplate>().FirstOrDefault(t => t.Id == template.Id);
                if (old != null) _templates.Items.Remove(old);
                _templates.Items.Add(template);
            }
            _templates.SelectedItem = template;
        }
        finally { _binding = false; }
    }

    private void SwitchTemplate()
    {
        if (_binding || _templates.SelectedItem is not LabelTemplate next || next == _template) return;
        try
        {
            if (CanDiscard()) Open(next, next.Load());
        }
        catch (Exception ex) { UiNotify.Error(Host, ex.Message); }
        if (next != _template) SelectTemplate(_template);
    }

    private Task SaveAsync(bool publish = false, bool copy = false) => RunAsync(async () =>
    {
        if (publish && !AppSession.HasPermission(LabelPermissions.Publish)) return;
        var design = LabelHistory.Copy(Document);
        if (copy)
        {
            design.Name += " - 副本";
            if (!LabelEditorDialogs.Settings(Host, design, "另存为新草稿")) return;
        }
        if (publish && !LabelEditorDialogs.Preview(Host, design, _dpi, true)) return;
        var source = copy ? null : _template;
        var saved = await AppHost.Labels.SaveAsync(source?.Id ?? 0, source?.Revision ?? 0, design, publish);
        if (IsDisposed) return;
        if (copy) Open(saved, design);
        else { _history.MarkSaved(); SelectTemplate(saved); }
        UiNotify.Success(Host, publish ? $"已发布并启用 v{saved.Version}" : "草稿已保存，未改变发布版。");
    });

    private Task DisableAsync() => RunAsync(async () =>
    {
        if (!AppSession.HasPermission(LabelPermissions.Publish) || _template is not { Enabled: true } item) return;
        if (!UiNotify.Confirm(Host, $"停用「{item.Name}」v{item.Version} 后，打印端将不可选。草稿仍可编辑。", "停用发布版")) return;
        var saved = await AppHost.Labels.DisableAsync(item.Id, item.Revision);
        if (!IsDisposed) SelectTemplate(saved);
    });

    private void Commit(LabelElement? element)
    {
        _history.Record(element);
        Inspect(element);
    }

    private void New(bool example)
    {
        if (!CanDiscard()) return;
        var design = example ? LabelDesign.Example() : new LabelDesign { Name = "新建标签" };
        Open(null, design);
    }

    private void Add(LabelKind kind, PointF position)
    {
        var item = new LabelElement { Kind = kind };
        switch (kind)
        {
            case LabelKind.Image:
                item.ImageBytes = LabelEditorDialogs.ImageBytes(Host);
                if (item.ImageBytes == null) return;
                item.Height = 20;
                break;
            case LabelKind.Rectangle: item.Width = 36; item.Height = 18; break;
            case LabelKind.Line: item.Width = 36; item.Height = 0.5f; break;
            case LabelKind.Text: item.Text = "标签文本"; item.Width = 32; break;
            case LabelKind.Code128:
            case LabelKind.Qr:
                var field = Document.Fields.FirstOrDefault(f => f.Key == "Barcode" || f.Scan);
                item.Text = field == null ? "12345678" : "{" + field.Key + "}";
                item.Width = kind == LabelKind.Qr ? 20 : 50;
                item.Height = kind == LabelKind.Qr ? 20 : 12;
                break;
        }
        item.Width = Math.Min(item.Width, Document.Width);
        item.Height = Math.Min(item.Height, Document.Height);
        Place(item, position.X, position.Y);
    }

    private void Place(LabelElement item, float x, float y)
    {
        item.X = Math.Clamp(x, 0, Math.Max(0, Document.Width - item.Width));
        item.Y = Math.Clamp(y, 0, Math.Max(0, Document.Height - item.Height));
        Document.Elements.Add(item);
        Commit(item);
        _canvas.Focus();
    }

    private void Duplicate()
    {
        if (_selected is { } item) Place(LabelHistory.Copy(item), item.X + 2, item.Y + 2);
    }

    private void DeleteSelection()
    {
        if (_selected != null && Document.Elements.Remove(_selected)) Commit(null);
    }

    private void Align(bool horizontal, float fraction)
    {
        if (_selected is not { } item) return;
        if (horizontal) item.X = (Document.Width - item.Width) * fraction;
        else item.Y = (Document.Height - item.Height) * fraction;
        Commit(item);
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (!_busy && !_canvas.Dragging && Enabled)
        {
            if (keyData == (Keys.Control | Keys.S)) { _ = SaveAsync(); return true; }
            if (_canvas.Focused)
            {
                switch (keyData)
                {
                    case Keys.Delete: DeleteSelection(); return true;
                    case Keys.Control | Keys.D: Duplicate(); return true;
                    case Keys.Control | Keys.Z: Inspect(_history.Move(-1)); return true;
                    case Keys.Control | Keys.Y: Inspect(_history.Move(1)); return true;
                }
            }
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }
}
