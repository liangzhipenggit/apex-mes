using System.Text;
using Mes.BLL;
using Mes.Collector;
using Mes.Devices;
using Mes.Models;
using Microsoft.Extensions.Logging.Abstractions;

static void Check(bool ok, string reason)
{
    if (!ok) throw new Exception(reason);
}

static async Task Reject<T>(Func<Task> action) where T : Exception
{
    try { await action(); }
    catch (T) { return; }
    throw new Exception($"预期 {typeof(T).Name}，但请求未被拒绝。");
}

static async Task Until(Func<bool> ready)
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    while (!ready()) await Task.Delay(20, timeout.Token);
}

var plc = new DeviceConfig
{
    Driver = Industrial.Plc, Code = "PLC", Station = 2, Enabled = true, Version = 1,
    Points = [new() { Code = "Run", Type = "Coil", Writable = true, Min = 0, Max = 1 }]
};
var dir = Directory.CreateTempSubdirectory("mes-collector-");
var file = Path.Combine(dir.FullName, "queue.db");
try
{
    var confirmed = new HashSet<Guid>();
    using (var pending = new LocalQueue(file, 3))
    {
        pending.Save([plc]);
        pending.Enqueue([new(), new(), new(), new()]);
        Check(pending.Status() is (3, var warning) && warning.Contains("丢弃 1"), "缓存溢出没有告警");
        await Reject<IOException>(() => pending.FlushAsync(batch =>
        {
            confirmed.UnionWith(batch.Select(x => x.Id));
            throw new IOException("模拟远端提交后中断");
        }));
    }
    using (var recovered = new LocalQueue(file, 3))
    {
        Check(recovered.Load().Single().Enabled && recovered.Status().Count == 3, "重启后丢失配置或数据");
        await recovered.FlushAsync(batch =>
        {
            confirmed.UnionWith(batch.Select(x => x.Id));
            return Task.CompletedTask;
        });
        Check(confirmed.Count == 3 && recovered.Status().Count == 0, "重放未保持唯一采样 ID");
    }
    Console.WriteLine("通过：SQLite 容量告警、重启恢复、失败保留与补传 ID 去重");

    var port = new FakePort();
    using var bus = new DeviceBus(_ => port);
    var store = new FakeStore(plc);
    var op = new Mes.Collector.Operator("viewer", [Industrial.Control]);
    await Reject<UnauthorizedAccessException>(() =>
    {
        op.Require(Industrial.Control, Industrial.Write);
        return Task.CompletedTask;
    });
    var command = new PlcRequest(Guid.NewGuid(), "PLC", 1, "Run", 1, new("", ""));
    using (var queue = new LocalQueue(file, 100))
    using (var collector = new Collector(bus, queue, store, NullLogger<Collector>.Instance))
    {
        store.Offline = true;
        await collector.StartAsync(default);
        await Until(() => queue.Status().Count > 0);
        await Reject<RequestRejected>(() => collector.WriteAsync(command, "writer", "approver", default));
        Check(port.Writes == 0, "离线重启时发出了指令");
        await collector.StopAsync(default);
    }
    using (var queue = new LocalQueue(file, 100))
    using (var collector = new Collector(bus, queue, store, NullLogger<Collector>.Instance))
    {
        store.Offline = false;
        await collector.StartAsync(default);
        await Until(() => store.Uploaded > 0);
        Check(collector.Status(true).Warning.Contains("丢弃 1"), "重启后必须保留历史数据缺口提示");
        await Reject<RequestRejected>(() => collector.WriteAsync(command with { Value = 2 }, "writer", "approver", default));
        store.Offline = true;
        await Reject<IOException>(() => collector.WriteAsync(command, "writer", "approver", default));
        Check(port.Writes == 0, "审计失败时发出了写入");
        store.Offline = false;
        var first = collector.WriteAsync(command, "writer", "approver", default);
        await Reject<RequestRejected>(() => collector.WriteAsync(command with { Id = Guid.NewGuid() }, "second", "approver", default));
        var result = await first;
        Check(result.Actual == 1 && port.Writes == 1 && store.Last is { Actual: 1, AuthorizerName: "approver" }, "并发写入或审计错误");
        await Reject<RequestRejected>(() => collector.WriteAsync(command, "writer", "approver", default));
        port.Timeout = true;
        var unknown = await collector.WriteAsync(command with { Version = 2, Id = Guid.NewGuid() }, "writer", "approver", default);
        Check(unknown.Result.Contains("未知") && port.Writes == 2 && store.Last?.Actual == null, "超时指令不应重试");
        await collector.RunAsync(new("PLC", 3, false), "operator", default);
        var restart = new RunRequest("PLC", 4, true);
        await Reject<RequestRejected>(() => collector.RunAsync(restart, "operator", default));
        var probe = await collector.ProbeAsync(new("PLC", 4), default);
        Check(probe.LastGoodUtc != null && port.Closed >= 2, "停用或试读未释放空闲串口");
        await collector.RunAsync(restart, "operator", default);
        Check(collector.Status(true).Devices.Single().Config is { Enabled: true, Version: 5 }, "试读后未重新启用");
        await collector.StopAsync(default);
    }
    Console.WriteLine("通过：断库采集、上线补传、越权及越界拦截、审计前置、并发和旧版本拦截、超时不重发");
}
finally { dir.Delete(true); }

