using System.Data;
using System.Data.Common;
using System.Text.Json;
using Mes.DAL;
using Mes.Models;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;

namespace Mes.BLL;

/// <summary>版本号对应草稿内容。发布只复制指定版本的快照，不改变草稿版本。</summary>
public sealed class DashboardStore(bool demo, string? demoDirectory = null)
{
    private readonly Lazy<string> _local = new(() => InitializeDemo(demoDirectory));

    private DbConnection Connection() => demo
        ? new SqliteConnection(_local.Value)
        : new SqlConnection(SqlSugarSetup.Db.CurrentConnectionConfig.ConnectionString);

    // 使用独立 SQLite 文件，利用单条写语句的原子事务保证跨实例的版本校验与写入不可分割。
    private static string InitializeDemo(string? directory)
    {
        directory ??= Path.Combine(Path.GetDirectoryName(LocalDbStore.FilePath)!, "Dashboards");
        Directory.CreateDirectory(directory);
        var options = new SqliteConnectionStringBuilder
        {
            DataSource = Path.GetFullPath(Path.Combine(directory, "dashboards.db")),
            Pooling = false
        };
        using var connection = new SqliteConnection(options.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS Mes_Dashboard (
                Id TEXT NOT NULL PRIMARY KEY,
                DraftName TEXT NOT NULL, DraftVersion INTEGER NOT NULL,
                DraftJson TEXT NOT NULL, UpdatedUtc TEXT NOT NULL,
                PublishedName TEXT, PublishedVersion INTEGER,
                PublishedJson TEXT, PublishedUtc TEXT
            );
            """;
        command.ExecuteNonQuery();
        return options.ToString();
    }

    public async Task<List<DashboardInfo>> ListAsync(bool drafts)
    {
        using var connection = Connection();
        using var command = connection.CreateCommand();
        command.CommandText = drafts
            ? """
              SELECT Id, DraftName, DraftVersion, UpdatedUtc, PublishedVersion
              FROM Mes_Dashboard ORDER BY UpdatedUtc DESC, Id
              """
            : """
              SELECT Id, PublishedName, PublishedVersion, PublishedUtc
              FROM Mes_Dashboard WHERE PublishedVersion IS NOT NULL ORDER BY PublishedUtc DESC, Id
              """;
        await connection.OpenAsync().ConfigureAwait(false);
        using var reader = await command.ExecuteReaderAsync().ConfigureAwait(false);
        var items = new List<DashboardInfo>();
        while (await reader.ReadAsync().ConfigureAwait(false))
            items.Add(new DashboardInfo(reader.GetGuid(0), reader.GetString(1), reader.GetInt32(2),
                !drafts || !reader.IsDBNull(4), DateTime.SpecifyKind(reader.GetDateTime(3), DateTimeKind.Utc)));
        return items;
    }

    public async Task<DashboardDocument> LoadAsync(Guid id, bool draft)
    {
        using var connection = Connection();
        using var command = connection.CreateCommand();
        command.CommandText = draft
            ? "SELECT DraftVersion, DraftJson FROM Mes_Dashboard WHERE Id = @id"
            : "SELECT PublishedVersion, PublishedJson FROM Mes_Dashboard WHERE Id = @id AND PublishedVersion IS NOT NULL";
        Add(command, "@id", DbType.Guid, id);
        await connection.OpenAsync().ConfigureAwait(false);
        using var reader = await command.ExecuteReaderAsync().ConfigureAwait(false);
        if (!await reader.ReadAsync().ConfigureAwait(false)) throw Missing();
        var layout = JsonSerializer.Deserialize<DashboardLayout>(reader.GetString(1))
            ?? throw new InvalidDataException("报表布局为空。");
        return new DashboardDocument(id, reader.GetInt32(0), layout);
    }

    public async Task<DashboardDocument> SaveAsync(DashboardDocument document)
    {
        var create = document.Id == Guid.Empty;
        if ((create && document.Version != 0) || document.Version == int.MaxValue) throw Conflict();
        var id = create ? Guid.NewGuid() : document.Id;
        using var connection = Connection();
        using var command = connection.CreateCommand();
        command.CommandText = create
            ? """
              INSERT INTO Mes_Dashboard (Id, DraftName, DraftVersion, DraftJson, UpdatedUtc)
              VALUES (@id, @name, 1, @json, @utc)
              """
            : """
              UPDATE Mes_Dashboard SET DraftName = @name, DraftVersion = DraftVersion + 1,
                  DraftJson = @json, UpdatedUtc = @utc
              WHERE Id = @id AND DraftVersion = @version
              """;
        Add(command, "@id", DbType.Guid, id);
        Add(command, "@name", DbType.String, document.Layout.Name);
        Add(command, "@json", DbType.String, JsonSerializer.Serialize(document.Layout));
        Add(command, "@utc", DbType.DateTime2, DateTime.UtcNow);
        if (!create) Add(command, "@version", DbType.Int32, document.Version);
        await WriteAsync(connection, command, id).ConfigureAwait(false);
        return document with { Id = id, Version = document.Version + 1 };
    }

    public async Task SetPublishedAsync(Guid id, int version, bool publish)
    {
        using var connection = Connection();
        using var command = connection.CreateCommand();
        command.CommandText = publish
            ? """
              UPDATE Mes_Dashboard SET PublishedName = DraftName, PublishedVersion = DraftVersion,
                  PublishedJson = DraftJson, PublishedUtc = @utc
              WHERE Id = @id AND DraftVersion = @version
              """
            : """
              UPDATE Mes_Dashboard SET PublishedName = NULL, PublishedVersion = NULL,
                  PublishedJson = NULL, PublishedUtc = NULL
              WHERE Id = @id AND DraftVersion = @version
              """;
        Add(command, "@id", DbType.Guid, id);
        Add(command, "@version", DbType.Int32, version);
        if (publish) Add(command, "@utc", DbType.DateTime2, DateTime.UtcNow);
        await WriteAsync(connection, command, id).ConfigureAwait(false);
    }

    private static async Task WriteAsync(DbConnection connection, DbCommand command, Guid id)
    {
        await connection.OpenAsync().ConfigureAwait(false);
        // SQL Server 即使启用了 NOCOUNT 也要准确识别版本冲突。
        command.CommandText += connection is SqlConnection ? "; SELECT @@ROWCOUNT;" : "; SELECT changes();";
        if (Convert.ToInt32(await command.ExecuteScalarAsync().ConfigureAwait(false)) == 1) return;

        // 仅在条件更新未命中时区分不存在与版本冲突，不做先查再写。
        using var check = connection.CreateCommand();
        check.CommandText = "SELECT 1 FROM Mes_Dashboard WHERE Id = @id";
        Add(check, "@id", DbType.Guid, id);
        if (await check.ExecuteScalarAsync().ConfigureAwait(false) is null) throw Missing();
        throw Conflict();
    }

    private static void Add(DbCommand command, string name, DbType type, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.DbType = type;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }

    private static KeyNotFoundException Missing() => new("报表不存在或尚未发布、已停用。");
    private static InvalidOperationException Conflict() => new("报表版本已变化，请刷新后重试。");
}
