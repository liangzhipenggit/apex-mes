-- 已有 MES 库升级：按权限码定位目录，仅对本次新增的权限授予管理员，重跑不覆盖后续授权。
SET XACT_ABORT ON;
BEGIN TRANSACTION;

DECLARE @Added TABLE (Id BIGINT PRIMARY KEY);
DECLARE @Parent BIGINT = (
    SELECT Id FROM dbo.Sys_Permission WHERE PermCode=N'mes:report' AND PermType=1 AND IsDeleted=0
);
IF @Parent IS NULL
    THROW 50001, N'找不到集成应用目录 mes:report，请先确认目标 MES 数据库。', 1;

IF NOT EXISTS (SELECT 1 FROM dbo.Sys_Permission WHERE PermCode=N'mes:support:view' AND IsDeleted=0)
    INSERT dbo.Sys_Permission (ParentId, PermName, PermCode, PermType, FormKey, Sort)
    OUTPUT inserted.Id INTO @Added
    VALUES (@Parent, N'远程支持', N'mes:support:view', 2, N'Mes.RemoteSupport', 30);

DECLARE @Menu BIGINT = (
    SELECT Id FROM dbo.Sys_Permission
    WHERE PermCode=N'mes:support:view' AND PermType=2 AND FormKey=N'Mes.RemoteSupport' AND IsDeleted=0
);
IF @Menu IS NULL
    THROW 50002, N'远程支持权限码已被其他功能使用。', 1;

INSERT dbo.Sys_Permission (ParentId, PermName, PermCode, PermType, Sort)
OUTPUT inserted.Id INTO @Added
SELECT @Menu, s.Title, s.Code, 3, s.Sort
FROM (VALUES (N'连接远程桌面', N'mes:support:rdp', 10),
             (N'打开快速助手', N'mes:support:assist', 20)) s(Title, Code, Sort)
WHERE NOT EXISTS (SELECT 1 FROM dbo.Sys_Permission p WHERE p.PermCode=s.Code AND p.IsDeleted=0);

INSERT dbo.Sys_RolePermission (RoleId, PermissionId)
SELECT r.Id, p.Id FROM dbo.Sys_Role r CROSS JOIN @Added p
WHERE r.RoleCode=N'admin' AND r.IsDeleted=0;

COMMIT TRANSACTION;