var samples = new IndustrialClient("", true).DemoSamples.ToList();
Check(samples.Count > 100, "模拟数据不足两页");
var raw = samples[0];
var stats = IndustrialReports.Summarize([raw with { Value = 10 }, raw with { Value = 20 },
    raw with { Value = 100, Quality = "Error" }, raw with { Value = null }]).Single();
Check(stats is { Total: 4, GoodCount: 2, Minimum: 10, Maximum: 20, Average: 15 }, "无效值污染了统计");
samples.Add(raw with { PointCode = "=SUM(A1:A2)", Unit = "a,\"b" });
var csv = Encoding.UTF8.GetString(IndustrialReports.ToCsv(samples));
Check(csv.Split("\r\n").Length == samples.Count + 2 && csv.Contains("\"'=SUM(A1:A2)\"") &&
    csv.Contains("\"a,\"\"b\""), "CSV 数据不完整或转义错误");
await Reject<UnauthorizedAccessException>(() => new IndustrialReports().ExportCsvAsync(
    new IndustrialReportFilter(DateTime.UtcNow.AddDays(-1), DateTime.UtcNow), ""));
Console.WriteLine("通过：无效样本过滤、全量 CSV 与公式转义、无权限导出拒绝");

sealed class FakePort : IRtuPort
{
    public bool Timeout;
    public int Writes;
    public int Closed;
    private byte[] _reply = [];
    public void Dispose() => Closed++;
    public void Send(byte[] frame)
    {
        if (frame[1] == 5)
        {
            Writes++;
            if (Timeout) throw new TimeoutException();
            _reply = frame;
        }
        else _reply = Convert.FromHexString("02010101900C");
    }
    public int Read(byte[] buffer, int offset, int count, int timeoutMs)
    {
        Array.Copy(_reply, offset, buffer, offset, count);
        return count;
    }
}

sealed class FakeStore(DeviceConfig config) : IIndustrialStore
{
    public volatile bool Offline;
    public volatile int Uploaded;
    public DeviceCommand? Last;
    public Task<List<DeviceConfig>> LoadAsync() => Offline ? throw new IOException() : Task.FromResult(new List<DeviceConfig> { config });
    public Task SaveAsync(DeviceConfig device, string actor, DeviceCommand? command = null)
    {
        if (Offline) throw new IOException();
        return Task.CompletedTask;
    }
    public Task CompleteAsync(DeviceCommand command)
    {
        Last = command;
        return Task.CompletedTask;
    }
    public Task UploadAsync(List<DeviceSample> batch)
    {
        if (Offline) throw new IOException();
        Uploaded += batch.Count;
        return Task.CompletedTask;
    }
}
