using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Mes.Models;

namespace Mes.Devices;

public sealed class ReadbackMismatch(decimal target, decimal actual)
    : IOException($"写入后回读不一致：目标 {target}，实际 {actual}。")
{
    public decimal Actual { get; } = actual;
}

/// <summary>采集服务应共享一个总线实例，轮询、试读和控制都从此入口进入端口队列。</summary>
public sealed class DeviceBus : IDisposable
{
    private sealed record Driver(IDeviceReader Reader, IDeviceWriter? Writer);

    private readonly ConcurrentDictionary<string, Driver> _drivers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PortQueue> _ports = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<DeviceConfig, IRtuPort> _open;
    private readonly Lock _gate = new();
    private bool _disposed;

    public DeviceBus() : this(config => new SerialRtuPort(config)) { }

    internal DeviceBus(Func<DeviceConfig, IRtuPort> open)
    {
        _open = open;
        Register(Industrial.Hz, new Hz8706());
        var plc = new ModbusPlc();
        Register(Industrial.Plc, plc, plc);
    }

    public void Register(string driver, IDeviceReader reader, IDeviceWriter? writer = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(driver);
        ArgumentNullException.ThrowIfNull(reader);
        if (!_drivers.TryAdd(driver, new Driver(reader, writer)))
            throw new ArgumentException($"驱动 {driver} 已注册。");
    }

    public void Validate(DeviceConfig config, IEnumerable<DeviceConfig> others)
    {
        CheckConfig(config);
        foreach (var other in others)
        {
            if (string.Equals(other.Code, config.Code, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"设备编码 {config.Code} 重复。");
            if (!string.Equals(other.Port, config.Port, StringComparison.OrdinalIgnoreCase))
                continue;
            if (other.Station == config.Station)
                throw new ArgumentException($"{config.Port} 站号 {config.Station} 已被 {other.Code} 占用。");
            if (other.Baud != config.Baud || other.Parity != config.Parity || other.StopBits != config.StopBits)
                throw new ArgumentException($"共用 {config.Port} 的设备必须使用相同的波特率、校验位和停止位。");
        }
    }

    private Driver CheckConfig(DeviceConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        CheckCode(config.Code);
        if (string.IsNullOrEmpty(config.Driver) || !_drivers.TryGetValue(config.Driver, out var driver))
            throw new ArgumentException("未注册的设备驱动。");
        if (!Regex.IsMatch(config.Port ?? "", @"\A[Cc][Oo][Mm][1-9][0-9]{0,3}\z"))
            throw new ArgumentException("串口名必须为 COM1 至 COM9999。");
        if (config.Baud is < 1200 or > 115200 || config.Parity is not ("None" or "Even" or "Odd" or "Mark" or "Space") ||
            config.StopBits is not (1 or 2))
            throw new ArgumentException("波特率应为 1200–115200，校验位 None/Even/Odd/Mark/Space，停止位 1 或 2。");
        if (config.Station is < 1 or > 247)
            throw new ArgumentException("站号必须在 1–247 之间。");
        if (config.IntervalSeconds is < 1 or > 86400)
            throw new ArgumentException("采集周期必须在 1–86400 秒之间。");
        if (config.Points is not { Count: > 0 })
            throw new ArgumentException("设备至少需要一个点位。");
        var codes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var point in config.Points)
        {
            ArgumentNullException.ThrowIfNull(point);
            CheckCode(point.Code);
            if (!codes.Add(point.Code))
                throw new ArgumentException($"点位编码 {point.Code} 重复。");
            if (point.Address is < 0 or > ushort.MaxValue || point.Unit is null or { Length: > 32 })
                throw new ArgumentException($"点位 {point.Code} 地址应为 0–65535，单位最长 32 字符。");
            if (point.Writable && driver.Writer is null)
                throw new ArgumentException($"驱动 {config.Driver} 不支持写入。");
        }
        driver.Reader.Validate(config);
        return driver;
    }

    private static void CheckCode(string code)
    {
        if (!Regex.IsMatch(code ?? "", @"\A[A-Za-z0-9_-]{1,40}\z"))
            throw new ArgumentException("设备和点位编码限 1–40 位 ASCII 字母、数字、下划线或连字符。");
    }

    // Points 是可变列表，排队前冻结已校验的地址、倍率和写权限。
    private static DeviceConfig Snapshot(DeviceConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(config.Points);
        return config with
        {
            Points = config.Points.ConvertAll(p => p is null ? throw new ArgumentException("点位不能为空。") : p with { })
        };
    }

    public Task<List<DeviceSample>> ReadAsync(DeviceConfig config, CancellationToken ct)
    {
        config = Snapshot(config);
        var reader = CheckConfig(config).Reader;
        return GetPort(config.Port).RunAsync(config, session =>
        {
            var samples = new List<DeviceSample>(config.Points.Count);
            foreach (var point in config.Points)
            {
                decimal value = reader.Read(session, point);
                samples.Add(new DeviceSample
                {
                    DeviceCode = config.Code, PointCode = point.Code, Unit = point.Unit, Value = value
                });
            }
            return samples;
        }, ct);
    }

    private (IDeviceReader Reader, IDeviceWriter Writer, DevicePoint Point) CheckWrite(
        DeviceConfig config, string point, decimal value)
    {
        var driver = CheckConfig(config);
        if (!config.Enabled)
            throw new InvalidOperationException("停用设备禁止写入。");
        CheckCode(point);
        var target = config.Points.FirstOrDefault(p => p.Code.Equals(point, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException("目标点位不存在。");
        if (driver.Writer is null || !target.Writable)
            throw new InvalidOperationException("目标点位不允许写入。");
        driver.Writer.ValidateWrite(target, value);
        return (driver.Reader, driver.Writer, target);
    }

    public void ValidateWrite(DeviceConfig config, string point, decimal value) =>
        CheckWrite(config, point, value);

    public Task<decimal> WriteAsync(DeviceConfig config, string point, decimal value, CancellationToken ct)
    {
        config = Snapshot(config);
        var (reader, writer, target) = CheckWrite(config, point, value);
        return GetPort(config.Port).RunAsync(config, session =>
        {
            writer.Write(session, target, value);
            decimal actual = reader.Read(session, target);
            if (actual != value)
                throw new ReadbackMismatch(value, actual);
            return actual;
        }, ct);
    }

    public Task ClosePortAsync(string name) => GetPort(name).CloseAsync();

    private PortQueue GetPort(string name)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_ports.TryGetValue(name, out var queue))
                _ports.Add(name, queue = new PortQueue(_open));
            return queue;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        foreach (var port in _ports.Values)
            port.Dispose();
    }
}
