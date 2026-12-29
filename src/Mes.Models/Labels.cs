using System.ComponentModel;
using System.Text.Json;
using SqlSugar;

namespace Mes.Models;

public static class LabelPermissions
{
    public const string Design = "mes:label:design", Publish = "mes:label:publish",
        Print = "mes:label:print", Configure = "mes:label:configure",
        Logs = "mes:label:logs", Reprint = "mes:label:reprint";
}

public enum LabelKind { Text, Code128, Qr, Image, Line, Rectangle }

public sealed class LabelElement
{
    [DisplayName("类型"), ReadOnly(true)] public LabelKind Kind { get; set; }
    [DisplayName("左 (mm)")] public float X { get; set; }
    [DisplayName("上 (mm)")] public float Y { get; set; }
    [DisplayName("宽 (mm)")] public float Width { get; set; } = 20;
    [DisplayName("高 (mm)")] public float Height { get; set; } = 6;
    [DisplayName("内容"), Description("支持 {MaterialCode} 等字段占位符")]
    public string Text { get; set; } = "";
    [DisplayName("字体")] public string FontName { get; set; } = "Microsoft YaHei";
    [DisplayName("字号 (pt)")] public float FontSize { get; set; } = 10;
    [DisplayName("粗体")] public bool Bold { get; set; }
    [DisplayName("线宽 (mm)")] public float Stroke { get; set; } = 0.3f;
    [Browsable(false)] public byte[]? ImageBytes { get; set; }
}

public sealed class LabelField
{
    public string Key { get; set; } = "";
    public string Caption { get; set; } = "";
    public bool Required { get; set; }
    public string DefaultValue { get; set; } = "";
    public bool Scan { get; set; }
}

public sealed class LabelDesign
{
    public string Name { get; set; } = "物料标签";
    public float Width { get; set; } = 80;
    public float Height { get; set; } = 50;
    public List<LabelField> Fields { get; set; } = [];
    public List<LabelElement> Elements { get; set; } = [];

    public static LabelDesign Example() => new()
    {
        Fields =
        [
            new() { Key = "MaterialCode", Caption = "物料编码", Required = true },
            new() { Key = "BatchNo", Caption = "批次" },
            new() { Key = "Barcode", Caption = "条码", Required = true, Scan = true },
            new() { Key = "Date", Caption = "日期", DefaultValue = "{Today}" }
        ],
        Elements =
        [
            new() { Kind = LabelKind.Rectangle, X = 2, Y = 2, Width = 76, Height = 46 },
            new() { Text = "物料：{MaterialCode}", X = 5, Y = 4, Width = 48, Height = 7, Bold = true, FontSize = 11 },
            new() { Text = "批次：{BatchNo}", X = 5, Y = 12, Width = 48 },
            new() { Text = "日期：{Date}", X = 5, Y = 19, Width = 48 },
            new() { Kind = LabelKind.Qr, Text = "{Barcode}", X = 54, Y = 4, Width = 21, Height = 21 },
            new() { Kind = LabelKind.Line, X = 4, Y = 26, Width = 72, Height = 0.5f },
            new() { Kind = LabelKind.Code128, Text = "{Barcode}", X = 5, Y = 28, Width = 70, Height = 12 },
            new() { Text = "{Barcode}", X = 5, Y = 41, Width = 70, Height = 6, FontSize = 9 }
        ]
    };

    public Dictionary<string, string> Defaults(bool sample = false) => Fields.ToDictionary(f => f.Key, f =>
        f.DefaultValue == "{Today}" ? DateTime.Today.ToString("yyyy-MM-dd") :
        !sample || f.DefaultValue.Length > 0 ? f.DefaultValue :
        f.Key switch { "MaterialCode" => "MAT-001", "BatchNo" => "B001", _ => "12345678" });
}

[SugarTable("Mes_LabelTemplate")]
public sealed class LabelTemplate : BaseEntity
{
    public string Name { get; set; } = "";
    public int Revision { get; set; }
    public int Version { get; set; }
    public bool Enabled { get; set; }
    public string DraftJson { get; set; } = "";
    public string? PublishedJson { get; set; }

    public LabelDesign Load(bool published = false) =>
        JsonSerializer.Deserialize<LabelDesign>((published ? PublishedJson : DraftJson)
            ?? throw new InvalidOperationException("模板未发布。")) ?? throw new InvalidDataException("无效的标签模板。");
    public override string ToString() => $"{Name} · {(Version == 0 ? "草稿" : $"v{Version}")}{(Version > 0 && !Enabled ? "（停用）" : "")}";
}

public enum LabelMode { TSPL, ZPL, USB }

public sealed record LabelPrinter
{
    public string Name { get; init; } = "";
    public LabelMode Mode { get; init; }
    public string Ip { get; init; } = "";
    public int Port { get; init; } = 9100;
    public int Dpi { get; init; } = 203;
    public float Gap { get; init; } = 2;
    public float OffsetX { get; init; }
    public float OffsetY { get; init; }
    public string Queue { get; init; } = "";
    public override string ToString() => $"{Name} · {Mode} · {Dpi} dpi";
}

public sealed record LabelSnapshot(LabelDesign Design, Dictionary<string, string> Values,
    LabelPrinter Printer, byte[] Png);

public sealed record LabelLogFilter(DateTime From, DateTime To, string Template = "", string Material = "",
    string Barcode = "", string Printer = "", string Status = "");

public sealed record LabelSubmission(string Status, string Message)
{
    public const string Submitted = "已提交", Failed = "失败", Unknown = "结果未知", Simulated = "模拟提交";
    public const string Preview = "预览", LegacySuccess = "旧版成功", LegacyFailure = "旧版失败";
}
