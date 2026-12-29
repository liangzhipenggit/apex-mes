using System.Text.Json;
using Mes.DAL;
using Mes.Models;
using SqlSugar;

namespace Mes.Collector;

public interface IIndustrialStore
{
    Task<List<DeviceConfig>> LoadAsync();
    Task SaveAsync(DeviceConfig config, string actor, DeviceCommand? command = null);
    Task CompleteAsync(DeviceCommand command);
    Task UploadAsync(List<DeviceSample> batch);
}

public sealed class IndustrialStore : IIndustrialStore
{
    public async Task<List<DeviceConfig>> LoadAsync()
    {
        using var db = SqlSugarSetup.Db.CopyNew();
        var rows = await db.Queryable<DeviceRow>().ToListAsync();
        return rows.Select(row =>
        {
            var config = JsonSerializer.Deserialize<DeviceConfig>(row.ConfigJson)!;
            if (row.Code != config.Code || row.Version != config.Version)
                throw new InvalidDataException("设备配置版本与记录不一致。");
            return config;
        }).ToList();
    }

    // 写入前先持久化请求和新版本。请求 Id 唯一，旧页面和重复提交均无法再次执行。
    public async Task SaveAsync(DeviceConfig config, string actor, DeviceCommand? command = null)
    {
        using var db = SqlSugarSetup.Db.CopyNew();
        var row = new DeviceRow
        {
            Code = config.Code, Version = config.Version, ConfigJson = JsonSerializer.Serialize(config)
        };
        await db.Ado.BeginTranAsync();
        try
        {
            var affected = row.Version == 1
                ? await db.Insertable(row).ExecuteCommandAsync()
                : await db.Ado.ExecuteCommandAsync("""
                    UPDATE dbo.Mes_IotDevice SET [Version]=@next,ConfigJson=@json
                    WHERE Code=@code AND [Version]=@previous
                    """, new SugarParameter("@next", row.Version), new SugarParameter("@json", row.ConfigJson) { Size = -1 },
                    new SugarParameter("@code", row.Code), new SugarParameter("@previous", row.Version - 1));
            if (affected != 1) throw new RequestRejected("设备版本冲突，需重新加载。");
            if (command != null)
                await db.Insertable(command).ExecuteCommandAsync();
            else
                await db.Insertable(new SysAuditLog
                {
                    Message = $"{actor} 更新设备 {config.Code}，版本 {config.Version}，启用={config.Enabled}"
                }).ExecuteCommandAsync();
            await db.Ado.CommitTranAsync();
        }
        catch
        {
            await db.Ado.RollbackTranAsync();
            throw;
        }
    }

    public async Task CompleteAsync(DeviceCommand command)
    {
        using var db = SqlSugarSetup.Db.CopyNew();
        if (await db.Updateable(command).UpdateColumns(x => new { x.Actual, x.Result }).ExecuteCommandAsync() != 1)
            throw new InvalidOperationException("未找到指令记录。");
    }

    public async Task UploadAsync(List<DeviceSample> batch)
    {
        using var db = SqlSugarSetup.Db.CopyNew();
        // 单条语句确认整批；崩溃发生在远端提交和本地删除之间时允许原批重放。
        await db.Ado.ExecuteCommandAsync("""
            INSERT dbo.Mes_IotSample (Id,DeviceCode,PointCode,Unit,SampleUtc,[Value],Quality)
            SELECT s.Id,s.DeviceCode,s.PointCode,s.Unit,s.SampleUtc,s.[Value],s.Quality
            FROM OPENJSON(@batch) WITH (
              Id uniqueidentifier,DeviceCode nvarchar(64),PointCode nvarchar(64),Unit nvarchar(32),
              SampleUtc datetime2(3),[Value] decimal(24,6),Quality nvarchar(64)
            ) s
            WHERE NOT EXISTS (SELECT 1 FROM dbo.Mes_IotSample WITH (UPDLOCK,HOLDLOCK) WHERE Id=s.Id)
            """, new SugarParameter("@batch", JsonSerializer.Serialize(batch)) { Size = -1 });
    }
}
