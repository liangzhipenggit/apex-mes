using System.Text.Json;
using Mes.Common;
using Mes.Models;
using P = Mes.Models.DashboardPermissions;

namespace Mes.BLL;

// 每次请求使用独立的权限集合。浏览器请求不能使用桌面进程的 AppSession。
public sealed class DashboardService(bool demo, IEnumerable<string> permissions, string? demoDirectory = null)
{
    private readonly HashSet<string> _permissions = new(permissions, StringComparer.OrdinalIgnoreCase);
    private readonly DashboardStore _store = new(demo, demoDirectory);
    private readonly DashboardQueries _queries = new(demo);

    private void Require(string permission)
    {
        if (!_permissions.Contains(permission))
            throw new UnauthorizedAccessException("没有报表操作或对应数据源的访问权限。");
    }

    public void Validate(DashboardLayout layout)
    {
        if (layout is not { Schema: 1, RefreshSeconds: >= 10 and <= 3600, Name.Length: <= 80,
                Widgets.Count: >= 1 and <= 24 } || string.IsNullOrWhiteSpace(layout.Name))
            throw new ArgumentException("请填写报表名称，添加 1–24 个组件，刷新间隔为 10–3600 秒。");
        var occupied = new HashSet<(int, int)>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var w in layout.Widgets)
        {
            if (w is not { Id.Length: >= 1 and <= 64, Title.Length: <= 80, Text.Length: <= 500,
                    Color.Length: 7, X: >= 0 and < 12, Y: >= 0 and < 12, W: >= 2 and <= 12, H: >= 2 and <= 12 }
                || !ids.Add(w.Id) || !w.Id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
                || w.Color[0] != '#' || !w.Color.Skip(1).All(char.IsAsciiHexDigit)
                || w.X + w.W > 12 || w.Y + w.H > 12)
                throw new ArgumentException("组件格式错误或位置超出画布。");
            for (int y = w.Y; y < w.Y + w.H; y++)
                for (int x = w.X; x < w.X + w.W; x++)
                    if (!occupied.Add((x, y))) throw new ArgumentException("组件位置重叠，请调整布局。");

            if (w.Kind == "text" && w.Binding == null) continue;
            if (w.Kind is not ("line" or "pie" or "bar" or "kpi" or "table")
                || w.Binding is not { Device.Length: <= 64, Point.Length: <= 64, Unit.Length: <= 64,
                    Product.Length: <= 64, Hours: >= 0 and <= 720 } b)
                throw new ArgumentException("请选择组件类型和数据源。");
            switch (b.Source)
            {
                case "iot":
                    Require(Industrial.Report);
                    if (string.IsNullOrWhiteSpace(b.Device) || string.IsNullOrWhiteSpace(b.Point) || b.Hours == 0
                        || b.Metric is not ("latest" or "avg" or "min" or "max" or "quality" or "samples"))
                        throw new ArgumentException($"请检查“{w.Title}”的设备、点位和统计方式。");
                    break;
                case "orders":
                    Require(P.Orders);
                    if (b.Status is < 0 or > 2 || b.Metric is not ("count" or "closedRate" or "status" or "plan" or "details"))
                        throw new ArgumentException("工单筛选或统计方式不正确。");
                    break;
                default:
                    throw new ArgumentException("未知数据源。");
            }
            bool compatible = w.Kind switch
            {
                "line" => b.Metric is "avg" or "min" or "max",
                "pie" => b.Metric is "status" or "quality",
                "bar" => b.Metric is "plan" or "status" or "quality" or "avg" or "min" or "max",
                "kpi" => b.Metric is "latest" or "avg" or "min" or "max" or "count" or "closedRate",
                "table" => b.Metric is "details" or "plan" or "status" or "samples" or "quality",
                _ => false
            };
            if (!compatible) throw new ArgumentException("统计方式不适用于当前组件。");
        }
    }

    public Task<List<DashboardInfo>> PublishedAsync()
    {
        Require(P.View);
        return _store.ListAsync(false);
    }

    public async Task<DashboardSnapshot> SnapshotAsync(Guid id, CancellationToken ct = default)
    {
        Require(P.View);
        var report = await _store.LoadAsync(id, false);
        return await QueryAsync(report, ct);
    }

    private async Task<DashboardSnapshot> QueryAsync(DashboardDocument report, CancellationToken ct)
    {
        Validate(report.Layout);
        var now = DateTime.UtcNow;
        var data = await _queries.QueryAsync(report.Layout, now, ct);
        return new(report, data, now);
    }

    private async Task<DashboardDocument> DraftAsync(Guid id)
    {
        var draft = await _store.LoadAsync(id, true);
        Validate(draft.Layout);
        return draft;
    }

    public async Task<object?> DesignAsync(string action, JsonElement payload, CancellationToken ct = default)
    {
        Require(P.Design);
        Guid Id() => payload.GetProperty("id").GetGuid();
        DashboardDocument ReadDocument() =>
            payload.Deserialize<DashboardDocument>(JsonSerializerOptions.Web) ?? throw new ArgumentException("缺少报表。");
        switch (action)
        {
            case "init":
                return new
                {
                    canPublish = _permissions.Contains(P.Publish),
                    catalog = await _queries.CatalogAsync(_permissions.Contains(Industrial.Report),
                        _permissions.Contains(P.Orders), ct)
                };
            case "list":
                return await _store.ListAsync(true);
            case "load":
                return await DraftAsync(Id());
            case "preview":
                return await QueryAsync(ReadDocument(), ct);
            case "save":
                var report = ReadDocument();
                Validate(report.Layout);
                if (report.Id != Guid.Empty) await DraftAsync(report.Id);
                return await _store.SaveAsync(report);
            case "publish":
            case "disable":
                Require(P.Publish);
                var id = Id();
                await DraftAsync(id);
                await _store.SetPublishedAsync(id, payload.GetProperty("version").GetInt32(), action == "publish");
                return null;
            default:
                throw new ArgumentException("不支持的报表操作。");
        }
    }

    public static async Task<object?> DesktopAsync(string action, JsonElement payload, bool designer,
        CancellationToken ct)
    {
        if (!AppSession.IsAuthenticated) throw new UnauthorizedAccessException("请先登录 MES。");
        var service = new DashboardService(AppHost.DemoMode, AppSession.Permissions);
        if (designer) return await service.DesignAsync(action, payload, ct);
        return action switch
        {
            "list" => await service.PublishedAsync(),
            "snapshot" => await service.SnapshotAsync(payload.GetProperty("id").GetGuid(), ct),
            _ => throw new UnauthorizedAccessException("展示端只读。")
        };
    }
}
