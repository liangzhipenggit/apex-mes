using System.Text.Json;
using Mes.BLL;
using Mes.Models;
using P = Mes.Models.DashboardPermissions;

static void Check(bool condition, string reason)
{
    if (!condition) throw new Exception(reason);
}

static async Task Reject<T>(Func<Task> run) where T : Exception
{
    try { await run(); }
    catch (T) { return; }
    throw new Exception($"应拒绝操作：{typeof(T).Name}");
}

static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value, JsonSerializerOptions.Web);
var time = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
var point = new DashboardBinding("iot", "avg", 1, "PLC", "Speed", "rpm");
var orders = new DashboardBinding("orders", "status", 0);
DashboardWidget Widget(string kind, DashboardBinding b, int x) =>
    new(b.Metric, kind, b.Metric, "#0066ff", x, 0, 3, 4, b);
var chart = Widget("line", point, 0);
var pie = Widget("pie", orders, 3);
var layout = new DashboardLayout("测试", [
    chart, pie, Widget("kpi", point with { Metric = "latest" }, 6),
    Widget("pie", point with { Metric = "quality" }, 9),
    Widget("kpi", orders with { Metric = "closedRate" }, 0) with { Y = 4 },
    Widget("bar", orders with { Metric = "plan" }, 3) with { Y = 4 }
]);
var sample = new DeviceSample { DeviceCode = "PLC", PointCode = "Speed", Unit = "rpm", SampleUtc = time.AddHours(-1), Value = 10 };
var order = new WorkOrder { ProductCode = "P1", PlanQty = 10, Status = WorkOrderStatus.Closed };
var rows = DashboardQueries.Aggregate(layout, time, [
    sample, sample with { SampleUtc = sample.SampleUtc.AddSeconds(10), Value = 20 },
    sample with { SampleUtc = time.AddMinutes(-2), Value = 100, Quality = "Bad" },
    sample with { SampleUtc = time.AddMinutes(-1), Value = null },
    sample with { SampleUtc = time, Value = 80 }, sample with { Unit = "s", Value = 121 }
], [order, new WorkOrder { ProductCode = "P1", PlanQty = 30 }, new WorkOrder { IsDeleted = true, PlanQty = 10 }]);
Check(rows["latest"].Rows.Single().Value == 20, "最新有效值");
Check(rows["avg"].Rows.Where(r => r.Value != null).Single().Value == 15, "时间窗口、单位或有效性错误");
Check(rows["quality"].Rows.Select(r => r.Value).SequenceEqual([2m, 2m]), "采样质量");
Check(rows["closedRate"].Rows.Single().Value == 50 && rows["plan"].Rows.Single().Value == 40, "工单统计");
var empty = DashboardQueries.Aggregate(layout, time, [], []);
Check(empty["avg"].Rows.All(r => r.Value == null) && empty["latest"].Rows.Single().Value == null
    && empty["closedRate"].Rows.Single().Value == null, "空数据不能补零");
Console.WriteLine("通过：设备有效样本、单位、时间窗口、趋势、工单关闭率、计划量和空数据");

var directory = Directory.CreateTempSubdirectory("dashboard-checks-");
try
{
    DashboardService Service(params string[] permissions) => new(true, permissions, directory.FullName);
    var author = Service(P.Design, P.Publish, Industrial.Report, P.Orders);
    var viewer = Service(P.View, P.Orders);
    author.Validate(layout);
    var report = new DashboardDocument(Guid.Empty, 0, layout with { Widgets = [pie] });
    var saved = (DashboardDocument)(await author.DesignAsync("save", Json(report)))!;
    Check(saved.Version == 1 && saved.Id != Guid.Empty, "新建版本");
    Check((await viewer.PublishedAsync()).Count == 0, "草稿不应展示");
    await Reject<UnauthorizedAccessException>(() => viewer.DesignAsync("save", Json(report)));
    await Reject<UnauthorizedAccessException>(() => author.PublishedAsync());
    await Reject<UnauthorizedAccessException>(() => Service(P.Design, P.Orders).DesignAsync("publish", Json(saved)));
    await Reject<ArgumentException>(() => author.DesignAsync("save", Json(report with
        { Layout = layout with { Widgets = [chart, pie with { X = 1 }] } })));
    await Reject<ArgumentException>(() => author.DesignAsync("preview", Json(report with
        { Layout = layout with { Widgets = [pie with { Binding = orders with { Source = "sql" } }] } })));
    await author.DesignAsync("publish", Json(saved));
    await Reject<UnauthorizedAccessException>(() => Service(P.View).SnapshotAsync(saved.Id));
    var snapshot = await viewer.SnapshotAsync(saved.Id);
    Check(snapshot.Data["status"].Rows.Count > 0 && snapshot.Report.Version == 1, "读取发布快照");
    var edit = saved with { Layout = saved.Layout with { Name = "修改版" } };
    var second = (DashboardDocument)(await author.DesignAsync("save", Json(edit)))!;
    Check((await viewer.PublishedAsync()).Single().Name == "测试", "草稿改名污染发布版");
    Check((await viewer.SnapshotAsync(saved.Id)).Report.Version == 1, "草稿污染快照");
    await Reject<InvalidOperationException>(() => author.DesignAsync("save", Json(edit)));
    await Reject<InvalidOperationException>(() => author.DesignAsync("publish", Json(saved)));
    await author.DesignAsync("publish", Json(second));
    Check((await viewer.SnapshotAsync(saved.Id)).Report.Layout.Name == "修改版", "发布未更新");
    await author.DesignAsync("disable", Json(second));
    await Reject<KeyNotFoundException>(() => viewer.SnapshotAsync(saved.Id));
    Check((await viewer.PublishedAsync()).Count == 0, "停用后仍在展示");
    Check(((DashboardDocument)(await author.DesignAsync("load", Json(second)))!).Version == 2, "停用丢失草稿");
    Console.WriteLine("通过：临时 SQLite、发布隔离、版本冲突、停用、布局与数据源权限");
}
finally { directory.Delete(true); }
