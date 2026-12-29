using System.Data;
using System.Data.SqlTypes;
using System.Globalization;
using Mes.DAL;
using Mes.Models;
using Microsoft.Data.SqlClient;

namespace Mes.BLL;

/// <summary>调用方先完成布局和数据源权限校验。一次刷新使用同一时间上界。</summary>
public sealed class DashboardQueries(bool demo)
{
    private const int RowLimit = 100;
    private const int TrendLimit = 120;

    public async Task<DashboardCatalog> CatalogAsync(bool canIot, bool canOrders, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var catalog = new DashboardCatalog([], [], canIot, canOrders);
        if (!canIot && !canOrders) return catalog;
        if (demo)
        {
            if (canIot)
                catalog.Points.AddRange(AppHost.IndustrialClient.DemoSamples
                    .Select(s => new DashboardPoint(s.DeviceCode, s.PointCode, s.Unit)).Distinct()
                    .OrderBy(p => p.Device, StringComparer.Ordinal).ThenBy(p => p.Point, StringComparer.Ordinal)
                    .ThenBy(p => p.Unit, StringComparer.Ordinal));
            if (canOrders)
                catalog.Products.AddRange(WorkOrderService.DemoSnapshot().Select(w => w.ProductCode)
                    .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal));
            return catalog;
        }

