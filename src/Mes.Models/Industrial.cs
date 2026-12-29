using SqlSugar;

namespace Mes.Models;

public static class Industrial
{
    public const string Hz = "HZ8706-485", Plc = "ModbusRTU-PLC";
    public const string Collect = "mes:iot:collect", Configure = "mes:iot:configure",
        StartStop = "mes:iot:run", Control = "mes:iot:plc", Write = "mes:iot:write",
        Report = "mes:iot:report", Export = "mes:iot:export", Elevate = "mes:auth:elevate";

    public static List<DevicePoint> HzPoints() =>
    [
        new() { Code = "Temperature", Address = 1, Unit = "℃", Type = "Int16", Scale = 0.1m },
        new() { Code = "Humidity", Address = 2, Unit = "%RH", Scale = 0.1m }
    ];
}

public sealed record DeviceConfig
{
    public string Code { get; init; } = "";
    public string Driver { get; init; } = Industrial.Hz;
    public string Port { get; init; } = "COM1";
    public int Baud { get; init; } = 9600;
    public string Parity { get; init; } = "None";
    public int StopBits { get; init; } = 1;
    public int Station { get; init; } = 1;
    public int IntervalSeconds { get; init; } = 10;
    public bool Enabled { get; init; }
    public long Version { get; init; }
    public List<DevicePoint> Points { get; init; } = Industrial.HzPoints();
}

public sealed record DevicePoint
{
    public string Code { get; set; } = "";
    public int Address { get; set; }
    public string Type { get; set; } = "UInt16";
    public decimal Scale { get; set; } = 1m;
    public string Unit { get; set; } = "";
    public bool Writable { get; set; }
    public decimal? Min { get; set; }
    public decimal? Max { get; set; }
}

[SugarTable("Mes_IotSample")]
public sealed record DeviceSample
{
    [SugarColumn(IsPrimaryKey = true)]
    public Guid Id { get; init; } = Guid.NewGuid();
    public string DeviceCode { get; init; } = "";
    public string PointCode { get; init; } = "";
    public string Unit { get; init; } = "";
    public DateTime SampleUtc { get; init; } = DateTime.UtcNow;
    public decimal? Value { get; init; }
    public string Quality { get; init; } = "Good";
}

[SugarTable("Mes_IotDevice")]
public sealed class DeviceRow
{
    [SugarColumn(IsPrimaryKey = true)]
    public string Code { get; set; } = "";
    public long Version { get; set; }
    public string ConfigJson { get; set; } = "";
}

[SugarTable("Mes_IotCommand")]
public sealed class DeviceCommand
{
    [SugarColumn(IsPrimaryKey = true)]
    public Guid Id { get; set; }
    public string DeviceCode { get; set; } = "";
    public string PointCode { get; set; } = "";
    public long Version { get; set; }
    public string OperatorName { get; set; } = "";
    public string AuthorizerName { get; set; } = "";
    public decimal Target { get; set; }
    public decimal? Actual { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public string Result { get; set; } = "结果未知";
}

public sealed record DeviceState(DeviceConfig Config, List<DeviceSample> Samples, DateTime? LastGoodUtc, string Message);
public sealed record IndustrialStatus(List<DeviceState> Devices, int Pending, string Warning);
public sealed record Credentials(string Account, string Password);
public sealed record DeviceAction(string Code, long Version);
public sealed record RunRequest(string Code, long Version, bool Enabled);
public sealed record PlcRequest(Guid Id, string Code, long Version, string Point, decimal Value, Credentials Approver);
public sealed record PlcResult(string Result, decimal? Actual);
