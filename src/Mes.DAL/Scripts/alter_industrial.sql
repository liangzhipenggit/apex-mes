/* 已有库增量升级：可重复执行。全新库直接执行 init.sql。 */
SET XACT_ABORT ON;
BEGIN TRANSACTION;

/* 工业互联：ConfigJson 保存含点位的完整设备配置。采样和指令重试沿用原 GUID。 */
IF OBJECT_ID(N'Mes_IotDevice', N'U') IS NULL
CREATE TABLE Mes_IotDevice (
    Code           NVARCHAR(64) NOT NULL PRIMARY KEY,
    Version        BIGINT       NOT NULL,
    ConfigJson     NVARCHAR(MAX) NOT NULL
);

IF OBJECT_ID(N'Mes_IotSample', N'U') IS NULL
CREATE TABLE Mes_IotSample (
    Id             UNIQUEIDENTIFIER NOT NULL PRIMARY KEY,
    DeviceCode     NVARCHAR(64)     NOT NULL,
    PointCode      NVARCHAR(64)     NOT NULL,
    Unit           NVARCHAR(32)     NOT NULL,
    SampleUtc      DATETIME2(3)     NOT NULL,
    [Value]        DECIMAL(24,6)    NULL,
    Quality        NVARCHAR(64)     NOT NULL
);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'Mes_IotSample')
               AND name = N'IX_Mes_IotSample_Device_Point_Time')
CREATE INDEX IX_Mes_IotSample_Device_Point_Time ON Mes_IotSample(DeviceCode, PointCode, SampleUtc);

IF OBJECT_ID(N'Mes_IotCommand', N'U') IS NULL
CREATE TABLE Mes_IotCommand (
    Id             UNIQUEIDENTIFIER NOT NULL PRIMARY KEY,
    DeviceCode     NVARCHAR(64)     NOT NULL,
    PointCode      NVARCHAR(64)     NOT NULL,
    Version        BIGINT           NOT NULL,
    OperatorName   NVARCHAR(64)     NOT NULL,
    AuthorizerName NVARCHAR(64)     NOT NULL,
    Target         DECIMAL(24,6)    NOT NULL,
    Actual         DECIMAL(24,6)    NULL,
    CreatedUtc     DATETIME2(3)     NOT NULL,
    Result         NVARCHAR(500)    NOT NULL
);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'Mes_IotCommand')
               AND name = N'IX_Mes_IotCommand_Device_Point_Time')
CREATE INDEX IX_Mes_IotCommand_Device_Point_Time ON Mes_IotCommand(DeviceCode, PointCode, CreatedUtc);

-- 按权限码定位父节点，使用库内自增 ID。临时授权沿用过站防错的 mes:auth:elevate。
DECLARE @Seed TABLE (
    ParentCode NVARCHAR(64) NULL,
    PermName   NVARCHAR(64) NOT NULL,
    PermCode   NVARCHAR(64) PRIMARY KEY,
    PermType   INT NOT NULL,
    FormKey    NVARCHAR(64) NULL,
    Sort       INT NOT NULL
);
INSERT INTO @Seed (ParentCode, PermName, PermCode, PermType, FormKey, Sort) VALUES
(NULL, N'工业互联', N'mes:iot', 1, NULL, 40),
(N'mes:iot', N'PLC 控制', N'mes:iot:plc', 2, N'IoT.Plc', 10),
(N'mes:iot:plc', N'写入 PLC', N'mes:iot:write', 3, NULL, 10),
(N'mes:iot', N'设备数据采集', N'mes:iot:collect', 2, N'IoT.Collect', 20),
(N'mes:iot:collect', N'设备配置', N'mes:iot:configure', 3, NULL, 10),
(N'mes:iot:collect', N'启停采集', N'mes:iot:run', 3, NULL, 20),
(N'mes:iot', N'报表数据读取', N'mes:iot:report', 2, N'IoT.Report', 30),
(N'mes:iot:report', N'导出报表', N'mes:iot:export', 3, NULL, 10);

DECLARE @PermType INT = 1;
WHILE @PermType <= 3
BEGIN
    INSERT INTO Sys_Permission (ParentId, PermName, PermCode, PermType, FormKey, Sort)
    SELECT ISNULL(parent.Id, 0), s.PermName, s.PermCode, s.PermType, s.FormKey, s.Sort
    FROM @Seed s
    LEFT JOIN Sys_Permission parent ON parent.PermCode = s.ParentCode AND parent.IsDeleted = 0
    WHERE s.PermType = @PermType
      AND NOT EXISTS (SELECT 1 FROM Sys_Permission p WHERE p.PermCode = s.PermCode AND p.IsDeleted = 0);
    SET @PermType += 1;
END;

INSERT INTO Sys_RolePermission (RoleId, PermissionId)
SELECT r.Id, p.Id
FROM @Seed s
JOIN Sys_Permission p ON p.PermCode = s.PermCode AND p.IsDeleted = 0
JOIN Sys_Role r ON r.RoleCode = N'admin' AND r.IsDeleted = 0
WHERE NOT EXISTS (
    SELECT 1 FROM Sys_RolePermission rp WHERE rp.RoleId = r.Id AND rp.PermissionId = p.Id
);

COMMIT TRANSACTION;
