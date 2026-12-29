using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Printing;
using System.Net;
using System.Net.Sockets;
using Mes.Models;

namespace Mes.WinUI;

public static class LabelTransport
{
    public static void Validate(LabelPrinter printer)
    {
        ArgumentNullException.ThrowIfNull(printer);
        if (string.IsNullOrWhiteSpace(printer.Name)) throw new ArgumentException("请输入打印机名称。");
        if (printer.Dpi is not (203 or 300 or 600)) throw new ArgumentException("DPI 必须为 203、300 或 600。");
        if (printer.Gap is not (>= 0 and <= 50) || printer.OffsetX is not (>= -50 and <= 50) ||
            printer.OffsetY is not (>= -50 and <= 50))
            throw new ArgumentException("间隙须在 0～50 mm 之间，偏移须在 -50～50 mm 之间。");
        switch (printer.Mode)
        {
            case LabelMode.USB:
                if (string.IsNullOrWhiteSpace(printer.Queue)) throw new ArgumentException("请选择 Windows 打印队列。");
                break;
            case LabelMode.TSPL:
            case LabelMode.ZPL:
                if (!IPAddress.TryParse(printer.Ip, out var ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any) ||
                    (ip.AddressFamily == AddressFamily.InterNetwork && ip.ToString() != printer.Ip))
                    throw new ArgumentException("请输入有效的打印机 IP 地址。");
                if (printer.Port is < 1 or > 65535) throw new ArgumentException("端口必须在 1～65535 之间。");
                break;
            default:
                throw new ArgumentException("不支持的打印协议。");
        }
    }

    public static Task<LabelSubmission> SendAsync(LabelPrinter printer, Bitmap image, int copies)
        => SendAsync(printer, image, copies, TimeSpan.FromSeconds(printer.Mode == LabelMode.USB ? 60 : 10));

    // 依赖按调用注入，测试不修改全局打印机或其它并发任务。
    internal static async Task<LabelSubmission> SendAsync(LabelPrinter printer, Bitmap image, int copies,
        TimeSpan timeout, Func<string, IQueue>? openQueue = null,
        Func<NetworkStream, ReadOnlyMemory<byte>, CancellationToken, ValueTask>? write = null)
    {
        bool submitting = false;
        try
        {
            Validate(printer);
            if (copies is < 1 or > 999) throw new ArgumentException("打印份数必须在 1～999 之间。");
            if (printer.Mode == LabelMode.USB)
            {
                // 驱动可能在超时后才返回，工作线程须独立持有图像，不能再访问调用方的位图。
                using var deadline = new CancellationTokenSource(timeout);
                var token = deadline.Token;
                var snapshot = (Bitmap)image.Clone();
                await Task.Run(() =>
                {
                    using var bitmap = snapshot;
                    var raster = new LabelRaster(printer, bitmap);
                    token.ThrowIfCancellationRequested();
                    using var queue = openQueue == null ? new WindowsQueue(printer.Queue) : openQueue(printer.Queue);
                    var target = CheckPaper(queue, raster, printer.Dpi);
                    Volatile.Write(ref submitting, true);
                    token.ThrowIfCancellationRequested();
                    int pages = 0;
                    queue.Print(graphics =>
                    {
                        token.ThrowIfCancellationRequested();
                        if (pages >= copies) throw new InvalidOperationException("驱动请求了额外页面。");
                        if (!raster.Ink.IsEmpty)
                        {
                            graphics.InterpolationMode = InterpolationMode.NearestNeighbor;
                            graphics.PixelOffsetMode = PixelOffsetMode.Half;
                            graphics.DrawImage(bitmap, target, raster.Ink, GraphicsUnit.Pixel);
                        }
                        return ++pages < copies;
                    });
                    if (pages != copies) throw new InvalidOperationException("驱动实际处理的页数与请求不符。");
                }).WaitAsync(token).ConfigureAwait(false);
                return new(LabelSubmission.Submitted, $"已向 Windows 队列提交 {copies} 份，未确认出纸。");
            }

            var payload = await Task.Run(() => new LabelRaster(printer, image).Encode(printer, copies)).ConfigureAwait(false);
            var ip = IPAddress.Parse(printer.Ip);
            using var client = new TcpClient(ip.AddressFamily);
            using var limit = new CancellationTokenSource(timeout);
            await client.ConnectAsync(ip, printer.Port, limit.Token).ConfigureAwait(false);
            var stream = client.GetStream();
            limit.Token.ThrowIfCancellationRequested();
            submitting = true;
            await (write == null ? stream.WriteAsync(payload, limit.Token) : write(stream, payload, limit.Token))
                .AsTask().WaitAsync(limit.Token).ConfigureAwait(false);
            return new(LabelSubmission.Submitted, $"已向 TCP 连接写入 {copies} 份打印指令，未确认出纸。");
        }
        catch (Exception ex)
        {
            string message = ex is OperationCanceledException or TimeoutException ? "打印提交超时" : ex.Message;
            return Volatile.Read(ref submitting)
                ? new(LabelSubmission.Unknown, $"{message}。任务可能已部分或全部提交，请核实后再补打。")
                : new(LabelSubmission.Failed, $"任务未提交：{message}");
        }
    }

