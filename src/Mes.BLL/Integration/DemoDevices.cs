using Mes.Common;
using Mes.Devices;
using Mes.Models;

namespace Mes.BLL;

/// <summary>仅在演示模式下创建。复用配置校验，不打开端口。</summary>
internal sealed class DemoDevices
{
    private readonly Dictionary<string, DeviceState> _devices = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<DeviceSample> _samples = [];
    private readonly DeviceBus _validator = new();
    private readonly object _gate = new();
    public IReadOnlyList<DeviceSample> Samples { get { lock (_gate) return _samples.ToArray(); } }

    public DemoDevices()
    {
        var hz = new DeviceConfig { Code = "HZ-DEMO", Enabled = true, Version = 1 };
        var plc = new DeviceConfig
        {
            Code = "PLC-DEMO", Driver = Industrial.Plc, Station = 2, Enabled = true, Version = 1,
            Points = [new() { Code = "Setpoint", Writable = true, Min = 0, Max = 100 }]
        };
        var now = DateTime.UtcNow;
        for (int i = 60; i >= 0; i--) Sample(hz, now.AddSeconds(-10 * i));
        Sample(plc, now);
    }

    private DeviceState Sample(DeviceConfig d, DateTime time, string? point = null, decimal? target = null)
    {
        var previous = _devices.GetValueOrDefault(d.Code);
        var samples = d.Points.Select(p => new DeviceSample
        {
            DeviceCode = d.Code, PointCode = p.Code, Unit = p.Unit, SampleUtc = time,
            Value = d.Driver == Industrial.Hz
                ? (p.Code == "Temperature" ? 22 : 52) + time.Second / 10m
                : p.Code == point ? target : previous?.Samples.FirstOrDefault(x => x.PointCode == p.Code)?.Value ?? 0
        }).ToList();
        if (d.Enabled)
        {
            _samples.AddRange(samples);
            if (_samples.Count > 10000) _samples.RemoveRange(0, _samples.Count - 10000);
        }
        return _devices[d.Code] = new(d, samples, time, "模拟正常");
    }

    public IndustrialStatus Status()
    {
        lock (_gate)
        {
            var now = DateTime.UtcNow;
            foreach (var state in _devices.Values.ToArray())
                if (state.Config.Enabled && (state.LastGoodUtc == null || state.LastGoodUtc.Value.AddSeconds(state.Config.IntervalSeconds) <= now))
                    Sample(state.Config, now);
            return new([.. _devices.Values], 0, "模拟数据，未连接现场设备。");
        }
    }

    private DeviceState Current(string code, long version) =>
        _devices.TryGetValue(code, out var state) && state.Config.Version == version
            ? state : throw new InvalidOperationException("设备已变更，请刷新。");

    public void Save(DeviceConfig config)
    {
        lock (_gate)
        {
            if (config.Enabled || _devices.ContainsKey(config.Code) &&
                (Current(config.Code, config.Version).Config.Enabled || _devices[config.Code].Config.Driver != config.Driver))
                throw new InvalidOperationException("请停用设备后修改，驱动不可更改。");
            _validator.Validate(config, _devices.Values.Select(s => s.Config).Where(d => d.Code != config.Code));
            _devices[config.Code] = new(config with { Version = config.Version + 1 }, [], null, "已停用");
        }
    }

    public DeviceState Probe(DeviceAction request)
    {
        lock (_gate) return Sample(Current(request.Code, request.Version).Config, DateTime.UtcNow);
    }

    public void Run(RunRequest request)
    {
        lock (_gate)
        {
            var state = Current(request.Code, request.Version);
            if (request.Enabled && state.LastGoodUtc == null) throw new InvalidOperationException("请先试读。");
            var d = state.Config with { Version = request.Version + 1, Enabled = request.Enabled };
            _devices[d.Code] = new(d, [], null, d.Enabled ? "等待采集" : "已停用");
        }
    }

    public async Task<PlcResult> WriteAsync(PlcRequest request)
    {
        var approved = await AppHost.Auth.VerifyElevationAsync(request.Approver.Account, request.Approver.Password, Industrial.Elevate);
        if (!approved.Success || !AppSession.HasPermission(Industrial.Write)) throw new UnauthorizedAccessException("未通过授权。");
        lock (_gate)
        {
            var d = Current(request.Code, request.Version).Config;
            _validator.ValidateWrite(d, request.Point, request.Value);
            Sample(d with { Version = d.Version + 1 }, DateTime.UtcNow, request.Point, request.Value);
            return new("模拟回读一致", request.Value);
        }
    }
}
