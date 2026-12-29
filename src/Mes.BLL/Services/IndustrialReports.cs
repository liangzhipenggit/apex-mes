using System.Data;
using System.Data.SqlTypes;
using System.Globalization;
using System.Text;
using Mes.Common;
using Mes.DAL;
using Mes.Models;
using Microsoft.Data.SqlClient;
using Iot = Mes.Models.Industrial;

namespace Mes.BLL;

/// <summary>UTC 时间区间包含起点，不包含终点。设备、测点留空表示全部。</summary>
public sealed record IndustrialReportFilter(DateTime FromUtc, DateTime ToUtc,
    string? DeviceCode = null, string? PointCode = null);

public sealed record SampleStatistics(string DeviceCode, string PointCode, string Unit,
    long Total, long GoodCount, decimal? Minimum, decimal? Maximum, decimal? Average);

public sealed record IndustrialReportPage(List<DeviceSample> Items, List<SampleStatistics> Statistics)
{
    public long Total => Statistics.Sum(s => s.Total);
}

public sealed class IndustrialReports
{
    public async Task<IndustrialReportPage> QueryAsync(IndustrialReportFilter filter,
        int pageIndex = 1, int pageSize = 50)
    {
        filter = Validate(filter);
        if (pageIndex < 1 || pageSize is < 1 or > 1000)
            throw new ArgumentException("页码必须为正数，每页应为 1 至 1000 条。");

        var offset = (long)(pageIndex - 1) * pageSize;
        if (AppHost.DemoMode)
        {
            var all = DemoRows(filter).ToList();
            return new IndustrialReportPage(all.Skip((int)Math.Min(offset, all.Count)).Take(pageSize).ToList(),
                Summarize(all));
        }

        using var connection = new SqlConnection(SqlSugarSetup.Db.CurrentConnectionConfig.ConnectionString);
        using var command = connection.CreateCommand();
        var where = AddFilter(command, filter);
        // 先按全量分组，再独立分页。无有效值的组仍要计入总数并显示空统计值。
        command.CommandText = $"""
            SELECT DeviceCode, PointCode, Unit, COUNT_BIG(*), COUNT_BIG(GoodValue),
                   MIN(GoodValue), MAX(GoodValue), AVG(GoodValue)
            FROM (
                SELECT DeviceCode, PointCode, Unit COLLATE Latin1_General_100_BIN2 AS Unit,
                       CASE WHEN Quality COLLATE Latin1_General_100_BIN2 = N'Good'
                                 AND DATALENGTH(Quality) = DATALENGTH(N'Good') THEN [Value] END AS GoodValue
                FROM Mes_IotSample {where}
            ) AS Samples
            GROUP BY DeviceCode, PointCode, Unit
            ORDER BY DeviceCode, PointCode, Unit;

            {DetailSql(where)}
            OFFSET @offset ROWS FETCH NEXT @size ROWS ONLY;
            """;
        command.Parameters.Add("@offset", SqlDbType.BigInt).Value = offset;
        command.Parameters.Add("@size", SqlDbType.Int).Value = pageSize;
        await connection.OpenAsync().ConfigureAwait(false);
        using var reader = await command.ExecuteReaderAsync().ConfigureAwait(false);
        var stats = new List<SampleStatistics>();
        while (await reader.ReadAsync().ConfigureAwait(false))
            stats.Add(new SampleStatistics(reader.GetString(0), reader.GetString(1), reader.GetString(2),
                reader.GetInt64(3), reader.GetInt64(4), Number(reader, 5), Number(reader, 6), Number(reader, 7)));

        await reader.NextResultAsync().ConfigureAwait(false);
        var items = new List<DeviceSample>();
        while (await reader.ReadAsync().ConfigureAwait(false))
            items.Add(ReadSample(reader));
        return new IndustrialReportPage(items, stats);
    }

    public Task<long> ExportCsvAsync(IndustrialReportFilter filter, string filePath)
    {
        filter = Validate(filter);
        if (!AppSession.HasPermission(Iot.Export))
            throw new UnauthorizedAccessException("没有导出历史报表的权限。");

        // 在后台逐行写入同目录临时文件，成功后再替换目标，避免出错时破坏原文件。
        var target = Path.GetFullPath(filePath);
        var temp = Path.Combine(Path.GetDirectoryName(target)!, Path.GetRandomFileName());
        return Task.Run(() =>
        {
            var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            try
            {
                long count;
                using (stream)
                    count = WriteCsv(stream, AppHost.DemoMode ? DemoRows(filter) : ReadAll(filter));
                File.Move(temp, target, overwrite: true);
                return count;
            }
            catch
            {
                File.Delete(temp);
                throw;
            }
        });
    }

    private static IndustrialReportFilter Validate(IndustrialReportFilter filter)
    {
        if (!AppSession.IsAuthenticated || !AppSession.HasPermission(Iot.Report))
            throw new UnauthorizedAccessException("没有查看历史报表的权限。");
        if (filter.FromUtc == default || filter.FromUtc.Kind != DateTimeKind.Utc
            || filter.ToUtc.Kind != DateTimeKind.Utc || filter.FromUtc >= filter.ToUtc)
            throw new ArgumentException("请指定有效的 UTC 时间范围，结束时间须晚于开始时间。");
        var device = filter.DeviceCode?.Trim();
        var point = filter.PointCode?.Trim();
        if (device?.Length > 64 || point?.Length > 64)
            throw new ArgumentException("设备和测点编码不能超过 64 个字符。");
        return filter with { DeviceCode = device, PointCode = point };
    }