    // Windows 的纸张和可打印区域单位为 1/100 英寸。源图的 DPI 元数据不参与布局。
    private static RectangleF CheckPaper(IQueue queue, LabelRaster raster, int dpi)
    {
        float unit = 100f / dpi;
        var paper = queue.Paper;
        var area = queue.Printable;
        if (paper.Width <= 0 || paper.Height <= 0 || Math.Abs(paper.Width - raster.Size.Width * unit) > 1 ||
            Math.Abs(paper.Height - raster.Size.Height * unit) > 1)
            throw new InvalidOperationException("队列纸张尺寸或方向与标签不符，请先在打印首选项中配置实际纸张。");

        var ink = raster.Ink;
        var target = new RectangleF((ink.X + raster.Offset.X) * unit, (ink.Y + raster.Offset.Y) * unit,
            ink.Width * unit, ink.Height * unit);
        if (area.Width <= 0 || area.Height <= 0 || (!ink.IsEmpty && !area.Contains(target)))
            throw new InvalidOperationException("标签内容超出驱动可打印区域，请调整版面或偏移。");
        // OriginAtMargins=false 时 Graphics 的原点是设备可打印区左上角。
        target.Offset(-area.X, -area.Y);
        return target;
    }

    internal interface IQueue : IDisposable
    {
        Size Paper { get; }
        RectangleF Printable { get; }
        void Print(Func<Graphics, bool> drawPage);
    }

    private sealed class WindowsQueue : IQueue
    {
        private readonly PrintDocument _document = new()
        {
            PrintController = new StandardPrintController(),
            OriginAtMargins = false,
            DocumentName = "MES 标签"
        };

        public WindowsQueue(string name)
        {
            try
            {
                _document.PrinterSettings.PrinterName = name;
                if (!_document.PrinterSettings.IsValid)
                    throw new InvalidOperationException($"Windows 打印队列不可用：{name}");
                // 始终按页生成份数，避免驱动忽略 Copies 或重复乘算。
                _document.PrinterSettings.Copies = 1;
                _document.PrinterSettings.Duplex = Duplex.Simplex;
                Paper = _document.DefaultPageSettings.Bounds.Size;
                Printable = _document.DefaultPageSettings.PrintableArea;
            }
            catch
            {
                _document.Dispose();
                throw;
            }
        }

        public Size Paper { get; }
        public RectangleF Printable { get; }

        public void Print(Func<Graphics, bool> drawPage)
        {
            bool completed = false;
            _document.PrintPage += (_, e) =>
            {
                if (e.PageBounds.Size != Paper || e.PageSettings.PrintableArea != Printable || e.Graphics == null)
                    throw new InvalidOperationException("驱动页面设置已改变，已中止打印。");
                e.HasMorePages = drawPage(e.Graphics);
            };
            _document.EndPrint += (_, e) => completed = !e.Cancel;
            _document.Print();
            if (!completed) throw new InvalidOperationException("驱动取消了打印。");
        }

        public void Dispose() => _document.Dispose();
    }
}
