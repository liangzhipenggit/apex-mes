using Mes.BLL;
using Mes.Common;
using Mes.Models;
using Iot = Mes.Models.Industrial;

namespace Mes.WinUI;

public sealed class IndustrialCollectForm : IndustrialPage
{
    private readonly AntdUI.Button _add = PageToolbar.ActionButton("新增", Iot.Configure,
        AntdUI.TTypeMini.Primary, iconSvg: MenuIcons.Action.Add);
    private readonly AntdUI.Button _edit = PageToolbar.ActionButton("编辑", Iot.Configure,
        AntdUI.TTypeMini.Default, iconSvg: MenuIcons.Action.Edit);
    private readonly AntdUI.Button _probe = PageToolbar.ActionButton("试读", Iot.Configure,
        AntdUI.TTypeMini.Default, iconSvg: MenuIcons.Action.Search);
    private readonly AntdUI.Button _run = PageToolbar.ActionButton("启用", Iot.StartStop, AntdUI.TTypeMini.Primary);
    private readonly Label _hint = Line();

    public IndustrialCollectForm() : base("设备采集", Iot.Collect)
    {
        Toolbar.AddActions(_add, _edit, _probe, _run);
        _add.Click += async (_, _) => await EditAsync(null);
        _edit.Click += async (_, _) =>
        {
            if (SelectedDevice?.Config is { Enabled: false } config) await EditAsync(config);
        };
        _probe.Click += async (_, _) => await ExecuteAsync(Iot.Configure, ProbeAsync);
        _run.Click += async (_, _) => await ExecuteAsync(Iot.StartStop, ToggleAsync);
        _hint.BackColor = UiTheme.CardBack;
        _hint.Padding = new Padding(UiTheme.SpaceMd, 0, 0, 0);
        SetFooter(_hint);
    }

    private static bool NeedsProbe(DeviceState device) => device.LastGoodUtc == null;

    protected override void UpdateActions(bool ready)
    {
        var device = SelectedDevice;
        var configure = ready && AppSession.HasPermission(Iot.Configure);
        _add.Enabled = configure;
        _edit.Enabled = _probe.Enabled = configure && device is { Config.Enabled: false };
        _run.Enabled = ready && AppSession.HasPermission(Iot.StartStop) && device != null &&
            (device.Config.Enabled || !NeedsProbe(device));
        _run.Text = device?.Config.Enabled == true ? "停用" : "启用";
        _hint.Text = device switch
        {
            null => "新增设备后，请先试读，确认通讯正常再启用。",
            { Config.Enabled: true } => "设备采集中。编辑配置或试读前，请先停用。",
            _ when NeedsProbe(device) => "请先试读。试读成功后才能启用采集。",
            _ => "设备已停用，可启用采集。修改配置后需要重新试读。"
        };
    }

    private Task EditAsync(DeviceConfig? config) => ExecuteAsync(Iot.Configure, () =>
    {
        using var dialog = new IndustrialDeviceDialog(config);
        if (dialog.ShowDialog(Host) != DialogResult.OK) return Task.FromResult(false);
        SelectAfterRefresh = dialog.SavedCode;
        UiNotify.Success(Host, "配置已保存，请试读成功后再启用。");
        return Task.FromResult(true);
    });

    private async Task<bool> ProbeAsync()
    {
        if (SelectedDevice?.Config is not { Enabled: false } config) return false;
        var state = await AppHost.IndustrialClient.ProbeAsync(new DeviceAction(config.Code, config.Version));
        if (IsDisposed) return false;
        var preview = string.Join("，", state.Samples.Select(s => $"{s.PointCode}：{s.Value?.ToString() ?? "—"}{s.Unit}"));
        UiNotify.Alert(Host, $"{state.Message}\n{preview}", $"{config.Code} · 试读结果");
        return true;
    }

    private async Task<bool> ToggleAsync()
    {
        var device = SelectedDevice;
        if (device == null || (!device.Config.Enabled && NeedsProbe(device))) return false;
        var config = device.Config;
        var action = config.Enabled ? "停用" : "启用";
        if (!UiNotify.Confirm(Host, $"确定{action}设备 {config.Code} 的数据采集吗？", "采集控制")) return false;
        await AppHost.IndustrialClient.RunAsync(new RunRequest(config.Code, config.Version, !config.Enabled));
        if (!IsDisposed) UiNotify.Success(Host, $"设备 {config.Code} 已{action}。");
        return true;
    }
}
