using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Mes.Models;

namespace Mes.WinUI;

public static class LabelRenderer
{
    public static Bitmap Render(LabelDesign design, IReadOnlyDictionary<string, string> values, int dpi)
    {
        var size = PaperSize(design, dpi);
        if (design.Elements.Count == 0) throw new InvalidOperationException("标签没有内容。");
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var field in design.Fields)
        {
            if (string.IsNullOrWhiteSpace(field.Key) || field.Key.IndexOfAny(['{', '}']) >= 0)
                throw new InvalidOperationException("字段名不能为空或包含花括号。");
            values.TryGetValue(field.Key, out var value);
            if (field.Required && string.IsNullOrWhiteSpace(value))
                throw new InvalidOperationException($"请填写必填字段：{field.Caption} ({field.Key})。");
            if (!fields.TryAdd(field.Key, value ?? ""))
                throw new InvalidOperationException($"字段名重复：{field.Key}。");
        }

        float scale = dpi / 25.4f;
        var boxes = design.Elements.Select(e => Bounds(e, scale, design)).ToArray();
        // 保留整个码区（包括静区）；包围它的外框只占用边线。
        for (int i = 0; i < boxes.Length; i++)
        {
            if (design.Elements[i].Kind is not (LabelKind.Code128 or LabelKind.Qr)) continue;
            for (int j = 0; j < boxes.Length; j++)
            {
                if (i == j || !boxes[i].IntersectsWith(boxes[j])) continue;
                var other = design.Elements[j];
                if (other.Kind == LabelKind.Rectangle)
                {
                    int stroke = Stroke(other, scale);
                    if (Rectangle.Inflate(boxes[j], -stroke, -stroke).Contains(boxes[i])) continue;
                }
                throw new InvalidOperationException("条码或二维码区域与其他元素重叠，请保留完整静区。");
            }
        }

