using System.Text.Json;
using System.Text.RegularExpressions;
using Mes.Common;
using Mes.DAL;
using Mes.Models;
using SqlSugar;

namespace Mes.BLL;

/// <summary>草稿与当前发布版分离。Revision 控制并发，Version 只在发布时增加。</summary>
public sealed class LabelService(bool demoMode, string? demoDirectory = null)
{
    private readonly Lazy<SqlSugarScope> _local = new(() => CreateLocalStore(demoDirectory));
    private ISqlSugarClient Db => demoMode ? _local.Value : SqlSugarSetup.Db;

    private static SqlSugarScope CreateLocalStore(string? directory)
    {
        directory ??= Path.GetDirectoryName(LocalDbStore.FilePath)!;
        Directory.CreateDirectory(directory);
        var connection = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(directory, "labels.db"), Pooling = false
        };
        var db = new SqlSugarScope(new ConnectionConfig
        {
            DbType = DbType.Sqlite, ConnectionString = connection.ToString(),
            IsAutoCloseConnection = true, InitKeyType = InitKeyType.Attribute
        });
        db.Ado.ExecuteCommand("""
            CREATE TABLE IF NOT EXISTS Mes_LabelTemplate (
              Id INTEGER PRIMARY KEY AUTOINCREMENT,Name TEXT COLLATE NOCASE NOT NULL UNIQUE,
              Revision INTEGER,Version INTEGER,Enabled INTEGER,DraftJson TEXT,PublishedJson TEXT,
              CreateTime DATETIME,CreateUserId INTEGER,UpdateTime DATETIME,UpdateUserId INTEGER,IsDeleted INTEGER DEFAULT 0);
            CREATE TABLE IF NOT EXISTS Mes_LabelPrint (
              Id INTEGER PRIMARY KEY AUTOINCREMENT,MaterialCode TEXT,BatchNo TEXT,Barcode TEXT,Copies INTEGER,
              Engine TEXT,IsPreview INTEGER,TemplatePath TEXT,PrinterName TEXT,Success INTEGER,Message TEXT,
              TemplateId INTEGER,TemplateName TEXT,TemplateVersion INTEGER,OperatorName TEXT,Status TEXT,
              SnapshotJson TEXT,OriginalId INTEGER,ReprintReason TEXT,
              CreateTime DATETIME,CreateUserId INTEGER,UpdateTime DATETIME,UpdateUserId INTEGER,IsDeleted INTEGER DEFAULT 0);
            """);
        return db;
    }

    private static void Require(params string[] permissions)
    {
        if (!AppSession.IsAuthenticated || !permissions.All(AppSession.HasPermission))
            throw new UnauthorizedAccessException("当前账号没有此标签操作权限。");
    }

    public async Task<List<LabelTemplate>> ListAsync(bool publishedOnly = false)
    {
        Require(publishedOnly ? LabelPermissions.Print : LabelPermissions.Design);
        var items = await Db.Queryable<LabelTemplate>().Where(t => !t.IsDeleted)
            .WhereIF(publishedOnly, t => t.Enabled && t.Version > 0 && t.PublishedJson != null)
            .OrderBy(t => t.Name).ToListAsync();
        if (publishedOnly)
            foreach (var item in items)
            {
                item.Name = item.Load(true).Name;
                item.DraftJson = "";
            }
        return items;
    }

    public async Task<LabelTemplate> SaveAsync(long id, int revision, LabelDesign design, bool publish)
    {
        Require(LabelPermissions.Design);
        if (publish) Require(LabelPermissions.Publish);
        design.Name = design.Name.Trim();
        if (design.Name.Length is 0 or > 100) throw new ArgumentException("模板名称应为 1–100 个字符。");
        if (!float.IsFinite(design.Width) || !float.IsFinite(design.Height) ||
            design.Width is <= 0 or > 200 || design.Height is <= 0 or > 200)
            throw new ArgumentException("标签宽高必须大于 0 且不超过 200 mm。");
        if (publish && design.Elements.Count == 0) throw new ArgumentException("不能发布空白模板。");
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in design.Fields)
        {
            if (!Regex.IsMatch(field.Key, @"\A[A-Za-z_][A-Za-z0-9_]{0,63}\z") || !keys.Add(field.Key))
                throw new ArgumentException($"字段 {field.Key} 重复或无效，请使用英文字母、数字及下划线，不能以数字开头。");
        }
        var json = JsonSerializer.Serialize(design);
        if (json.Length > 8 * 1024 * 1024) throw new ArgumentException("模板过大，请压缩图片后再保存。");
        var entity = id == 0 && revision == 0 ? new LabelTemplate { CreateUserId = AppSession.UserId }
            : await CurrentAsync(id, revision);
        if (await Db.Queryable<LabelTemplate>().AnyAsync(t => !t.IsDeleted && t.Name == design.Name && t.Id != id))
            throw new ArgumentException("已存在同名标签，请更换名称。");
        entity.Name = design.Name;
        entity.DraftJson = json;
        if (publish)
        {
            entity.PublishedJson = json;
            entity.Version++;
            entity.Enabled = true;
        }
        await PersistAsync(entity);
        return entity;
    }

    public async Task<LabelTemplate> DisableAsync(long id, int revision)
    {
        Require(LabelPermissions.Design, LabelPermissions.Publish);
        var entity = await CurrentAsync(id, revision);
        entity.Enabled = false;
        await PersistAsync(entity);
        return entity;
    }

    private async Task<LabelTemplate> CurrentAsync(long id, int revision) =>
        await Db.Queryable<LabelTemplate>().Where(t => t.Id == id && !t.IsDeleted && t.Revision == revision)
            .FirstAsync() ?? throw Conflict();

    private static InvalidOperationException Conflict() => new("模板已被修改或停用，请刷新后重新确认。");

    private async Task PersistAsync(LabelTemplate template)
    {
        var previous = template.Revision++;
        template.UpdateTime = DateTime.Now;
        template.UpdateUserId = AppSession.UserId;
        if (template.Id == 0)
        {
            template.Id = await Db.Insertable(template).ExecuteReturnBigIdentityAsync();
            return;
        }
        var id = template.Id;
        var affected = await Db.Updateable<LabelTemplate>().SetColumns(t => new LabelTemplate
        {
            Name = template.Name, Revision = template.Revision, Version = template.Version,
            Enabled = template.Enabled, DraftJson = template.DraftJson, PublishedJson = template.PublishedJson,
            UpdateTime = template.UpdateTime, UpdateUserId = template.UpdateUserId
        }).Where(t => t.Id == id && t.Revision == previous && !t.IsDeleted).ExecuteCommandAsync();
        if (affected != 1) throw Conflict();
    }

    public async Task<PageResult<LabelPrintLog>> LogsAsync(LabelLogFilter f, int page, int size = 30)
    {
        Require(LabelPermissions.Logs);
        if (f.From >= f.To || page < 1 || size is < 1 or > 200)
            throw new ArgumentException("日期范围或页码无效。");
        RefAsync<int> total = 0;
        var query = Db.Queryable<LabelPrintLog>().Where(l => !l.IsDeleted && l.CreateTime >= f.From && l.CreateTime < f.To)
            .WhereIF(f.Template.Length > 0, l => l.TemplateName!.Contains(f.Template) || l.TemplatePath!.Contains(f.Template))
            .WhereIF(f.Material.Length > 0, l => l.MaterialCode.Contains(f.Material))
            .WhereIF(f.Barcode.Length > 0, l => l.Barcode.Contains(f.Barcode))
            .WhereIF(f.Printer.Length > 0, l => l.PrinterName!.Contains(f.Printer));
        // 升级前仅记录 IsPreview 和 Success，保留旧语义，不把它们当成新任务的提交结果。
        query = f.Status switch
        {
            "" => query,
            LabelSubmission.Preview => query.Where(l => l.IsPreview),
            LabelSubmission.LegacySuccess => query.Where(l => l.Status == null && !l.IsPreview && l.Success),
            LabelSubmission.LegacyFailure => query.Where(l => l.Status == null && !l.IsPreview && !l.Success),
            _ => query.Where(l => l.Status == f.Status)
        };
        var items = await query.OrderByDescending(l => l.Id).IgnoreColumns(l => l.SnapshotJson)
            .ToPageListAsync(page, size, total);
        foreach (var item in items) SetLegacyStatus(item);
        return new(items, total);
    }

    private static void SetLegacyStatus(LabelPrintLog log) =>
        log.Status ??= log.IsPreview ? LabelSubmission.Preview :
            log.Success ? LabelSubmission.LegacySuccess : LabelSubmission.LegacyFailure;

    public async Task<LabelPrintLog> DetailAsync(long id)
    {
        Require(LabelPermissions.Logs);
        var log = await Db.Queryable<LabelPrintLog>().Where(l => l.Id == id && !l.IsDeleted).FirstAsync()
            ?? throw new InvalidOperationException("未找到打印记录。");
        SetLegacyStatus(log);
        return log;
    }

    public static LabelSnapshot Snapshot(LabelPrintLog log)
    {
        if (log.IsPreview || string.IsNullOrEmpty(log.SnapshotJson))
            throw new InvalidOperationException("旧版或预览记录没有可重打的标签快照。");
        return JsonSerializer.Deserialize<LabelSnapshot>(log.SnapshotJson)
            ?? throw new InvalidDataException("标签快照无效。");
    }

    // 先提交不可变的打印内容，再调用输出通道。进程意外退出时保留“结果未知”，禁止自动补打。
    public async Task<LabelSubmission> SubmitAsync(long templateId, int version, LabelSnapshot snapshot,
        int copies, Func<Task<LabelSubmission>> send, long? originalId = null, string? reason = null)
    {
        Require(LabelPermissions.Print);
        if (copies is < 1 or > 999 || snapshot.Png.Length == 0)
            throw new ArgumentException("请检查预览和打印份数。");
        var actor = AppSession.UserId;
        var username = AppSession.UserName;
        if (originalId.HasValue)
        {
            Require(LabelPermissions.Logs, LabelPermissions.Reprint);
            reason = reason?.Trim();
            if (string.IsNullOrEmpty(reason) || reason.Length > 300) throw new ArgumentException("请填写 1–300 字的重打原因。");
            var original = await DetailAsync(originalId.Value);
            var frozen = Snapshot(original);
            if (original.TemplateId != templateId || original.TemplateVersion != version ||
                JsonSerializer.Serialize(frozen.Design) != JsonSerializer.Serialize(snapshot.Design) ||
                !frozen.Values.OrderBy(p => p.Key).SequenceEqual(snapshot.Values.OrderBy(p => p.Key)))
                throw new InvalidOperationException("重打内容与原标签不一致。");
            originalId = original.OriginalId ?? original.Id;
        }
        else
        {
            var current = await Db.Queryable<LabelTemplate>()
                .Where(t => !t.IsDeleted && t.Id == templateId && t.Version == version && t.Enabled).FirstAsync();
            if (current == null || current.PublishedJson != JsonSerializer.Serialize(snapshot.Design)) throw Conflict();
        }
        if (actor != AppSession.UserId) throw new UnauthorizedAccessException("登录会话已变更。");
        string Field(string key, int max)
        {
            var value = snapshot.Values.GetValueOrDefault(key) ?? "";
            return value.Length <= max ? value : throw new ArgumentException($"{key} 不能超过 {max} 个字符。");
        }
        var log = new LabelPrintLog
        {
            TemplateId = templateId, TemplateName = snapshot.Design.Name, TemplateVersion = version,
            PrinterName = snapshot.Printer.Name, Engine = snapshot.Printer.Mode.ToString(),
            Copies = copies, OperatorName = username, CreateUserId = actor,
            MaterialCode = Field("MaterialCode", 64), BatchNo = Field("BatchNo", 64), Barcode = Field("Barcode", 128),
            OriginalId = originalId, ReprintReason = reason, SnapshotJson = JsonSerializer.Serialize(snapshot),
            Status = LabelSubmission.Unknown, Message = "任务已记录，尚未确认提交结果。"
        };
        var id = await Db.Insertable(log).ExecuteReturnBigIdentityAsync();
        if (id <= 0) throw new InvalidOperationException("无法记录打印任务，未发送。");
        LabelSubmission result;
        try
        {
            if (actor != AppSession.UserId) result = new(LabelSubmission.Failed, "登录会话已变更，未发送。");
            else result = demoMode ? new(LabelSubmission.Simulated, "演示模式，未向真实设备发送。") : await send();
        }
        catch (Exception ex)
        {
            ErrorLog.Write(ex, $"标签打印任务 {id}");
            result = new(LabelSubmission.Unknown, "提交异常，请核对现场，切勿重复发送。");
        }
        try
        {
            var success = result.Status is LabelSubmission.Submitted or LabelSubmission.Simulated;
            var message = result.Message[..Math.Min(result.Message.Length, 500)];
            var now = DateTime.Now;
            var changed = await Db.Updateable<LabelPrintLog>().SetColumns(l => new LabelPrintLog
            {
                Success = success, Status = result.Status, Message = message, UpdateTime = now, UpdateUserId = actor
            }).Where(l => l.Id == id).ExecuteCommandAsync();
            if (changed != 1) throw new InvalidOperationException("未找到任务。");
        }
        catch (Exception ex)
        {
            ErrorLog.Write(ex, $"标签任务 {id} 状态更新失败：{result.Status}");
            return new(LabelSubmission.Unknown, $"任务 {id} 回写失败，通道返回：{result.Status}。请核实后再操作。");
        }
        return result;
    }
}
