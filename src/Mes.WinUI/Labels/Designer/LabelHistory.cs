using Mes.Models;

namespace Mes.WinUI;

// 属性面板和拖拽只改工作副本。字段列表、图片只整份替换，历史记录无需重复存储图片。
internal sealed class LabelHistory
{
    private sealed record State(LabelDesign Design, int Selection);
    private readonly List<State> _states = [];
    private int _index;
    private State? _saved;

    internal LabelDesign Design { get; private set; } = new();
    internal bool Dirty => _states.Count > 0 && _states[_index] != _saved;
    internal bool CanUndo => _index > 0;
    internal bool CanRedo => _index + 1 < _states.Count;

    internal void Reset(LabelDesign design)
    {
        Design = design;
        _states.Clear();
        _index = -1;
        Record(null);
        MarkSaved();
    }

    internal void MarkSaved() => _saved = _states[_index];

    internal LabelDesign SavedCopy() => Copy(_saved!.Design);

    internal void Record(LabelElement? selected, bool merge = false)
    {
        if (merge && Dirty && !CanRedo && CanUndo) _index--;
        _states.RemoveRange(_index + 1, _states.Count - _index - 1);
        _states.Add(new State(Copy(Design), selected == null ? -1 : Design.Elements.IndexOf(selected)));
        if (_states.Count > 60) _states.RemoveAt(0);
        _index = _states.Count - 1;
    }

    internal LabelElement? Move(int direction)
    {
        _index = Math.Clamp(_index + direction, 0, _states.Count - 1);
        var state = _states[_index];
        Design = Copy(state.Design);
        return Design.Elements.ElementAtOrDefault(state.Selection);
    }

    internal static LabelDesign Copy(LabelDesign design) => new()
    {
        Name = design.Name, Width = design.Width, Height = design.Height,
        Fields = design.Fields, Elements = design.Elements.Select(Copy).ToList()
    };

    internal static LabelElement Copy(LabelElement item) => new()
    {
        Kind = item.Kind, X = item.X, Y = item.Y, Width = item.Width, Height = item.Height,
        Text = item.Text, FontName = item.FontName, FontSize = item.FontSize, Bold = item.Bold,
        Stroke = item.Stroke, ImageBytes = item.ImageBytes
    };
}
