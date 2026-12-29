using System.Text.Json;
using Mes.Models;
using Microsoft.Data.Sqlite;

namespace Mes.Collector;

/// <summary>采集先落本机；只有远端确认整批提交后才删除，重复提交由采样 Id 去重。</summary>
public sealed class LocalQueue : IDisposable
{
    private readonly SqliteConnection _db;
    private readonly int _capacity;
    private readonly object _sync = new();
    private int _count;
    private long _lost;
    private string _lastGap = "";

    public LocalQueue(string path, int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        _capacity = capacity;
        _db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        _db.Open();
        using var init = Command("""
            PRAGMA journal_mode=WAL;
            PRAGMA synchronous=FULL;
            CREATE TABLE IF NOT EXISTS settings (id INTEGER PRIMARY KEY, json TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS pending (seq INTEGER PRIMARY KEY AUTOINCREMENT, json TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS gaps (id INTEGER PRIMARY KEY, lost INTEGER NOT NULL, lastGap TEXT NOT NULL);
            INSERT OR IGNORE INTO gaps VALUES(1,0,'');
            """);
        init.ExecuteNonQuery();
        using var query = Command("SELECT (SELECT COUNT(*) FROM pending),lost,lastGap FROM gaps WHERE id=1");
        using var row = query.ExecuteReader();
        row.Read();
        _count = row.GetInt32(0);
        _lost = row.GetInt64(1);
        _lastGap = row.GetString(2);
    }

    private SqliteCommand Command(string sql, SqliteTransaction? tx = null)
        => new(sql, _db, tx);

    public List<DeviceConfig> Load()
    {
        lock (_sync)
        {
            using var query = Command("SELECT json FROM settings WHERE id=1");
            return query.ExecuteScalar() is string json ? JsonSerializer.Deserialize<List<DeviceConfig>>(json)! : [];
        }
    }

    public void Save(IEnumerable<DeviceConfig> configs)
    {
        lock (_sync)
        {
            using var cmd = Command("INSERT OR REPLACE INTO settings VALUES(1,$json)");
            cmd.Parameters.AddWithValue("$json", JsonSerializer.Serialize(configs));
            cmd.ExecuteNonQuery();
        }
    }

    public (int Count, string Warning) Status()
    {
        lock (_sync)
        {
            var text = _count >= _capacity * 0.9 ? $"缓存接近上限 {_count}/{_capacity}。" : "";
            if (_lost > 0) text += $"累计丢弃 {_lost} 条旧记录，最近缺口：{_lastGap}。";
            return (_count, text);
        }
    }

    public void Enqueue(List<DeviceSample> samples)
    {
        lock (_sync)
        {
            using var tx = _db.BeginTransaction();
            using var insert = Command("INSERT INTO pending(json) VALUES($data)", tx);
            var parameter = insert.Parameters.Add("$data", SqliteType.Text);
            foreach (var sample in samples)
            {
                parameter.Value = JsonSerializer.Serialize(sample);
                insert.ExecuteNonQuery();
            }
            var excess = Math.Max(0, _count + samples.Count - _capacity);
            var gap = _lastGap;
            if (excess > 0)
            {
                using var range = Command("""
                    SELECT MIN(json_extract(json,'$.SampleUtc')),MAX(json_extract(json,'$.SampleUtc'))
                    FROM (SELECT json FROM pending ORDER BY seq LIMIT $n)
                    """, tx);
                range.Parameters.AddWithValue("$n", excess);
                using (var reader = range.ExecuteReader())
                {
                    reader.Read();
                    gap = $"{reader.GetString(0)} 至 {reader.GetString(1)}";
                }
                using var trim = Command("""
                    DELETE FROM pending WHERE seq IN (SELECT seq FROM pending ORDER BY seq LIMIT $n);
                    UPDATE gaps SET lost=lost+$n,lastGap=$gap WHERE id=1;
                    """, tx);
                trim.Parameters.AddWithValue("$n", excess);
                trim.Parameters.AddWithValue("$gap", gap);
                trim.ExecuteNonQuery();
            }
            tx.Commit();
            _count += samples.Count - excess;
            _lost += excess;
            _lastGap = gap;
        }
    }

    // 仅由单个补传任务调用。网络请求期间不锁住采集端。
    public async Task<int> FlushAsync(Func<List<DeviceSample>, Task> upload)
    {
        var batch = new List<DeviceSample>();
        long last = 0;
        lock (_sync)
        {
            if (_count == 0) return 0;
            using var query = Command("SELECT seq,json FROM pending ORDER BY seq LIMIT 500");
            using var reader = query.ExecuteReader();
            while (reader.Read())
            {
                last = reader.GetInt64(0);
                batch.Add(JsonSerializer.Deserialize<DeviceSample>(reader.GetString(1))!);
            }
        }
        await upload(batch);
        lock (_sync)
        {
            using var delete = Command("DELETE FROM pending WHERE seq <= $last");
            delete.Parameters.AddWithValue("$last", last);
            _count -= delete.ExecuteNonQuery();
        }
        return batch.Count;
    }

    public void Dispose() => _db.Dispose();
}