    private static string AddFilter(SqlCommand command, IndustrialReportFilter filter)
    {
        var where = "WHERE SampleUtc >= @from AND SampleUtc < @to";
        command.Parameters.Add("@from", SqlDbType.DateTime2).Value = filter.FromUtc;
        command.Parameters.Add("@to", SqlDbType.DateTime2).Value = filter.ToUtc;
        if (!string.IsNullOrEmpty(filter.DeviceCode))
        {
            where += " AND DeviceCode = @device";
            command.Parameters.Add("@device", SqlDbType.NVarChar, 64).Value = filter.DeviceCode;
        }
        if (!string.IsNullOrEmpty(filter.PointCode))
        {
            where += " AND PointCode = @point";
            command.Parameters.Add("@point", SqlDbType.NVarChar, 64).Value = filter.PointCode;
        }
        return where;
    }

    private static string DetailSql(string where) => $"""
        SELECT Id, DeviceCode, PointCode, Unit, SampleUtc, [Value], Quality
        FROM Mes_IotSample {where}
        ORDER BY SampleUtc DESC, Id DESC
        """;

    private static IEnumerable<DeviceSample> ReadAll(IndustrialReportFilter filter)
    {
        using var connection = new SqlConnection(SqlSugarSetup.Db.CurrentConnectionConfig.ConnectionString);
        using var command = connection.CreateCommand();
        command.CommandText = DetailSql(AddFilter(command, filter));
        connection.Open();
        using var reader = command.ExecuteReader();
        while (reader.Read())
            yield return ReadSample(reader);
    }

    private static decimal? Number(SqlDataReader reader, int i)
        => reader.IsDBNull(i) ? null : reader.GetDecimal(i);

    private static DeviceSample ReadSample(SqlDataReader reader) => new()
    {
        Id = reader.GetGuid(0),
        DeviceCode = reader.GetString(1),
        PointCode = reader.GetString(2),
        Unit = reader.GetString(3),
        SampleUtc = DateTime.SpecifyKind(reader.GetDateTime(4), DateTimeKind.Utc),
        Value = Number(reader, 5),
        Quality = reader.GetString(6)
    };

    private static IEnumerable<DeviceSample> DemoRows(IndustrialReportFilter filter)
        => AppHost.IndustrialClient.DemoSamples
            .Where(s => s.SampleUtc >= filter.FromUtc && s.SampleUtc < filter.ToUtc
                && (string.IsNullOrEmpty(filter.DeviceCode) || string.Equals(s.DeviceCode, filter.DeviceCode, StringComparison.OrdinalIgnoreCase))
                && (string.IsNullOrEmpty(filter.PointCode) || string.Equals(s.PointCode, filter.PointCode, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(s => s.SampleUtc)
            .ThenByDescending(s => new SqlGuid(s.Id));

    /// <summary>只统计传入的数据，不访问会话、数据库或演示数据源。</summary>
    public static List<SampleStatistics> Summarize(IEnumerable<DeviceSample> samples)
        => samples.GroupBy(s => (s.DeviceCode, s.PointCode, s.Unit))
            .OrderBy(g => g.Key.DeviceCode, StringComparer.Ordinal)
            .ThenBy(g => g.Key.PointCode, StringComparer.Ordinal)
            .ThenBy(g => g.Key.Unit, StringComparer.Ordinal)
            .Select(g =>
            {
                var good = g.Where(s => s.Quality == "Good" && s.Value.HasValue).Select(s => s.Value).ToList();
                return new SampleStatistics(g.Key.DeviceCode, g.Key.PointCode, g.Key.Unit, g.LongCount(),
                    good.Count, good.Min(), good.Max(), good.Average());
            }).ToList();

    /// <summary>按传入顺序生成与文件导出格式相同的 UTF-8 BOM 字节。</summary>
    public static byte[] ToCsv(IEnumerable<DeviceSample> samples)
    {
        using var stream = new MemoryStream();
        WriteCsv(stream, samples);
        return stream.ToArray();
    }

    private static long WriteCsv(Stream stream, IEnumerable<DeviceSample> samples)
    {
        using var writer = new StreamWriter(stream, new UTF8Encoding(true), 65536, leaveOpen: true) { NewLine = "\r\n" };
        writer.WriteLine("采样时间(UTC),设备编码,测点编码,数值,单位,质量");
        long count = 0;
        foreach (var sample in samples)
        {
            var time = sample.SampleUtc.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture);
            var value = sample.Value?.ToString(CultureInfo.InvariantCulture);
            writer.WriteLine($"{time},{Cell(sample.DeviceCode)},{Cell(sample.PointCode)},{value},{Cell(sample.Unit)},{Cell(sample.Quality)}");
            count++;
        }
        return count;
    }

    private static string Cell(string text)
    {
        // 引号只解决 CSV 分隔问题；还要防止电子表格忽略前导空白后执行公式。
        var i = 0;
        while (i < text.Length && (char.IsWhiteSpace(text[i]) || char.IsControl(text[i]) || text[i] == '\uFEFF'))
            i++;
        if (text.AsSpan(0, i).ContainsAny('\t', '\r', '\n')
            || (i < text.Length && text[i] is '=' or '+' or '-' or '@' or '＝' or '＋' or '－' or '＠'))
            text = "'" + text;
        return "\"" + text.Replace("\"", "\"\"") + "\"";
    }
}
