using System.Drawing;
using System.Drawing.Imaging;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Mes.Models;
using Mes.WinUI;

internal static class TransportChecks
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);

    public static async Task RunAsync()
    {
        var printer = new LabelPrinter
        {
            Name = "回环测试", Mode = LabelMode.TSPL, Dpi = 300, Gap = 2.5f, OffsetX = .085f, OffsetY = .085f
        };
        using var image = new Bitmap(11, 3, PixelFormat.Format32bppArgb);
        image.SetResolution(96, 96);
        foreach (var (x, y) in new[] { (0, 0), (7, 0), (9, 0), (1, 1), (8, 1) })
            image.SetPixel(x, y, Color.Black);
        image.SetPixel(2, 1, Color.White);

        var tspl = await ReceiveAsync(printer, image, 3);
        byte[] expected =
        [
            .. "SIZE 0.931 mm,0.254 mm\r\nGAP 2.5 mm,0 mm\r\nDIRECTION 1,0\r\nREFERENCE 0,0\r\nCLS\r\n"u8,
            .. "BITMAP 1,1,2,2,0,"u8, 0x7E, 0xBF, 0xBF, 0x7F, .. "\r\nPRINT 1,3\r\n"u8
        ];
        Check(tspl.SequenceEqual(expected), "TSPL 尺寸、间隙、偏移、二进制光栅或份数错误");

        using var png = new MemoryStream();
        image.Save(png, ImageFormat.Png);
        png.Position = 0;
        using var decoded = new Bitmap(png);
        printer = printer with { Mode = LabelMode.ZPL };
        var zpl = Encoding.ASCII.GetString(await ReceiveAsync(printer, decoded, 7));
        Check(zpl == "^XA\r\n^MNY\r\n^PW11\r\n^LL3\r\n^PON^LH0,0^LT0^LS0\r\n" +
            "^FO1,1^GFA,4,4,2,81404080^FS\r\n^PQ7\r\n^XZ\r\n", "ZPL PNG、按行补白、位序或份数错误");

        using var large = new Bitmap(801, 1002);
        large.SetPixel(1, 1, Color.Black);
        large.SetPixel(800, 1001, Color.Black);
        zpl = Encoding.ASCII.GetString(await ReceiveAsync(printer with
            { Gap = 0, OffsetX = -.085f, OffsetY = -.085f }, large, 1));
        Check(zpl.Contains("^MNN\r\n") && zpl.Contains("^FO0,0^GFA,99900,99900,100,80") &&
            zpl.Contains("^FO0,999^GFA,200,200,100,") && zpl.EndsWith("01^FS\r\n^PQ1\r\n^XZ\r\n"),
            "ZPL 连续纸、负偏移或分块错误");

        await CheckTimeoutAsync(printer, image);
        await CheckQueueAsync();
    }

    private static LabelPrinter Loopback(LabelPrinter printer, TcpListener listener)
    {
        Check(printer.Mode is LabelMode.TSPL or LabelMode.ZPL, "网络检查仅允许回环 TCP");
        listener.Start();
        return printer with { Ip = IPAddress.Loopback.ToString(), Port = ((IPEndPoint)listener.LocalEndpoint).Port };
    }

    private static async Task<byte[]> ReceiveAsync(LabelPrinter printer, Bitmap image, int copies)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        printer = Loopback(printer, listener);
        using var deadline = new CancellationTokenSource(Limit);
        var send = LabelTransport.SendAsync(printer, image, copies);
        using var peer = await listener.AcceptTcpClientAsync(deadline.Token);
        using var buffer = new MemoryStream();
        await peer.GetStream().CopyToAsync(buffer, deadline.Token);
        var result = await send.WaitAsync(deadline.Token);
        Check(result.Status == LabelSubmission.Submitted && !listener.Pending(), result.Message);
        return buffer.ToArray();
    }

    private static async Task CheckTimeoutAsync(LabelPrinter printer, Bitmap image)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        printer = Loopback(printer, listener);
        var invalid = await LabelTransport.SendAsync(printer, image, 0);
        Check(invalid.Status == LabelSubmission.Failed && !listener.Pending(), "份数无效时不应连接");
        var clipped = await LabelTransport.SendAsync(printer with { OffsetX = -.085f }, image, 1);
        Check(clipped.Status == LabelSubmission.Failed && !listener.Pending(), "偏移会裁掉墨点时不应连接");
        int attempts = 0;
        var result = await LabelTransport.SendAsync(printer, image, 1, TimeSpan.FromMilliseconds(500),
            write: async (stream, bytes, token) =>
            {
                attempts++;
                await stream.WriteAsync(bytes[..1], token);
                await Task.Delay(Timeout.Infinite, token);
            }).WaitAsync(Limit);
        Check(result.Status == LabelSubmission.Unknown && result.Message.Contains("超时"), "部分写入后超时应为结果未知");
        using var peer = await listener.AcceptTcpClientAsync().WaitAsync(Limit);
        using var buffer = new MemoryStream();
        await peer.GetStream().CopyToAsync(buffer).WaitAsync(Limit);
        Check(attempts == 1 && !listener.Pending() && buffer.Length == 1, "网络超时不得重试");
    }

    private static async Task CheckQueueAsync()
    {
        using var image = new Bitmap(300, 300);
        using (var g = Graphics.FromImage(image)) g.FillRectangle(Brushes.Black, 60, 60, 90, 60);
        var printer = new LabelPrinter
        {
            Name = "模拟 USB", Mode = LabelMode.USB, Queue = "仅内存", Dpi = 300, OffsetX = 2.54f, OffsetY = -2.54f
        };
        Task<LabelSubmission> Print(FakeQueue queue) =>
            LabelTransport.SendAsync(printer, image, 4, Limit, name =>
                name == printer.Queue ? queue : throw new Exception("队列名不符"));

        var ok = new FakeQueue();
        var result = await Print(ok);
        Check(result.Status == LabelSubmission.Submitted && ok.Pages == 4, $"USB 模拟打印：{result.Message}");
        var wrong = new FakeQueue { Paper = new Size(110, 100) };
        Check((await Print(wrong)).Status == LabelSubmission.Failed && wrong.Pages == 0, "驱动纸张不符应拒绝打印");
        var clipped = new FakeQueue { Printable = new RectangleF(5, 15, 90, 80) };
        Check((await Print(clipped)).Status == LabelSubmission.Failed && clipped.Pages == 0, "墨点不可被裁切");
        var interrupted = new FakeQueue { Abort = true };
        Check((await Print(interrupted)).Status == LabelSubmission.Unknown && interrupted.Pages == 1, "队列中断不得重试");
    }

    private sealed class FakeQueue : LabelTransport.IQueue
    {
        public Size Paper { get; init; } = new(100, 100);
        public RectangleF Printable { get; init; } = new(5, 5, 90, 90);
        public bool Abort { get; init; }
        public int Pages { get; private set; }

        public void Print(Func<Graphics, bool> drawPage)
        {
            bool more;
            do
            {
                using var page = new Bitmap(90, 90);
                using (var g = Graphics.FromImage(page))
                {
                    g.Clear(Color.White);
                    more = drawPage(g);
                }
                Pages++;
                Check(page.GetPixel(25, 5).R == 0 && page.GetPixel(54, 24).R == 0 &&
                    page.GetPixel(24, 5).R == 255 && page.GetPixel(55, 25).R == 255, "USB 物理尺寸或原点错误");
                if (Abort) throw new IOException("模拟队列中断");
            } while (more);
        }

        public void Dispose() { }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
