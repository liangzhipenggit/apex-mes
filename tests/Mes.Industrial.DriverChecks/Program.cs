using Mes.Devices;
using Mes.Models;

const string Temp = "010300010001D5CA", Hum = "01030002000125CA";
const string Negative = "010302FF853817", Unsigned = "0103029C40D0B4";
const string Coil = "020100000001FDF9", On = "02010101900C", Off = "0201010051CC";
const string Set = "02050000FF008C09", Reset = "020500000000CDF9";
const string Reg1 = "020300010001D5F9", Reg2 = "02030002000125F9";
const string Write1 = "02060001FFFFD989", Write2 = "02060002FF85A86A";
const string Max = "020302FFFFFDF4", Minus = "020302FF857C17";

var hz = new DeviceConfig { Code = "HZ-01" };
var coil = new DevicePoint { Code = "Run", Type = "Coil", Writable = true };
var word = new DevicePoint { Code = "Count", Address = 1, Writable = true };
var signed = new DevicePoint { Code = "Speed", Address = 2, Type = "Int16", Scale = 0.1m,
    Min = -20m, Max = 20m, Writable = true };
var plc = new DeviceConfig
{
    Code = "PLC_02", Driver = Industrial.Plc, Port = "com1", Station = 2, Enabled = true,
    Points = [coil, word, signed]
};

static void Check(bool ok, string message)
{
    if (!ok) throw new Exception(message);
}

static void Reject<T>(Action attempt) where T : Exception
{
    try { attempt(); }
    catch (T) { return; }
    throw new Exception($"应拒绝操作：{typeof(T).Name}");
}

static async Task Fails<T>(Func<Task> attempt) where T : Exception
{
    try { await attempt(); }
    catch (T) { return; }
    throw new Exception($"应报告异常：{typeof(T).Name}");
}

using (var bus = new DeviceBus(_ => throw new Exception("无效配置或写入不应打开串口。")))
{
    bus.Validate(hz, [plc]);
    bus.Validate(plc with { Code = new string('a', 40), Station = 247, Points = [word with { Address = 65535, Scale = 0.000001m }] }, []);
    foreach (string bad in new[] { "", "ABC\n", "A.B", "a b", "温度", new string('x', 41) })
    {
        Reject<ArgumentException>(() => bus.Validate(hz with { Code = bad }, []));
        Reject<ArgumentException>(() => bus.Validate(plc with { Points = [word with { Code = bad }] }, []));
    }
    foreach (var invalid in new[]
    {
        hz with { Driver = "unknown" }, hz with { Port = "COM0" }, hz with { Port = "COM01" },
        hz with { Baud = 0 }, hz with { StopBits = 3 }, hz with { Parity = "1" },
        hz with { Station = 0 }, hz with { Station = 248 }, hz with { IntervalSeconds = 0 },
        hz with { Points = [] }, hz with { Points = [hz.Points[0] with { Writable = true }, hz.Points[1]] },
        hz with { Points = [hz.Points[0], hz.Points[1] with { Address = 3 }] },
        plc with { Points = [coil, word with { Code = "RUN" }] },
        plc with { Points = [word, signed with { Address = 1 }] }
    }) Reject<ArgumentException>(() => bus.Validate(invalid, []));
    foreach (var conflict in new[]
    {
        plc with { Station = 1 }, plc with { Code = "hz-01" }, plc with { Baud = 19200 },
        plc with { StopBits = 2 }, plc with { Parity = "Odd" }
    }) Reject<ArgumentException>(() => bus.Validate(hz, [conflict]));
    foreach (var point in new[]
    {
        word with { Address = -1 }, word with { Address = 65536 }, word with { Type = "Float" },
        coil with { Scale = 2 }, word with { Scale = 0 }, word with { Scale = -1 },
        word with { Scale = 0.0000001m }, word with { Scale = decimal.MaxValue },
        word with { Min = -1 }, word with { Max = 65536 }, signed with { Min = 21 },
        signed with { Min = 0.01m, Max = 0.09m }
    }) Reject<ArgumentException>(() => bus.Validate(plc with { Points = [point] }, []));

    Reject<InvalidOperationException>(() => bus.ValidateWrite(hz with { Enabled = true }, "Temperature", 1));
    Reject<InvalidOperationException>(() => bus.ValidateWrite(plc with { Enabled = false }, "Run", 1));
    Reject<InvalidOperationException>(() => bus.ValidateWrite(plc with { Points = [word with { Writable = false }] }, "Count", 0));
    foreach (var (point, value) in new[]
    {
        ("Missing", 0m), ("Run", 0.5m), ("Run", 2m), ("Count", -1m), ("Count", 65536m),
        ("Speed", -20.1m), ("Speed", 20.1m), ("Speed", 0.01m), ("Speed", decimal.MaxValue)
    }) await Fails<ArgumentException>(() => bus.WriteAsync(plc, point, value, default));
    bus.ValidateWrite(plc, "Speed", -20);
    bus.ValidateWrite(plc, "Speed", 20);
}
Console.WriteLine("通过：配置、共享端口冲突、写权限、精度与范围限制");

var normal = new FakeSerial((Temp, Negative), (Hum, Unsigned),
    (Coil, On), (Reg1, Max), (Reg2, Minus),
    (Set, Set), (Coil, On), (Reset, Reset), (Coil, Off),
    (Write1, Write1), (Reg1, Max), (Write2, Write2), (Reg2, Minus));
