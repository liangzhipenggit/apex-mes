namespace Mes.Models;

public static class DashboardPermissions
{
    public const string View = "mes:dashboard:view";
    public const string Design = "mes:dashboard:design";
    public const string Publish = "mes:dashboard:publish";
    public const string Orders = "mes:wo:view";
}

// 设计和展示共用 12 × 12 逻辑网格，实际像素由展示端按 16:9 换算。
public sealed record DashboardLayout(string Name, List<DashboardWidget> Widgets,
    int RefreshSeconds = 30, int Schema = 1);

public sealed record DashboardWidget(string Id, string Kind, string Title, string Color,
    int X, int Y, int W, int H, DashboardBinding? Binding = null, string Text = "");

public sealed record DashboardBinding(string Source, string Metric, int Hours = 24,
    string Device = "", string Point = "", string Unit = "", string Product = "", int? Status = null);

public sealed record DashboardInfo(Guid Id, string Name, int Version, bool Published, DateTime UpdatedUtc);
public sealed record DashboardDocument(Guid Id, int Version, DashboardLayout Layout);
public sealed record DashboardPoint(string Device, string Point, string Unit);
public sealed record DashboardCatalog(List<DashboardPoint> Points, List<string> Products, bool CanIot, bool CanOrders);
public sealed record DashboardValue(string Label, decimal? Value);
public sealed record DashboardSeries(List<DashboardValue> Rows, string Unit, DateTime? SampleUtc = null);
public sealed record DashboardSnapshot(DashboardDocument Report, Dictionary<string, DashboardSeries> Data, DateTime AsOfUtc);
