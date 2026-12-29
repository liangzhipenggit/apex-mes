using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
using Mes.Models;

namespace Mes.WinUI;

internal sealed class LabelRaster
{
    private readonly int _x, _y, _rows, _stride;
    private readonly byte[] _bits;
    public Size Size { get; }
    public Point Offset { get; }
    public Rectangle Ink { get; }

    public LabelRaster(LabelPrinter printer, Bitmap image)
    {
        int Dots(float mm) => checked((int)Math.Round(mm * printer.Dpi / 25.4, MidpointRounding.AwayFromZero));
        Size = image.Size;
        Offset = new(Dots(printer.OffsetX), Dots(printer.OffsetY));
        int width = Size.Width - Math.Abs(Offset.X);
        _rows = Size.Height - Math.Abs(Offset.Y);
        if (width <= 0 || _rows <= 0)
            throw new ArgumentException("打印偏移超出纸张。");

        // 正偏移使用指令坐标，负偏移从源图跳过相应空白；两种情况都不允许丢失墨点。
        _x = Math.Max(0, Offset.X);
        _y = Math.Max(0, Offset.Y);
        _stride = (width + 7) / 8;
        _bits = printer.Mode == LabelMode.USB ? [] : new byte[checked(_stride * _rows)];
        int left = Size.Width, top = Size.Height, right = -1, bottom = -1;
        var row = new int[Size.Width];
        var data = image.LockBits(new Rectangle(Point.Empty, Size), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            for (int y = 0; y < Size.Height; y++)
            {
                Marshal.Copy(data.Scan0 + y * data.Stride, row, 0, row.Length);
                for (int x = 0; x < row.Length; x++)
                {
                    // 黑白 PNG 在白纸上合成，透明黑不应产生墨点。
                    int pixel = row[x];
                    if ((pixel >>> 24) * (255 - (pixel & 255)) < 128 * 255) continue;
                    int px = x + Offset.X, py = y + Offset.Y;
                    if ((uint)px >= Size.Width || (uint)py >= Size.Height)
                        throw new ArgumentException("偏移后标签内容超出纸张，已取消打印。");
                    left = Math.Min(left, x);
                    top = Math.Min(top, y);
                    right = Math.Max(right, x);
                    bottom = Math.Max(bottom, y);
                    if (_bits.Length > 0)
                    {
                        int col = px - _x;
                        _bits[(py - _y) * _stride + col / 8] |= (byte)(0x80 >> (col % 8));
                    }
                }
            }
        }
        finally { image.UnlockBits(data); }
        Ink = right < 0 ? Rectangle.Empty : Rectangle.FromLTRB(left, top, right + 1, bottom + 1);
    }

    public byte[] Encode(LabelPrinter printer, int copies)
    {
        using var stream = new MemoryStream();
        void Command(FormattableString text) => stream.Write(Encoding.ASCII.GetBytes(FormattableString.Invariant(text)));
        if (printer.Mode == LabelMode.TSPL)
        {
            double mm = 25.4 / printer.Dpi;
            Command($"SIZE {Size.Width * mm:0.###} mm,{Size.Height * mm:0.###} mm\r\n");
            Command($"GAP {printer.Gap:0.###} mm,0 mm\r\nDIRECTION 1,0\r\nREFERENCE 0,0\r\nCLS\r\n");
            Command($"BITMAP {_x},{_y},{_stride},{_rows},0,");
            // TSPL 覆盖模式 0 为黑，行末不足一字节的位也要反相为白。
            foreach (byte b in _bits) stream.WriteByte((byte)~b);
            Command($"\r\nPRINT 1,{copies}\r\n");
        }
        else
        {
            // ZPL 的间隙由已校准的透射传感器检测，连续纸才禁用检测。^LL 不含间隙。
            Command($"^XA\r\n^MN{(printer.Gap > 0 ? "Y" : "N")}\r\n^PW{Size.Width}\r\n^LL{Size.Height}\r\n");
            Command($"^PON^LH0,0^LT0^LS0\r\n");
            // ^GFA 单个字段的二进制字节数上限为 99999，按整行分块。
            int blockRows = 99999 / _stride;
            if (blockRows == 0) throw new ArgumentException("标签宽度超过 ZPL 图形限制。");
            for (int row = 0; row < _rows; row += blockRows)
            {
                int count = Math.Min(blockRows, _rows - row) * _stride;
                string hex = Convert.ToHexString(_bits, row * _stride, count);
                Command($"^FO{_x},{_y + row}^GFA,{count},{count},{_stride},{hex}^FS\r\n");
            }
            Command($"^PQ{copies}\r\n^XZ\r\n");
        }
        return stream.ToArray();
    }
}