using (var bus = new DeviceBus(normal.Open))
{
    var samples = await bus.ReadAsync(hz, default);
    Check(samples is [{ PointCode: "Temperature", Value: -12.3m, Unit: "℃" },
        { PointCode: "Humidity", Value: 4000m, Unit: "%RH" }], "HZ 单读与有符号/无符号解析");
    Check(samples.All(s => s.DeviceCode == hz.Code && s.Quality == "Good" && s.SampleUtc.Kind == DateTimeKind.Utc),
        "采样设备、质量与 UTC 时间");
    var values = await bus.ReadAsync(plc, default);
    Check(values.Select(s => s.Value).SequenceEqual([1m, 65535m, -12.3m]), "PLC 读取");
    foreach (var (point, value) in new[] { ("Run", 1m), ("Run", 0m), ("Count", 65535m), ("Speed", -12.3m) })
        Check(await bus.WriteAsync(plc, point, value, default) == value, "PLC 写入后回读");
}
normal.Verify(1);
Console.WriteLine("通过：HZ 独立读温湿度、PLC 01/03/05/06 样帧、拆包和回读");

var faults = new FakeSerial((Temp, "010302FF853816"), (Temp, "020302FF857C17"),
    (Temp, "010402FF853963"), (Temp, "010301FFB008"), (Temp, "018302C0F1"),
    (Temp, "010302"), (Temp, null), (Coil, "02010102D00D"),
    (Write2, "02060002FF86E86B"), (Write2, "028603F261"), (Write2, null),
    (Set, Set), (Coil, null), (Set, Set), (Coil, Off), (Temp, Negative), (Hum, Unsigned));
using (var bus = new DeviceBus(faults.Open))
{
    for (int i = 0; i < 4; ++i) await Fails<InvalidDataException>(() => bus.ReadAsync(hz, default));
    await Fails<IOException>(() => bus.ReadAsync(hz, default));
    await Fails<EndOfStreamException>(() => bus.ReadAsync(hz, default));
    await Fails<TimeoutException>(() => bus.ReadAsync(hz, default));
    await Fails<InvalidDataException>(() => bus.ReadAsync(plc, default));
    await Fails<InvalidDataException>(() => bus.WriteAsync(plc, "Speed", -12.3m, default));
    await Fails<IOException>(() => bus.WriteAsync(plc, "Speed", -12.3m, default));
    await Fails<TimeoutException>(() => bus.WriteAsync(plc, "Speed", -12.3m, default));
    Check(faults.Sends == 11, "写超时不能重发");
    await Fails<TimeoutException>(() => bus.WriteAsync(plc, "Run", 1, default));
    await Fails<ReadbackMismatch>(() => bus.WriteAsync(plc, "Run", 1, default));
    Check(faults.Sends == 15, "回读失败不能重发");
    await bus.ReadAsync(hz, default);
}
faults.Verify(14);
Console.WriteLine("通过：CRC、站号、功能码、长度、异常帧、超时、重连与禁止重发");

var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
using var resume = new ManualResetEventSlim();
var shared = new FakeSerial((Set, Set), (Coil, On), (Temp, Negative), (Hum, Unsigned), (Write1, Write1), (Reg1, Max))
{
    Sending = n =>
    {
        if (n != 1) return;
        started.SetResult();
        Check(resume.Wait(TimeSpan.FromSeconds(5)), "等待并发检查超时");
    }
};
var separate = new FakeSerial((Temp, Negative), (Hum, Unsigned), (Temp, Negative), (Hum, Unsigned));
using (var bus = new DeviceBus(c => (c.Port == "COM2" ? separate : shared).Open(c)))
{
    var write = bus.WriteAsync(plc, "Run", 1, default);
    await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
    var probe = bus.ReadAsync(hz, default);
    var mutable = plc with { Points = [word with { }] };
    var queued = bus.WriteAsync(mutable, "Count", 65535, default);
    mutable.Points[0].Address = 9;
    using var cancel = new CancellationTokenSource();
    var cancelled = bus.WriteAsync(plc, "Run", 0, cancel.Token);
    cancel.Cancel();
    await Fails<OperationCanceledException>(() => cancelled);
    await bus.ReadAsync(hz with { Port = "COM2" }, default);
    await bus.ReadAsync(hz with { Port = "COM2", Baud = 19200 }, default);
    Check(shared.Sends == 1 && !probe.IsCompleted && !queued.IsCompleted, "同一端口必须串行，其他端口可并发");
    resume.Set();
    await Task.WhenAll(write, probe, queued);
}
shared.Verify(1);
separate.Verify(2);
Console.WriteLine("通过：共用 COM 排队、读写不交错、取消、配置快照、跨口并发、参数变更重开");

var custom = new FakeSerial((Temp, Negative));
using (var bus = new DeviceBus(custom.Open))
{
    bus.Register("Custom", new CustomReader());
    Reject<ArgumentException>(() => bus.Register("Custom", new CustomReader()));
    var config = hz with { Driver = "Custom", Points = [word with { Writable = false }] };
    Check((await bus.ReadAsync(config, default)).Single().Value == 65413, "注册自定义只读驱动");
    Reject<ArgumentException>(() => bus.Validate(config with { Points = [word] }, []));
}
custom.Verify(1);
Console.WriteLine("通过：注册独立只读驱动；全部检查使用假串口。");

internal sealed class CustomReader : IDeviceReader
{
    public void Validate(DeviceConfig config) { }
    public decimal Read(IModbusReader session, DevicePoint point) => session.ReadRegister((ushort)point.Address);
}
