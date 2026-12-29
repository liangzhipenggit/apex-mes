/* 已有 MES 库升级，可重复执行。全新库直接执行 init.sql。 */
SET XACT_ABORT ON;
BEGIN TRANSACTION;

IF OBJECT_ID(N'dbo.Mes_Dashboard', N'U') IS NULL
    CREATE TABLE dbo.Mes_Dashboard (
        Id               UNIQUEIDENTIFIER NOT NULL PRIMARY KEY,
        DraftName        NVARCHAR(256)    NOT NULL,
        DraftVersion     INT              NOT NULL,
        DraftJson        NVARCHAR(MAX)    NOT NULL,
        UpdatedUtc       DATETIME2        NOT NULL,
        PublishedName    NVARCHAR(256)    NULL,
        PublishedVersion INT              NULL,
        PublishedJson    NVARCHAR(MAX)    NULL,
        PublishedUtc     DATETIME2        NULL
    );

-- 按权限码挂接到实际父节点，保留集成应用下的 Power BI 菜单。
DECLARE @Seed TABLE (
    ParentCode NVARCHAR(64) NULL,
    PermName   NVARCHAR(64) NOT NULL,
    PermCode   NVARCHAR(64) PRIMARY KEY,
    PermType   INT NOT NULL,
    FormKey    NVARCHAR(64) NULL,
    Sort       INT NOT NULL
);
INSERT INTO @Seed (ParentCode, PermName, PermCode, PermType, FormKey, Sort) VALUES
(NULL, N'报表管理', N'mes:dashboard', 1, NULL, 60),
(N'mes:dashboard', N'报表设计', N'mes:dashboard:design', 2, N'Mes.DashboardDesigner', 10),
(N'mes:dashboard:design', N'发布与停用', N'mes:dashboard:publish', 3, NULL, 10),
(N'mes:dashboard', N'看板展示', N'mes:dashboard:view', 2, N'Mes.DashboardViewer', 20);

DECLARE @Added TABLE (Id BIGINT PRIMARY KEY);
DECLARE @PermType INT = 1;
WHILE @PermType <= 3
BEGIN
    INSERT INTO dbo.Sys_Permission (ParentId, PermName, PermCode, PermType, FormKey, Sort)
    OUTPUT inserted.Id INTO @Added
    SELECT ISNULL(parent.Id, 0), s.PermName, s.PermCode, s.PermType, s.FormKey, s.Sort
    FROM @Seed s
    LEFT JOIN dbo.Sys_Permission parent ON parent.PermCode = s.ParentCode AND parent.IsDeleted = 0
    WHERE s.PermType = @PermType
      AND NOT EXISTS (SELECT 1 FROM dbo.Sys_Permission p WHERE p.PermCode = s.PermCode AND p.IsDeleted = 0);
    SET @PermType += 1;
END;

-- 只授权本次新建的节点，重跑不恢复管理员已撤销的权限。
INSERT INTO dbo.Sys_RolePermission (RoleId, PermissionId)
SELECT r.Id, a.Id FROM dbo.Sys_Role r CROSS JOIN @Added a
WHERE r.RoleCode = N'admin' AND r.IsDeleted = 0;

COMMIT TRANSACTION;
