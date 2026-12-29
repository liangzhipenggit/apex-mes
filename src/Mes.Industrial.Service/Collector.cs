using System.Collections.Concurrent;
using Mes.Devices;
using Mes.Models;

namespace Mes.Collector;

public sealed class RequestRejected(string message) : Exception(message);

public sealed class Collector(DeviceBus bus, LocalQueue queue, IIndustrialStore store,
    ILogger<Collector> log) : BackgroundService
{
    private readonly ConcurrentDictionary<string, DeviceState> _states = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _ports = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> _tested = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _changes = new(1);
    private volatile bool _ready;
    private volatile string _uploadError = "", _cacheError = "";
    private SemaphoreSlim Port(DeviceConfig d) => _ports.GetOrAdd(d.Port, _ => new(1));

    private Task ReleaseIdlePortAsync(string name) =>
        _states.Values.Any(s => s.Config.Enabled && s.Config.Port.Equals(name, StringComparison.OrdinalIgnoreCase))
            ? Task.CompletedTask : bus.ClosePortAsync(name);

    public IndustrialStatus Status(bool collect)
    {
        var (count, warning) = queue.Status();
        var devices = _states.Values.Where(x => collect || x.Config.Driver == Industrial.Plc)
            .OrderBy(x => x.Config.Code).ToList();
        return new(devices, count, (!_ready ? "尚未同步 SQL 配置，禁止操作。" : "") + _uploadError + _cacheError + warning);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        Apply(queue.Load());
        await Task.WhenAll(SyncAsync(stoppingToken), PollAsync(stoppingToken));
    }

    private void Apply(List<DeviceConfig> devices)
    {
        var checkedDevices = new List<DeviceConfig>();
        foreach (var d in devices)
        {
            bus.Validate(d, checkedDevices);
            checkedDevices.Add(d);
        }
        _states.Clear();
        foreach (var d in devices)
            _states[d.Code] = new(d, [], null, d.Enabled ? "等待采集" : "已停用");
    }

    private async Task SyncAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (!_ready)
                {
                    var configs = await store.LoadAsync();
                    Apply(configs);
                    queue.Save(configs);
                    _ready = true;
                }
                var sent = await queue.FlushAsync(store.UploadAsync);
                _uploadError = "";
                await Task.Delay(sent == 500 ? 10 : 1000, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                if (_uploadError == "") log.LogError(ex, "同步失败，继续本机采集");
                _uploadError = "SQL 同步失败，正在重试。";
                await Task.Delay(TimeSpan.FromSeconds(10), ct);
            }
        }
    }

    private async Task PollAsync(CancellationToken ct)
    {
        var polling = new Dictionary<string, (long Version, DateTime Next, Task Work)>();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                foreach (var state in _states.Values.Where(s => s.Config.Enabled))
                {
                    var d = state.Config;
                    if (polling.TryGetValue(d.Code, out var last) &&
                        (!last.Work.IsCompleted || last.Version == d.Version && last.Next > DateTime.UtcNow)) continue;
                    polling[d.Code] = (d.Version, DateTime.UtcNow.AddSeconds(d.IntervalSeconds),
                        Task.Run(() => PollDeviceAsync(d, ct), ct));
                }
                await Task.Delay(200, ct);
            }
        }
        finally
        {
            await Task.WhenAll(polling.Values.Select(x => x.Work));
        }
    }

    private async Task PollDeviceAsync(DeviceConfig d, CancellationToken ct)
    {
        var port = Port(d);
        await port.WaitAsync(ct);
        try
        {
            if (!_states.TryGetValue(d.Code, out var current) || current.Config != d) return;
            var state = await ReadAsync(current, ct);
            if (!_states.TryUpdate(d.Code, state, current)) return;
            queue.Enqueue(state.Samples);
            var (_, warning) = queue.Status();
            if (warning.Length > 0 && warning != _lastWarning)
                log.LogWarning("{Warning}", warning);
            _lastWarning = warning;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _cacheError = "本机缓存写入失败，存在数据缺口。";
            log.LogError(ex, "设备 {Code} 采样未缓存", d.Code);
        }
        finally { port.Release(); }
    }

    private string _lastWarning = "";
    private async Task<DeviceState> ReadAsync(DeviceState state, CancellationToken ct)
    {
        var d = state.Config;
        try
        {
            var values = await bus.ReadAsync(d, ct);
            if (d.Driver == Industrial.Hz)
            {
                var index = values.FindIndex(s => s.PointCode == "Humidity" && s.Value is < 0 or > 100);
                if (index >= 0) values[index] = values[index] with { Quality = "OutOfRange", Value = null };
            }
            if (values.Count == d.Points.Count && values.All(v => v.Quality == "Good" && v.Value.HasValue))
                return new(d, values, DateTime.UtcNow, "正常");
            return new(d, values, state.LastGoodUtc, "测点数据无效");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            if (state.Message != ex.Message) log.LogWarning(ex, "设备 {Code} 读取失败", d.Code);
            var samples = d.Points.Select(p => new DeviceSample
            {
                DeviceCode = d.Code, PointCode = p.Code, Unit = p.Unit, Quality = "ReadError"
            }).ToList();
            return new(d, samples, state.LastGoodUtc, ex.Message);
        }
    }

    private DeviceState Current(string code, long version)
    {
        if (!_states.TryGetValue(code, out var state) || state.Config.Version != version)
            throw new RequestRejected("设备已变更，请刷新后重新确认。");
        return state;
    }

    private async Task<T> ChangeAsync<T>(Func<Task<T>> action)
    {
        if (!_ready) throw new RequestRejected("尚未从 SQL Server 同步配置。");
        if (!await _changes.WaitAsync(0)) throw new RequestRejected("其他操作正在执行，请刷新。");
        try { return await action(); }
        finally { _changes.Release(); }
    }

    private async Task PersistAsync(DeviceConfig d, string actor, DeviceCommand? command = null)
    {
        await store.SaveAsync(d, actor, command);
        var old = _states.GetValueOrDefault(d.Code);
        _states[d.Code] = command != null && old != null ? old with { Config = d } :
            new(d, [], null, d.Enabled ? "等待采集" : "已停用");
        _tested.Remove(d.Code);
        queue.Save(_states.Values.Select(x => x.Config));
    }

    public Task SaveAsync(DeviceConfig d, string actor) => ChangeAsync(async () =>
    {
        if (d.Enabled) throw new RequestRejected("请先停用设备。");
        if (_states.ContainsKey(d.Code))
        {
            var old = Current(d.Code, d.Version).Config;
            if (old.Enabled || old.Driver != d.Driver || old.Code != d.Code)
                throw new RequestRejected("启用时不可编辑，设备编号和驱动不可更改。");
        }
        else if (d.Version != 0) throw new RequestRejected("新增设备版本必须为 0。");
        try { bus.Validate(d, _states.Values.Select(s => s.Config).Where(c => c.Code != d.Code)); }
        catch (Exception ex) { throw new RequestRejected(ex.Message); }
        await PersistAsync(d with { Version = d.Version + 1 }, actor);
        return true;
    });

    public Task<DeviceState> ProbeAsync(DeviceAction request, CancellationToken ct) => ChangeAsync(async () =>
    {
        var state = Current(request.Code, request.Version);
        if (state.Config.Enabled) throw new RequestRejected("请先停用设备，再试读。");
        var port = Port(state.Config);
        await port.WaitAsync(ct);
        try
        {
            _tested.Remove(request.Code);
            var result = await ReadAsync(state with { LastGoodUtc = null }, ct);
            await ReleaseIdlePortAsync(state.Config.Port);
            _states[request.Code] = result;
            if (result.LastGoodUtc.HasValue) _tested[request.Code] = request.Version;
            return result;
        }
        finally { port.Release(); }
    });

    public Task RunAsync(RunRequest request, string actor, CancellationToken ct) => ChangeAsync(async () =>
    {
        var d = Current(request.Code, request.Version).Config;
        if (request.Enabled && _tested.GetValueOrDefault(d.Code) != d.Version)
            throw new RequestRejected("请先成功试读当前版本。");
        var port = Port(d);
        await port.WaitAsync(ct);
        try
        {
            await PersistAsync(d with { Version = d.Version + 1, Enabled = request.Enabled }, actor);
            if (!request.Enabled) await ReleaseIdlePortAsync(d.Port);
        }
        finally { port.Release(); }
        return true;
    });

    public Task<PlcResult> WriteAsync(PlcRequest request, string actor, string approver, CancellationToken ct)
        => ChangeAsync(async () =>
    {
        var d = Current(request.Code, request.Version).Config;
        if (request.Id == Guid.Empty || !d.Enabled || d.Driver != Industrial.Plc)
            throw new RequestRejected("指令无效或不是已启用的 PLC。");
        try { bus.ValidateWrite(d, request.Point, request.Value); }
        catch (Exception ex) { throw new RequestRejected(ex.Message); }
        var port = Port(d);
        if (!await port.WaitAsync(TimeSpan.FromSeconds(2), ct))
            throw new RequestRejected("总线繁忙，未发送写入。");
        try
        {
            var command = new DeviceCommand
            {
                Id = request.Id, DeviceCode = d.Code, Version = d.Version, PointCode = request.Point,
                Target = request.Value, OperatorName = actor, AuthorizerName = approver
            };
            await PersistAsync(d with { Version = d.Version + 1 }, actor, command);
            try
            {
                ct.ThrowIfCancellationRequested();
                command.Actual = await bus.WriteAsync(d, request.Point, request.Value, ct);
                command.Result = "回读一致";
            }
            catch (ReadbackMismatch mismatch)
            {
                command.Actual = mismatch.Actual;
                command.Result = "回读不一致，请现场核实";
            }
            catch (Exception ex)
            {
                log.LogError(ex, "PLC 指令 {Id} 结果未知，不重试", request.Id);
                command.Result = "结果未知，请现场核实，勿重复下发";
            }
            try { await store.CompleteAsync(command); }
            catch (Exception ex)
            {
                log.LogError(ex, "PLC 指令 {Id} 审计更新失败，结果 {Result} 回读 {Actual}",
                    request.Id, command.Result, command.Actual);
                command.Result += "（审计更新失败）";
            }
            return new PlcResult(command.Result, command.Actual);
        }
        finally { port.Release(); }
    });
}
