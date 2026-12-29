/* 已有 MES 库升级，可重复执行。全新库直接执行 init.sql。 */
SET XACT_ABORT ON;
BEGIN TRANSACTION;

IF OBJECT_ID(N'dbo.Mes_LabelTemplate', N'U') IS NULL
    CREATE TABLE dbo.Mes_LabelTemplate (
        Id            BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        Name          NVARCHAR(100) NOT NULL,
        Revision      INT           NOT NULL,
        Version       INT           NOT NULL,
        Enabled       BIT           NOT NULL,
        DraftJson     NVARCHAR(MAX) NOT NULL,
        PublishedJson NVARCHAR(MAX) NULL,
        CreateTime    DATETIME2     NOT NULL CONSTRAINT DF_Mes_LabelTemplate_CreateTime DEFAULT (SYSDATETIME()),
        CreateUserId  BIGINT        NULL,
        UpdateTime    DATETIME2     NULL,
        UpdateUserId  BIGINT        NULL,
        IsDeleted     BIT           NOT NULL CONSTRAINT DF_Mes_LabelTemplate_IsDeleted DEFAULT (0)
    );

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.Mes_LabelTemplate')
               AND name = N'UX_Mes_LabelTemplate_Name')
    CREATE UNIQUE INDEX UX_Mes_LabelTemplate_Name ON dbo.Mes_LabelTemplate(Name) WHERE IsDeleted = 0;

-- 兼容尚未执行过 business.sql 的早期库。
IF OBJECT_ID(N'dbo.Mes_LabelPrint', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.Mes_LabelPrint (
        Id            BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        MaterialCode  NVARCHAR(64)  NOT NULL,
        BatchNo       NVARCHAR(64)  NULL,
        Barcode       NVARCHAR(128) NOT NULL,
        Copies        INT           NOT NULL CONSTRAINT DF_Mes_LabelPrint_Copies DEFAULT (1),
        Engine        NVARCHAR(32)  NOT NULL,
        IsPreview     BIT           NOT NULL CONSTRAINT DF_Mes_LabelPrint_IsPreview DEFAULT (0),
        TemplatePath  NVARCHAR(260) NULL,
        PrinterName   NVARCHAR(128) NULL,
        Success       BIT           NOT NULL,
        Message       NVARCHAR(500) NULL,
        CreateTime    DATETIME2     NOT NULL CONSTRAINT DF_Mes_LabelPrint_CreateTime DEFAULT (SYSDATETIME()),
        CreateUserId  BIGINT        NULL,
        UpdateTime    DATETIME2     NULL,
        UpdateUserId  BIGINT        NULL,
        IsDeleted     BIT           NOT NULL CONSTRAINT DF_Mes_LabelPrint_IsDeleted DEFAULT (0)
    );
    CREATE INDEX IX_Mes_LabelPrint_Barcode ON dbo.Mes_LabelPrint(Barcode) WHERE IsDeleted = 0;
    CREATE INDEX IX_Mes_LabelPrint_MaterialCode ON dbo.Mes_LabelPrint(MaterialCode) WHERE IsDeleted = 0;
END;

IF COL_LENGTH(N'dbo.Mes_LabelPrint', N'TemplateId') IS NULL
    ALTER TABLE dbo.Mes_LabelPrint ADD TemplateId BIGINT NULL;
IF COL_LENGTH(N'dbo.Mes_LabelPrint', N'TemplateName') IS NULL
    ALTER TABLE dbo.Mes_LabelPrint ADD TemplateName NVARCHAR(100) NULL;
IF COL_LENGTH(N'dbo.Mes_LabelPrint', N'TemplateVersion') IS NULL
    ALTER TABLE dbo.Mes_LabelPrint ADD TemplateVersion INT NULL;
IF COL_LENGTH(N'dbo.Mes_LabelPrint', N'OperatorName') IS NULL
    ALTER TABLE dbo.Mes_LabelPrint ADD OperatorName NVARCHAR(64) NULL;
IF COL_LENGTH(N'dbo.Mes_LabelPrint', N'Status') IS NULL
    ALTER TABLE dbo.Mes_LabelPrint ADD Status NVARCHAR(32) NULL;
IF COL_LENGTH(N'dbo.Mes_LabelPrint', N'SnapshotJson') IS NULL
    ALTER TABLE dbo.Mes_LabelPrint ADD SnapshotJson NVARCHAR(MAX) NULL;
IF COL_LENGTH(N'dbo.Mes_LabelPrint', N'OriginalId') IS NULL
    ALTER TABLE dbo.Mes_LabelPrint ADD OriginalId BIGINT NULL;
IF COL_LENGTH(N'dbo.Mes_LabelPrint', N'ReprintReason') IS NULL
    ALTER TABLE dbo.Mes_LabelPrint ADD ReprintReason NVARCHAR(300) NULL;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.Mes_LabelPrint')
               AND name = N'IX_Mes_LabelPrint_CreateTime')
    CREATE INDEX IX_Mes_LabelPrint_CreateTime ON dbo.Mes_LabelPrint(CreateTime);

-- 按目录、菜单、按钮的顺序补齐节点，父级 ID 取自目标库。
DECLARE @Seed TABLE (
    ParentCode NVARCHAR(64) NULL,
    PermName   NVARCHAR(64) NOT NULL,
    PermCode   NVARCHAR(64) PRIMARY KEY,
    PermType   INT NOT NULL,
    FormKey    NVARCHAR(64) NULL,
    Sort       INT NOT NULL
);
INSERT INTO @Seed (ParentCode, PermName, PermCode, PermType, FormKey, Sort) VALUES
(NULL, N'标签管理', N'mes:label', 1, NULL, 50),
(N'mes:label', N'标签模板设计', N'mes:label:design', 2, N'Mes.LabelDesigner', 10),
(N'mes:label:design', N'发布模板', N'mes:label:publish', 3, NULL, 10),
(N'mes:label', N'标签打印', N'mes:label:print', 2, N'Mes.LabelPrint', 20),
(N'mes:label:print', N'打印机配置', N'mes:label:configure', 3, NULL, 10),
(N'mes:label', N'打印日志', N'mes:label:logs', 2, N'Mes.LabelLogs', 30),
(N'mes:label:logs', N'重打标签', N'mes:label:reprint', 3, NULL, 10);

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

-- 只移动既有标签打印菜单，沿用其 ID 和全部角色授权。
UPDATE p SET ParentId = d.Id
FROM dbo.Sys_Permission p
JOIN dbo.Sys_Permission d ON d.PermCode = N'mes:label' AND d.IsDeleted = 0
WHERE p.PermCode = N'mes:label:print' AND p.IsDeleted = 0 AND p.ParentId <> d.Id;

-- 只对本次新建的节点授权，重跑不恢复管理员已撤销的权限。
INSERT INTO dbo.Sys_RolePermission (RoleId, PermissionId)
SELECT r.Id, a.Id FROM dbo.Sys_Role r CROSS JOIN @Added a
WHERE r.RoleCode = N'admin' AND r.IsDeleted = 0;

COMMIT TRANSACTION;
