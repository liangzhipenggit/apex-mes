using System.Drawing;
using System.Drawing.Imaging;
using Mes.Models;
using Mes.WinUI;
using ZXing;

internal static class RenderChecks
{
    public static void Run()
    {
        int[] resolutions = [203, 300, 600];
        foreach (int dpi in resolutions)
        {
            var design = LabelDesign.Example();
            var values = design.Defaults(sample: true);
            values["MaterialCode"] = "铜片-A1";
            values["Date"] = "2001-02-03";
            using var bitmap = LabelRenderer.Render(design, values, dpi);
            CheckCodes(bitmap, design, values["Barcode"], dpi);
            var snapshot = new LabelSnapshot(design, values, new LabelPrinter { Dpi = dpi }, Png(bitmap));
            // 重新排版必定失败；重打只依赖冻结图、码区和冻结字段。
            design.Elements[1].Text = "{不存在}";
            foreach (int target in resolutions)
            {
                using var restored = LabelRenderer.Restore(snapshot, target);
                CheckCodes(restored, design, values["Barcode"], target);
                if (target == dpi)
                {
                    var area = new Rectangle(Point.Empty, bitmap.Size);
                    Check(Pixels(restored, area).SequenceEqual(Pixels(bitmap, area)), "同 DPI 重打改变了快照像素");
                }
            }
            if (dpi != 203) continue;
            foreach (var code in design.Elements.Where(e => e.Kind is LabelKind.Qr or LabelKind.Code128))
            {
                using var damaged = new Bitmap(bitmap);
                using (var g = Graphics.FromImage(damaged))
                    g.FillRectangle(Brushes.White, Area(code, dpi));
                Reject(() => LabelRenderer.Restore(snapshot with { Png = Png(damaged) }, 300), $"漏检损坏的 {code.Kind}");
            }
        }

        CustomFieldsAndImage();
        Validation();
    }

    private static void CustomFieldsAndImage()
    {
        using var logo = new Bitmap(10, 10);
        using (var g = Graphics.FromImage(logo)) g.Clear(Color.DarkBlue);
        var design = new LabelDesign
        {
            Width = 63.5f, Height = 31.75f,
            Fields = [new() { Key = "Station", Required = true }],
            Elements =
            [
                new() { Text = "{Station} / A", X = 1, Y = 1, Width = 34, Height = 8 },
                new() { Kind = LabelKind.Image, ImageBytes = Png(logo), X = 1, Y = 10, Width = 8, Height = 8 },
                new() { Kind = LabelKind.Qr, Text = "{Station}", X = 36, Y = 2, Width = 26, Height = 26 }
            ]
        };
        var values = new Dictionary<string, string> { ["Station"] = "工位{B}" };
        using var bitmap = LabelRenderer.Render(design, values, 300);
        Check(bitmap.Size == new Size(750, 375), "毫米尺寸取整错误");
        CheckCodes(bitmap, design, values["Station"], 300);
        Check(bitmap.GetPixel(50, 150).ToArgb() == Color.Black.ToArgb(), "图片未转黑白");
        Check(Pixels(bitmap, Area(design.Elements[0], 300)).Contains((byte)0), "中英文文本未绘制");

        using var canvas = new Bitmap(100, 80);
        using (var graphics = Graphics.FromImage(canvas))
        {
            graphics.Clear(Color.White);
            LabelRenderer.DrawElement(graphics, design.Elements[2], values, 1);
        }
        Check(canvas.GetPixel(5, 5).ToArgb() == Color.White.ToArgb() &&
            Pixels(canvas, new Rectangle(36, 2, 26, 26)).Contains((byte)0), "小比例预览未使用绝对坐标");
    }

    private static void Validation()
    {
        void Invalid(Action<LabelDesign> edit, string name)
        {
            var design = LabelDesign.Example();
            var values = design.Defaults(sample: true);
            edit(design);
            Reject(() => LabelRenderer.Render(design, values, 203), name);
        }
        Invalid(d => d.Fields.Add(new() { Key = "Extra", Required = true }), "必填字段缺失");
        Invalid(d => d.Elements[1].Text = "{Unknown}", "引用未定义字段");
        Invalid(d => d.Elements[1].Text = "{MaterialCode", "占位符缺失右括号");
        Invalid(d => d.Elements[1].Width = 2, "文字被截断");
        Invalid(d => d.Elements[1].Height = 1, "文字高度不足");
        Invalid(d => d.Width = 200.01f, "纸张超宽");
        Invalid(d => d.Height = float.NaN, "无效纸张高度");
        Invalid(d => d.Elements[0].X = -0.01f, "负坐标");
        Invalid(d => d.Elements[0].Width = 78.01f, "毫米越界但像素未越界");
        Invalid(d => d.Elements[4].Width = 4, "二维码模块太小");
        Invalid(d => d.Elements[4].Text = new string('中', 2000), "二维码超出容量");
        Invalid(d => d.Elements[6].Text = "中文", "Code 128 不支持中文");
        Invalid(d => d.Elements[6].Width = 21, "Code 128 静区不足");
        Invalid(d => d.Elements[5].Y = 28, "线条覆盖码区");
    }

    private static void CheckCodes(Bitmap bitmap, LabelDesign design, string expected, int dpi)
    {
        Check(bitmap.Width == (int)Math.Round(design.Width * dpi / 25.4) &&
            bitmap.Height == (int)Math.Round(design.Height * dpi / 25.4), "重打物理尺寸不符");
        foreach (var e in design.Elements.Where(e => e.Kind is LabelKind.Qr or LabelKind.Code128))
        {
            var area = Area(e, dpi);
            var result = new BarcodeReaderGeneric().Decode(Pixels(bitmap, area), area.Width, area.Height,
                RGBLuminanceSource.BitmapFormat.Gray8);
            var format = e.Kind == LabelKind.Qr ? BarcodeFormat.QR_CODE : BarcodeFormat.CODE_128;
            Check(result?.BarcodeFormat == format && result.Text == expected, $"{dpi} DPI {e.Kind} 读回不一致");
        }
    }

    private static Rectangle Area(LabelElement e, int dpi)
    {
        int Dot(float mm) => (int)Math.Round(mm * dpi / 25.4);
        return Rectangle.FromLTRB(Dot(e.X), Dot(e.Y), Dot(e.X + e.Width), Dot(e.Y + e.Height));
    }

    private static byte[] Pixels(Bitmap bitmap, Rectangle area)
    {
        var bytes = new byte[area.Width * area.Height];
        int i = 0;
        for (int y = area.Top; y < area.Bottom; y++)
            for (int x = area.Left; x < area.Right; x++)
            {
                var pixel = bitmap.GetPixel(x, y);
                Check(pixel.ToArgb() is -1 or -16777216, "存在非黑白像素");
                bytes[i++] = pixel.R;
            }
        return bytes;
    }

    private static byte[] Png(Bitmap bitmap)
    {
        using var stream = new MemoryStream();
        bitmap.Save(stream, ImageFormat.Png);
        return stream.ToArray();
    }

    private static void Reject(Func<Bitmap> render, string name)
    {
        try { using var unexpected = render(); }
        catch (InvalidOperationException) { return; }
        throw new Exception($"标签校验未拒绝：{name}");
    }

    private static void Check(bool ok, string name)
    {
        if (!ok) throw new Exception(name);
    }
}