        using var connection = new SqlConnection(SqlSugarSetup.Db.CurrentConnectionConfig.ConnectionString);
        using var command = connection.CreateCommand();
        // BIN2 仍会忽略尾部空格，所以分组和筛选都要比较实际长度。
        if (canIot)
            command.CommandText = """
                SELECT DeviceCode COLLATE Latin1_General_100_BIN2, PointCode COLLATE Latin1_General_100_BIN2,
                       Unit COLLATE Latin1_General_100_BIN2
                FROM Mes_IotSample
                GROUP BY DeviceCode COLLATE Latin1_General_100_BIN2, PointCode COLLATE Latin1_General_100_BIN2,
                         Unit COLLATE Latin1_General_100_BIN2, DATALENGTH(DeviceCode), DATALENGTH(PointCode), DATALENGTH(Unit)
                ORDER BY 1, 2, 3;
                """;
        if (canOrders)
            command.CommandText += """
                SELECT ProductCode COLLATE Latin1_General_100_BIN2
                FROM Mes_WorkOrder WHERE IsDeleted = 0
                GROUP BY ProductCode COLLATE Latin1_General_100_BIN2, DATALENGTH(ProductCode)
                ORDER BY 1;
                """;
        await connection.OpenAsync(ct).ConfigureAwait(false);
        using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (canIot)
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
                catalog.Points.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2)));
            if (canOrders) await reader.NextResultAsync(ct).ConfigureAwait(false);
        }
        if (canOrders)
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
                catalog.Products.Add(reader.GetString(0));
        return catalog;
    }

    public async Task<Dictionary<string, DashboardSeries>> QueryAsync(DashboardLayout layout, DateTime nowUtc,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (demo)
            return Aggregate(layout, nowUtc,
                layout.Widgets.Any(w => w.Binding?.Source == "iot") ? AppHost.IndustrialClient.DemoSamples : [],
                layout.Widgets.Any(w => w.Binding?.Source == "orders") ? WorkOrderService.DemoSnapshot() : [], ct);

        var groups = Groups(layout);
        var result = new Dictionary<string, DashboardSeries>();
        if (groups.Length == 0) return result;
        using var connection = new SqlConnection(SqlSugarSetup.Db.CurrentConnectionConfig.ConnectionString);
        using var command = connection.CreateCommand();
        command.CommandText = string.Join(";\n", groups.Select((g, i) => Sql(command, g.Key, nowUtc, i)));
        await connection.OpenAsync(ct).ConfigureAwait(false);
        using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        foreach (var group in groups)
        {
            var data = new Data();
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
                data.Read(group.Key.Metric, reader);
            data.AddTo(result, group, nowUtc);
            await reader.NextResultAsync(ct).ConfigureAwait(false);
        }
        return result;
    }

    // 同一筛选下，均值/极值共用一次聚合；工单数及关闭率由同一份状态计数计算。
    private static IGrouping<DashboardBinding, DashboardWidget>[] Groups(DashboardLayout layout)
        => layout.Widgets.Where(w => w.Kind != "text").GroupBy(w =>
        {
            var b = w.Binding ?? throw new ArgumentException("组件缺少数据绑定。");
            return (b.Source, b.Metric) switch
            {
                ("iot", _) when b.Hours is < 1 or > 720 => throw new ArgumentOutOfRangeException(nameof(b.Hours)),
                ("iot", "avg" or "min" or "max") => b with { Metric = w.Kind == "line" ? "trend" : "summary" },
                ("iot", "quality") => b with { Metric = "summary" },
                ("iot", "latest" or "samples") => b,
                ("orders", "count" or "closedRate" or "status") => b with { Metric = "status" },
                ("orders", "plan" or "details") => b,
                _ => throw new ArgumentException("不支持的看板数据绑定。")
            };
        }).ToArray();

    /// <summary>只聚合传入的快照，不访问会话、设备或数据库。</summary>
    public static Dictionary<string, DashboardSeries> Aggregate(DashboardLayout layout, DateTime nowUtc,
        IReadOnlyList<DeviceSample> samples, IReadOnlyList<WorkOrder> orders, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var result = new Dictionary<string, DashboardSeries>();
        foreach (var group in Groups(layout))
        {
            ct.ThrowIfCancellationRequested();
            var b = group.Key;
            var data = b.Source == "iot" ? SampleData(samples, b, nowUtc) : OrderData(orders, b, nowUtc.ToLocalTime());
            data.AddTo(result, group, nowUtc);
        }
        return result;
    }

    private static TimeSpan Step(int hours) => TimeSpan.FromMinutes((hours * 60 + TrendLimit - 1) / TrendLimit);

    private static Data SampleData(IEnumerable<DeviceSample> samples, DashboardBinding b, DateTime end)
    {
        var start = end.AddHours(-b.Hours);
        var rows = samples.Where(s => s.DeviceCode == b.Device && s.PointCode == b.Point && s.Unit == b.Unit
            && s.SampleUtc >= start && s.SampleUtc < end);
        static bool Good(DeviceSample s) => s.Quality == "Good" && s.Value.HasValue;
        var data = new Data();
        if (b.Metric is "latest" or "samples")
        {
            if (b.Metric == "latest") rows = rows.Where(Good);
            foreach (var s in rows.OrderByDescending(s => s.SampleUtc).ThenByDescending(s => new SqlGuid(s.Id))
                         .Take(b.Metric == "latest" ? 1 : RowLimit))
                data.Sample(s.SampleUtc, s.Quality, Good(s) ? s.Value : null);
            return data;
        }

        var ticks = Step(b.Hours).Ticks;
        foreach (var group in rows.GroupBy(s => b.Metric == "trend" ? (s.SampleUtc - start).Ticks / ticks : 0L)
                     .OrderBy(g => g.Key))
        {
            var good = group.Where(Good).ToList();
            var avg = good.Average(s => s.Value);
            data.Buckets.Add(new(group.Key, group.Max(s => s.SampleUtc), good.Max(s => (DateTime?)s.SampleUtc),
                group.LongCount(), good.Count, good.Min(s => s.Value), good.Max(s => s.Value),
                avg.HasValue ? decimal.Round(avg.Value, 6, MidpointRounding.AwayFromZero) : null));
        }
        return data;
    }

    private static Data OrderData(IEnumerable<WorkOrder> orders, DashboardBinding b, DateTime end)
    {
        var start = end.AddHours(-b.Hours);
        var rows = orders.Where(w => !w.IsDeleted && (b.Product == "" || w.ProductCode == b.Product)
            && (b.Status == null || w.Status == b.Status)
            && (b.Hours == 0 || w.PlanStart >= start && w.PlanStart < end));
        var data = new Data();
        switch (b.Metric)
        {
            case "status":
                foreach (var g in rows.GroupBy(w => w.Status).OrderBy(g => g.Key))
                    data.Counts.Add((g.Key, g.LongCount()));
                break;
            case "plan":
                data.Rows.AddRange(rows.GroupBy(w => w.ProductCode)
                    .Select(g => new DashboardValue(g.Key, g.Sum(w => w.PlanQty)))
                    .OrderByDescending(v => v.Value).ThenBy(v => v.Label, StringComparer.Ordinal).Take(RowLimit));
                break;
            case "details":
                foreach (var w in rows.OrderByDescending(w => w.Id).Take(RowLimit))
                    data.Order(w.OrderNo, w.ProductCode, w.Status, w.PlanQty);
                break;
        }
        return data;
    }

    private static string Sql(SqlCommand cmd, DashboardBinding b, DateTime end, int i)
    {
        string Param(string name, SqlDbType type, object value)
        {
            var key = $"@{name}{i}";
            cmd.Parameters.Add(key, type).Value = value;
            return key;
        }

        string Exact(string column, string value)
        {
            var p = Param(column, SqlDbType.NVarChar, value);
            return $"{column} COLLATE Latin1_General_100_BIN2 = {p} AND DATALENGTH({column}) = DATALENGTH({p})";
        }

        if (b.Source == "orders")
        {
            var where = "FROM Mes_WorkOrder WHERE IsDeleted = 0";
            if (b.Product != "") where += " AND " + Exact("ProductCode", b.Product);
            if (b.Status is int status) where += $" AND Status = {Param("status", SqlDbType.Int, status)}";
            if (b.Hours != 0)
            {
                var local = end.ToLocalTime();
                where += $" AND PlanStart >= {Param("start", SqlDbType.DateTime2, local.AddHours(-b.Hours))}"
                       + $" AND PlanStart < {Param("end", SqlDbType.DateTime2, local)}";
            }
            return b.Metric switch
            {
                "status" => $"SELECT Status, COUNT_BIG(*) {where} GROUP BY Status ORDER BY Status",
                "plan" => $"""
                    SELECT TOP ({RowLimit}) ProductCode COLLATE Latin1_General_100_BIN2, SUM(PlanQty)
                    {where} GROUP BY ProductCode COLLATE Latin1_General_100_BIN2, DATALENGTH(ProductCode)
                    ORDER BY 2 DESC, 1, DATALENGTH(ProductCode)
                    """,
                _ => $"SELECT TOP ({RowLimit}) OrderNo, ProductCode, Status, PlanQty {where} ORDER BY Id DESC"
            };
        }

        var start = Param("start", SqlDbType.DateTime2, end.AddHours(-b.Hours));
        // 保留原列等值条件，以便使用设备/测点/时间索引；再做二进制精确匹配。
        var filter = $"""
            FROM Mes_IotSample
            WHERE DeviceCode = @DeviceCode{i} AND PointCode = @PointCode{i}
              AND SampleUtc >= {start} AND SampleUtc < {Param("end", SqlDbType.DateTime2, end)}
              AND {Exact("DeviceCode", b.Device)} AND {Exact("PointCode", b.Point)} AND {Exact("Unit", b.Unit)}
            """;
        const string good = "Quality COLLATE Latin1_General_100_BIN2 = N'Good' AND DATALENGTH(Quality) = 8 AND [Value] IS NOT NULL";
        if (b.Metric is "latest" or "samples")
        {
            var latest = b.Metric == "latest";
            return $"""
                SELECT TOP ({(latest ? 1 : RowLimit)}) SampleUtc, Quality, CASE WHEN {good} THEN [Value] END
                {filter} {(latest ? "AND " + good : "")} ORDER BY SampleUtc DESC, Id DESC
                """;
        }

        // 按相对窗口起点的精确时长分桶，不能用 DATEDIFF(MINUTE) 跨整分边界计数。
        var bucket = b.Metric == "trend"
            ? $"DATEDIFF_BIG(NANOSECOND, {start}, SampleUtc) / {Param("step", SqlDbType.BigInt, Step(b.Hours).Ticks * 100)}"
            : "CAST(0 AS bigint)";
        return $"""
            SELECT Bucket, MAX(SampleUtc), MAX(CASE WHEN GoodValue IS NOT NULL THEN SampleUtc END),
                   COUNT_BIG(*), COUNT_BIG(GoodValue), MIN(GoodValue), MAX(GoodValue), AVG(GoodValue)
            FROM (SELECT {bucket} AS Bucket, SampleUtc, CASE WHEN {good} THEN [Value] END AS GoodValue
                  {filter}) AS Samples
            GROUP BY Bucket ORDER BY Bucket
            """;
    }

    private sealed record Bucket(long Index, DateTime Last, DateTime? LastGood, long Total, long Good,
        decimal? Min, decimal? Max, decimal? Avg)
    {
        public decimal? Value(string metric) => metric switch { "min" => Min, "max" => Max, _ => Avg };
    }

    // SQL 和演示数据只在读取/聚合阶段分流，空值、标签、单位和时间戳口径共用。
    private sealed class Data
    {
        public readonly List<Bucket> Buckets = [];
        public readonly List<(int Status, long Count)> Counts = [];
        public readonly List<DashboardValue> Rows = [];
        private DateTime? _latest;

        public void Sample(DateTime utc, string quality, decimal? value)
        {
            _latest ??= utc;
            Rows.Add(new(utc.ToLocalTime().ToString("MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " " + quality, value));
        }

        public void Order(string no, string product, int status, decimal qty)
            => Rows.Add(new($"{no} / {product} / {WorkOrderStatus.NameOf(status)}", qty));

        public void Read(string metric, SqlDataReader r)
        {
            DateTime Utc(int i) => DateTime.SpecifyKind(r.GetDateTime(i), DateTimeKind.Utc);
            decimal? Number(int i) => r.IsDBNull(i) ? null : r.GetDecimal(i);
            switch (metric)
            {
                case "trend" or "summary":
                    Buckets.Add(new(r.GetInt64(0), Utc(1), r.IsDBNull(2) ? null : Utc(2),
                        r.GetInt64(3), r.GetInt64(4), Number(5), Number(6), Number(7)));
                    break;
                case "latest" or "samples": Sample(Utc(0), r.GetString(1), Number(2)); break;
                case "status": Counts.Add((r.GetInt32(0), r.GetInt64(1))); break;
                case "plan": Rows.Add(new(r.GetString(0), r.GetDecimal(1))); break;
                case "details": Order(r.GetString(0), r.GetString(1), r.GetInt32(2), r.GetDecimal(3)); break;
            }
        }

        public void AddTo(Dictionary<string, DashboardSeries> result,
            IGrouping<DashboardBinding, DashboardWidget> group, DateTime end)
        {
            var b = group.Key;
            var summary = Buckets.FirstOrDefault();
            var total = Counts.Sum(c => c.Count);
            var closed = Counts.Where(c => c.Status == WorkOrderStatus.Closed).Sum(c => c.Count);
            foreach (var w in group)
            {
                var metric = w.Binding!.Metric;
                result.Add(w.Id, metric switch
                {
                    "latest" => new([new("最新值", Rows.FirstOrDefault()?.Value)], b.Unit, _latest),
                    "samples" => new([.. Rows], b.Unit, _latest),
                    "quality" => new(summary == null ? [] : [new("有效", summary.Good),
                        new("无效", summary.Total - summary.Good)], "条", summary?.Last),
                    "avg" or "min" or "max" when w.Kind == "line" => Trend(b, metric, end),
                    "avg" or "min" or "max" => new([new(metric == "avg" ? "平均值" : metric == "min" ? "最小值" : "最大值",
                        summary?.Value(metric))], b.Unit, summary?.LastGood),
                    "count" => new([new("工单数", total)], "单"),
                    "closedRate" => new([new("关闭率", total == 0 ? null : decimal.Round(closed * 100m / total, 2))], "%"),
                    "status" => new(Counts.Select(c => new DashboardValue(WorkOrderStatus.NameOf(c.Status), c.Count)).ToList(), "单"),
                    _ => new([.. Rows], "")
                });
            }
        }

        private DashboardSeries Trend(DashboardBinding b, string metric, DateTime end)
        {
            var start = end.AddHours(-b.Hours);
            var ticks = Step(b.Hours).Ticks;
            // 保留缺采时间段，不让折线跨过设备离线区间，也不能把坏样本绘制成零。
            var rows = new List<DashboardValue>();
            if (Buckets.Count == 0) return new(rows, b.Unit);
            var buckets = Buckets.ToDictionary(x => x.Index);
            for (long i = Buckets[0].Index; i <= Buckets[^1].Index; i++)
            {
                var label = start.AddTicks(i * ticks).ToLocalTime().ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);
                rows.Add(new(label, buckets.GetValueOrDefault(i)?.Value(metric)));
            }
            return new(rows, b.Unit, Buckets.Max(x => x.LastGood));
        }
    }
}