        var bitmap = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppArgb);
        try
        {
            bitmap.SetResolution(dpi, dpi);
            using (var graphics = Graphics.FromImage(bitmap))
            {
                graphics.Clear(Color.White);
                graphics.PageUnit = GraphicsUnit.Pixel;
                graphics.TextRenderingHint = TextRenderingHint.SingleBitPerPixelGridFit;
                for (int i = 0; i < boxes.Length; i++)
                    Draw(graphics, design.Elements[i], fields, scale, boxes[i], preview: false);
            }
            Monochrome(bitmap);
            return bitmap;
        }
        catch { bitmap.Dispose(); throw; }
    }

    public static void DrawElement(Graphics graphics, LabelElement element,
        IReadOnlyDictionary<string, string> values, float pixelsPerMm)
    {
        if (!float.IsFinite(pixelsPerMm) || pixelsPerMm <= 0)
            throw new ArgumentOutOfRangeException(nameof(pixelsPerMm));
        var box = Bounds(element, pixelsPerMm, null);
        var state = graphics.Save();
        try
        {
            graphics.PageUnit = GraphicsUnit.Pixel;
            graphics.SetClip(box, CombineMode.Intersect);
            graphics.SmoothingMode = SmoothingMode.None;
            Draw(graphics, element, values, pixelsPerMm, box, preview: true);
        }
        finally { graphics.Restore(state); }
    }

    public static Bitmap Restore(LabelSnapshot snapshot, int dpi)
    {
        var size = PaperSize(snapshot.Design, dpi);
        var original = PaperSize(snapshot.Design, snapshot.Printer.Dpi);
        using var stream = new MemoryStream(snapshot.Png, writable: false);
        using var source = new Bitmap(stream);
        if (source.RawFormat.Guid != ImageFormat.Png.Guid || source.Size != original)
            throw new InvalidDataException("标签快照不是原尺寸的 PNG。");

        bool resize = dpi != snapshot.Printer.Dpi;
        var bitmap = resize
            ? new Bitmap(size.Width, size.Height, PixelFormat.Format32bppArgb)
            : source.Clone(new Rectangle(Point.Empty, original), PixelFormat.Format32bppArgb);
        try
        {
            bitmap.SetResolution(dpi, dpi);
            if (!resize) return bitmap;
            using (var graphics = Graphics.FromImage(bitmap))
            {
                graphics.InterpolationMode = InterpolationMode.NearestNeighbor;
                graphics.PixelOffsetMode = PixelOffsetMode.Half;
                graphics.DrawImage(source, new Rectangle(Point.Empty, size), 0, 0,
                    source.Width, source.Height, GraphicsUnit.Pixel);
            }
            // 只用冻结的字段核对码值；不解析默认值、不重新绘制模板。
            foreach (var element in snapshot.Design.Elements)
            {
                if (element.Kind is not (LabelKind.Code128 or LabelKind.Qr)) continue;
                var box = Bounds(element, dpi / 25.4f, snapshot.Design);
                LabelBarcode.Verify(bitmap, box, element.Kind, Resolve(element.Text, snapshot.Values));
            }
            return bitmap;
        }
        catch { bitmap.Dispose(); throw; }
    }

    private static Size PaperSize(LabelDesign design, int dpi)
    {
        if (dpi is not (203 or 300 or 600)) throw new ArgumentOutOfRangeException(nameof(dpi), "仅支持 203、300、600 DPI。");
        if (!(design.Width is > 0 and <= 200 && design.Height is > 0 and <= 200))
            throw new InvalidOperationException("标签宽高必须大于 0 且不超过 200 mm。");
        float scale = dpi / 25.4f;
        var size = new Size(Dots(design.Width, scale), Dots(design.Height, scale));
        if (size.Width < 1 || size.Height < 1) throw new InvalidOperationException("标签尺寸不足一个打印点。");
        return size;
    }

    private static int Dots(float mm, float scale) => (int)MathF.Round(mm * scale);

    private static Rectangle Bounds(LabelElement e, float scale, LabelDesign? design)
    {
        if (!float.IsFinite(e.X) || !float.IsFinite(e.Y) || !(e.Width is > 0 and <= 200 && e.Height is > 0 and <= 200))
            throw new InvalidOperationException($"元素 {e.Kind} 的位置或尺寸无效。");
        if (design != null && (e.X < 0 || e.Y < 0 || e.X + e.Width > design.Width || e.Y + e.Height > design.Height))
            throw new InvalidOperationException($"元素 {e.Kind} 超出纸张边界。");
        int x = Dots(e.X, scale), y = Dots(e.Y, scale);
        int width = Dots(e.X + e.Width, scale) - x, height = Dots(e.Y + e.Height, scale) - y;
        if (design != null && (width < 1 || height < 1))
            throw new InvalidOperationException($"元素 {e.Kind} 尺寸不足一个打印点。");
        return new Rectangle(x, y, Math.Max(1, width), Math.Max(1, height));
    }

    // 只替换模板中的占位符，扫码或手输值里的花括号属于原始数据。
    private static string Resolve(string text, IReadOnlyDictionary<string, string> values) =>
        Regex.Replace(text, @"\{([^{}]+)\}|[{}]", match =>
        {
            var key = match.Groups[1].Value;
            if (string.IsNullOrWhiteSpace(key)) throw new InvalidOperationException("字段占位符格式错误，应为 {Key}。");
            return values.TryGetValue(key, out var value) ? value :
                throw new InvalidOperationException($"未定义标签字段：{key}。");
        });

    private static int Stroke(LabelElement e, float scale)
    {
        if (!(e.Stroke > 0 && e.Stroke <= Math.Min(e.Width, e.Height)))
            throw new InvalidOperationException("线宽必须大于 0 且不能超出元素尺寸。");
        return Math.Max(1, Dots(e.Stroke, scale));
    }

    private static void Draw(Graphics g, LabelElement e, IReadOnlyDictionary<string, string> values,
        float scale, Rectangle box, bool preview)
    {
        switch (e.Kind)
        {
            case LabelKind.Text:
                string text = Resolve(e.Text, values);
                if (!float.IsFinite(e.FontSize) || e.FontSize <= 0 || string.IsNullOrWhiteSpace(e.FontName))
                    throw new InvalidOperationException("请设置有效的字体和字号。");
                using (var font = new Font(e.FontName, e.FontSize * 25.4f * scale / 72,
                    e.Bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Pixel))
                using (var format = new StringFormat(StringFormatFlags.NoWrap | StringFormatFlags.MeasureTrailingSpaces))
                {
                    var measured = g.MeasureString(text, font, PointF.Empty, format);
                    if (!preview && (measured.Width > box.Width || measured.Height > box.Height))
                        throw new InvalidOperationException($"文字“{e.Text}”可能被裁切，请增大文本框或减小字号。");
                    g.DrawString(text, font, Brushes.Black, box.Location, format);
                }
                break;
            case LabelKind.Line:
            case LabelKind.Rectangle:
                int w = Math.Min(Stroke(e, scale), Math.Min(box.Width, box.Height));
                if (e.Kind == LabelKind.Rectangle)
                {
                    g.FillRectangle(Brushes.Black, box.Left, box.Top, box.Width, w);
                    g.FillRectangle(Brushes.Black, box.Left, box.Bottom - w, box.Width, w);
                    g.FillRectangle(Brushes.Black, box.Left, box.Top, w, box.Height);
                    g.FillRectangle(Brushes.Black, box.Right - w, box.Top, w, box.Height);
                }
                else if (box.Width >= box.Height)
                    g.FillRectangle(Brushes.Black, box.Left, box.Top + (box.Height - w) / 2, box.Width, w);
                else
                    g.FillRectangle(Brushes.Black, box.Left + (box.Width - w) / 2, box.Top, w, box.Height);
                break;
            case LabelKind.Image:
                if (e.ImageBytes is not { Length: > 0 }) throw new InvalidOperationException("图片元素缺少图片。");
                using (var stream = new MemoryStream(e.ImageBytes, writable: false))
                using (var image = Image.FromStream(stream))
                    g.DrawImage(image, box, 0, 0, image.Width, image.Height, GraphicsUnit.Pixel);
                break;
            case LabelKind.Qr:
            case LabelKind.Code128:
                LabelBarcode.Draw(g, e.Kind, Resolve(e.Text, values), box, scale, preview);
                break;
            default:
                throw new InvalidOperationException("未知的标签元素类型。");
        }
    }

    private static void Monochrome(Bitmap bitmap)
    {
        int[] row = new int[bitmap.Width];
        var data = bitmap.LockBits(new Rectangle(Point.Empty, bitmap.Size), ImageLockMode.ReadWrite, bitmap.PixelFormat);
        try
        {
            for (int y = 0; y < bitmap.Height; y++)
            {
                var address = data.Scan0 + y * data.Stride;
                Marshal.Copy(address, row, 0, row.Length);
                for (int x = 0; x < row.Length; x++)
                {
                    int rgb = row[x];
                    int gray = 299 * ((rgb >> 16) & 255) + 587 * ((rgb >> 8) & 255) + 114 * (rgb & 255);
                    row[x] = gray < 128000 ? Color.Black.ToArgb() : Color.White.ToArgb();
                }
                Marshal.Copy(row, 0, address, row.Length);
            }
        }
        finally { bitmap.UnlockBits(data); }
    }
}
