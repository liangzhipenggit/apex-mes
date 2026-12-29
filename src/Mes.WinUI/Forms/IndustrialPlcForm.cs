using Mes.BLL;
using Mes.Common;
using Mes.Models;
using Iot = Mes.Models.Industrial;

namespace Mes.WinUI;

public sealed class IndustrialPlcForm : IndustrialPage
{
    private readonly AntdUI.Input _value = new() { PlaceholderText = "目标值", Width = 175 };
    private readonly AntdUI.Button _write = PageToolbar.ActionButton("写入 PLC", Iot.Write,
        AntdUI.TTypeMini.Warn, 138, MenuIcons.Action.Warn);
    private readonly Label _target = Line();
    private readonly Label _result = Line();
    private (string? Device, long? Version, string? Point) _selection;

    public IndustrialPlcForm() : base("PLC 控制", Iot.Control)
    {
        _value.Visible = AppSession.HasPermission(Iot.Write);
        Toolbar.AddActions(_value, _write);
        _write.Click += async (_, _) => await ExecuteAsync(Iot.Write, WriteAsync);
        var footer = new Panel { Height = 74, BackColor = UiTheme.CardBack, Padding = new Padding(12, 2, 12, 2) };
        _result.Text = "每次写入都需要确认和二次授权。超时请先核实现场状态，切勿重复发送。";
        _result.ForeColor = UiTheme.MutedText;
        footer.Controls.AddRange(_result, _target);
        SetFooter(footer);
    }

    private static bool CanWrite(DeviceConfig? config, DevicePoint? point) =>
        AppSession.HasPermission(Iot.Control) && AppSession.HasPermission(Iot.Write) &&
        config is { Driver: Iot.Plc, Enabled: true } && point is { Writable: true };

    protected override void UpdateActions(bool ready)
    {
        var config = SelectedDevice?.Config;
        var point = SelectedPoint;
        var target = (config?.Code, config?.Version, point?.Code);
        if (_selection != target)
        {
            _selection = target;
            _value.Text = "";
        }
        _value.Enabled = _write.Enabled = ready && CanWrite(config, point);
        _target.Text = config == null || point == null ? "请选择 PLC 设备和点位。" :
            $"{config.Code} / {point.Code}　{point.Type}　地址 {point.Address}　" +
            (!config.Enabled ? "设备已停用" : !point.Writable ? "只读" : !AppSession.HasPermission(Iot.Write)
                ? "无写入权限" : point.Type == "Coil" ? "可写：0 或 1"
                : $"可写范围：{point.Min?.ToString() ?? "未设置"} 至 {point.Max?.ToString() ?? "未设置"} {point.Unit}");
    }

    private async Task<bool> WriteAsync()
    {
        var config = SelectedDevice?.Config;
        var point = SelectedPoint;
        if (config == null || point == null || !CanWrite(config, point)) return false;
        if (!TryNumber(_value.Text, out var value) || !ValidTarget(point, value))
        {
            UiNotify.Warn(Host, "目标值须符合上下限、类型和倍率。Coil 只能写入 0 或 1。");
            return false;
        }

        var target = $"{config.Code} / {point.Code}（{point.Type}，地址 {point.Address}）";
        var content = $"设备：{config.Code}　{config.Port} / 站号 {config.Station}\n" +
            $"点位：{point.Code}　类型：{point.Type}　地址：{point.Address}\n" +
            $"目标值：{value} {point.Unit}\n\n确认向此点位写入以上数值吗？";
        if (!UiNotify.Confirm(Host, content, AppHost.DemoMode ? "演示模式 · 确认写入" : "确认写入 PLC")) return false;
        using var approval = new ElevationForm("PLC 写入");
        if (approval.ShowDialog(Host) != DialogResult.OK || !CanWrite(config, point)) return false;

        var request = new PlcRequest(Guid.NewGuid(), config.Code, config.Version, point.Code, value,
            new Credentials(approval.Account, approval.Password));
        _value.Text = "";
        _result.Text = $"正在写入 {target}，目标值 {value}，等待设备读回…";
        _result.ForeColor = UiTheme.Primary;
        PlcResult result;
        try
        {
            result = await AppHost.IndustrialClient.WriteAsync(request);
        }
        catch (Exception ex) when (ex is IndustrialRejection or UnauthorizedAccessException)
        {
            if (!IsDisposed)
            {
                _result.ForeColor = Color.DarkRed;
                _result.Text = $"未下发：{ex.Message}　{target}";
                UiNotify.Warn(Host, _result.Text);
            }
            return true;
        }
        catch (Exception ex)
        {
            // 请求可能已经到达设备。仅刷新状态，不重新发送指令。
            if (!IsDisposed) ShowUnknown(ex.Message, target, value);
            return true;
        }
        if (IsDisposed) return false;
        if (result.Result.Contains("超时") || result.Result.Contains("未知"))
            ShowUnknown(result.Result, target, value);
        else
        {
            _result.Text = $"{result.Result}　读回：{result.Actual?.ToString() ?? "—"}　目标：{value}　{target}";
            _result.ForeColor = result.Actual != value ? Color.DarkRed : UiTheme.TextPrimary;
        }
        return true;
    }

    private static bool ValidTarget(DevicePoint point, decimal value)
    {
        if (value < point.Min || value > point.Max) return false;
        if (point.Type == "Coil") return value is 0 or 1;
        if (point.Scale <= 0 || value % point.Scale != 0) return false;
        try
        {
            var raw = value / point.Scale;
            return point.Type switch
            {
                "Int16" => raw is >= short.MinValue and <= short.MaxValue,
                "UInt16" => raw is >= 0 and <= ushort.MaxValue,
                _ => false
            };
        }
        catch (OverflowException) { return false; }
    }

    private void ShowUnknown(string reason, string target, decimal value)
    {
        _result.ForeColor = Color.DarkRed;
        _result.Text = $"写入结果未知，未重试。请核实现场状态。　{target}　目标值 {value}";
        UiNotify.Alert(Host, $"{_result.Text}\n{reason}", "PLC 写入结果未知", AntdUI.TType.Warn);
    }
}
