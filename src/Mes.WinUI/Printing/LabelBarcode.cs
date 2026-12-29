using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Mes.Models;
using ZXing;
using ZXing.Common;

namespace Mes.WinUI;

internal static class LabelBarcode
{
    private static BarcodeFormat Format(LabelKind kind) =>
        kind == LabelKind.Qr ? BarcodeFormat.QR_CODE : BarcodeFormat.CODE_128;

    public static void Draw(Graphics graphics, LabelKind kind, string text, Rectangle box, float pixelsPerMm, bool preview)
    {
        bool qr = kind == LabelKind.Qr;
        if (string.IsNullOrWhiteSpace(text))
            throw new InvalidOperationException("条码或二维码内容不能为空。");
        if (!qr && (text.Length > 80 || text.Any(c => c > 127)))
            throw new InvalidOperationException("Code 128 最多支持 80 个 ASCII 字符，中文请使用二维码。");
        if (qr && text.Length > 7089)
            throw new InvalidOperationException("二维码内容超出容量。");

        // 先取不含边距的原始模块阵列。ZXing 的一维码、二维码对 MARGIN 的定义不同。
        BitMatrix bits;
        try
        {
            var hints = new Dictionary<EncodeHintType, object> { [EncodeHintType.MARGIN] = 0 };
            if (qr) hints[EncodeHintType.CHARACTER_SET] = "UTF-8";
            bits = new MultiFormatWriter().encode(text, Format(kind), 1, 1, hints);
        }
        catch (Exception ex) when (ex is WriterException or ArgumentException)
        {
            throw new InvalidOperationException("条码内容超出容量或无法编码。", ex);
        }

        // Code 128 左右各留 10X，QR 四周各留 4X。打印只能使用整数点宽。
        int margin = qr ? 4 : 10;
        float fit = (float)(qr ? Math.Min(box.Width, box.Height) : box.Width) / (bits.Width + 2 * margin);
        float module = MathF.Floor(fit);
        if (preview && module < 1) module = fit;
        if (!preview && (module < 2 || module < 0.19f * pixelsPerMm))
            throw new InvalidOperationException("条码尺寸不足，请放大码区或缩短内容（含静区，模块至少 2 点且不小于 0.19 mm）。");

        float left = box.Left + MathF.Floor((box.Width - bits.Width * module) / 2);
        float top = qr ? box.Top + MathF.Floor((box.Height - bits.Height * module) / 2) : box.Top;
        float rowHeight = qr ? module : box.Height;
        for (int y = 0; y < bits.Height; y++)
        {
            for (int x = 0; x < bits.Width;)
            {
                if (!bits[x, y]) { x++; continue; }
                int start = x++;
                while (x < bits.Width && bits[x, y]) x++;
                graphics.FillRectangle(Brushes.Black, left + start * module, top + y * rowHeight,
                    (x - start) * module, rowHeight);
            }
        }
    }

    // 从最终输出逐码裁剪，避免同一张标签上另一个可读的码掩盖了坏码。
    public static void Verify(Bitmap bitmap, Rectangle box, LabelKind kind, string expected)
    {
        int rowBytes = box.Width * 4;
        byte[] pixels = new byte[rowBytes * box.Height];
        var data = bitmap.LockBits(box, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            for (int y = 0; y < box.Height; y++)
                Marshal.Copy(data.Scan0 + y * data.Stride, pixels, y * rowBytes, rowBytes);
        }
        finally { bitmap.UnlockBits(data); }

        var reader = new BarcodeReaderGeneric
        {
            Options = new DecodingOptions { PossibleFormats = [Format(kind)], TryHarder = true }
        };
        var result = reader.Decode(pixels, box.Width, box.Height, RGBLuminanceSource.BitmapFormat.BGRA32);
        if (result == null || result.Text != expected)
            throw new InvalidOperationException($"快照缩放后 {kind} 无法识别或与原内容不符，不能重打。");
    }
}
