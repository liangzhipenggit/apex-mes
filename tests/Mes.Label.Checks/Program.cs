using System.Drawing.Imaging;
using System.Reflection;
using Mes.BLL;
using Mes.Common;
using Mes.Models;
using Mes.WinUI;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
        var temp = Directory.CreateTempSubdirectory("mes-label-");
        try
        {
            Login();
            var original = StoreChecks(temp.FullName).GetAwaiter().GetResult();
            Console.WriteLine("通过：草稿与发布、并发冲突、历史查询、权限、快照重打及演示隔离");
            RenderChecks.Run();
            Console.WriteLine("通过：中文、图片、字段、三种 DPI 条码/二维码解码及跨 DPI 冻结重打");
            TransportChecks.RunAsync().GetAwaiter().GetResult();
            Console.WriteLine("通过：TSPL、ZPL 回环接收、超时无重发、模拟 USB 队列及份数");
            EditorChecks(original);
            Console.WriteLine("通过：页面加载、动态字段、预览失效、画布拖动、撤销重做、扫码填值");
        }
        finally
        {
            AppSession.SignOut();
            temp.Delete(true);
        }
    }

    private static void Login() => AppSession.SignIn(41, "test", "测试员",
        [LabelPermissions.Design, LabelPermissions.Publish, LabelPermissions.Print, LabelPermissions.Configure,
         LabelPermissions.Logs, LabelPermissions.Reprint]);

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    private static async Task Reject<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new Exception($"应拒绝操作：{typeof(T).Name}");
    }

    private static async Task<LabelPrintLog> StoreChecks(string directory)
    {
        var service = new LabelService(true, directory);
        var design = LabelDesign.Example();
        var draft = await service.SaveAsync(0, 0, design, false);
        Check(draft.Id > 0 && draft.Revision == 1 && (await service.ListAsync(true)).Count == 0, "草稿误发布");
        var published = await service.SaveAsync(draft.Id, 1, design, true);
        await Reject<InvalidOperationException>(() => service.SaveAsync(draft.Id, 1, design, true));
        var values = design.Defaults(true);
        values["Date"] = "2020-02-02";
        using var img = LabelRenderer.Render(design, values, 203);
        using var stream = new MemoryStream();
        img.Save(stream, ImageFormat.Png);
        var snap = new LabelSnapshot(design, values, new LabelPrinter { Name = "演示", Ip = "192.0.2.10" }, stream.ToArray());
        var attempts = 0;
        Task<LabelSubmission> NeverSend()
        {
            attempts++;
            throw new Exception("演示模式不可真实发送");
        }
        await service.SubmitAsync(draft.Id, 1, snap, 5, NeverSend);
        var filter = new LabelLogFilter(DateTime.Today.AddDays(-1), DateTime.Today.AddDays(1), "物料", "MAT", "123", "演示",
            LabelSubmission.Simulated);
        var logs = await service.LogsAsync(filter, 1);
        Check(logs.Total == 1 && logs.Items.Single() is { SnapshotJson: null, Copies: 5 }, "日志分页或快照投影异常");
        var original = await service.DetailAsync(logs.Items[0].Id);
        var changed = published.Load();
        changed.Elements[1].Text = "这是一张新标签";
        var edited = await service.SaveAsync(draft.Id, published.Revision, changed, false);
        Check((await service.ListAsync(true)).Single().Load(true).Elements[1].Text == design.Elements[1].Text,
            "保存草稿覆盖了发布版");
        var v2 = await service.SaveAsync(draft.Id, edited.Revision, changed, true);
        Check(v2.Version == 2, "版本号未增加");
        await Reject<InvalidOperationException>(() => service.SubmitAsync(draft.Id, 1, snap, 1, NeverSend));
        await service.DisableAsync(draft.Id, v2.Revision);
        Check((await service.ListAsync(true)).Count == 0, "停用的模板仍可选");
        var frozen = LabelService.Snapshot(original);
        Check(frozen.Values["Date"] == "2020-02-02" && frozen.Png.SequenceEqual(snap.Png), "冻结字段或快照已改变");
        await Reject<ArgumentException>(() => service.SubmitAsync(draft.Id, 1, frozen, 1, NeverSend, original.Id, " "));
        await service.SubmitAsync(draft.Id, 1, frozen, 1, NeverSend, original.Id, "污损");
        var latest = await service.LogsAsync(filter, 1, 1);
        Check(latest.Total == 2 && latest.Items.Single().OriginalId == original.Id &&
            latest.Items.Single().ReprintReason == "污损" && attempts == 0, "重打未关联原任务或发生了外部调用");
        AppSession.SignIn(42, "viewer", "查看", [LabelPermissions.Print, LabelPermissions.Logs]);
        await Reject<UnauthorizedAccessException>(() => service.SubmitAsync(draft.Id, 1, frozen, 1, NeverSend, original.Id, "污损"));
        await Reject<UnauthorizedAccessException>(() => service.SaveAsync(0, 0, changed, true));
        Login();

        using (var db = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
               { DataSource = Path.Combine(directory, "labels.db"), Pooling = false }.ToString()))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                INSERT INTO Mes_LabelPrint (Engine,TemplatePath,IsPreview,Success,CreateTime) VALUES
                ('FastReport','test.frx',0,1,@now),('FastReport','test.frx',1,1,@now),('BarTender','test.btw',0,0,@now)
                """;
            cmd.Parameters.AddWithValue("@now", DateTime.Now);
            cmd.ExecuteNonQuery();
        }
        foreach (var status in new[] { LabelSubmission.LegacySuccess, LabelSubmission.LegacyFailure, LabelSubmission.Preview })
        {
            var old = await service.LogsAsync(new(filter.From, filter.To, "test.", Status: status), 1);
            Check(old.Total == 1 && old.Items.Single().Status == status, $"旧记录状态筛选失败：{status}");
            var detail = await service.DetailAsync(old.Items.Single().Id);
            await Reject<InvalidOperationException>(() => Task.FromResult(LabelService.Snapshot(detail)));
        }

        var custom = LabelDesign.Example();
        custom.Name = "工位标签";
        custom.Fields.Add(new LabelField { Key = "Station", Caption = "工位", Required = true });
        custom.Elements[2].Text = "工位：{Station}";
        await service.SaveAsync(0, 0, custom, true);
        // 只在本测试进程注入临时库，不初始化现场数据库或改写用户权限文件。
        typeof(AppHost).GetProperty(nameof(AppHost.DemoMode))!.SetValue(null, true);
        typeof(AppHost).GetProperty(nameof(AppHost.Labels))!.SetValue(null, service);
        return original;
    }

    private static void EditorChecks(LabelPrintLog original)
    {
        using var host = new Form { ClientSize = new Size(1080, 640), ShowInTaskbar = false, Opacity = 0 };
        host.Show();
        var binding = BindingFlags.NonPublic | BindingFlags.Instance;
        static T Field<T>(Control form, string field) =>
            (T)form.GetType().GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(form)!;
        foreach (var key in new[] { "Mes.LabelDesigner", "Mes.LabelPrint", "Mes.LabelLogs" })
        {
            using var panel = FormFactory.Create(key);
            host.Controls.Add(panel);
            var page = panel.Controls.OfType<SecureForm>().Single();
            page.Show();
            var start = Environment.TickCount64;
            do
            {
                Application.DoEvents();
                Check(Environment.TickCount64 - start < 5000, $"页面加载超时：{key}");
            } while (Field<bool>(page, "_busy"));
            switch (page)
            {
                case LabelDesignerForm designer:
                    Check(Field<ListBox>(designer, "_templates").Items.Count == 2 && designer.CanCloseTab(), "设计器加载失败");
                    break;
                case LabelPrintForm print:
                    var editors = Field<Dictionary<string, TextBox>>(print, "_editors");
                    var printers = Field<ComboBox>(print, "_printers");
                    printers.SelectedIndex = printers.Items.Add(new LabelPrinter { Name = "离线测试", Ip = "192.0.2.1" });
                    editors["MaterialCode"].Text = "MAT-001";
                    editors["Barcode"].Text = "12345678";
                    void Preview() => typeof(LabelPrintForm).GetMethod("Preview", binding)!.Invoke(print, null);
                    var submit = Field<AntdUI.Button>(print, "_submit");
                    Preview();
                    Check(!submit.Enabled, "缺少必填字段仍可打印");
                    editors["Station"].Text = "装配";
                    editors["Date"].Text = "2020-01-01";
                    editors["Date"].Modified = true;
                    Preview();
                    Check(submit.Enabled && Field<PictureBox>(print, "_image").Image != null, "自定义字段预览失败");
                    Check(Field<LabelSnapshot>(print, "_preview").Values["Date"] == "2020-01-01", "覆盖了手动填写的日期");
                    editors["Barcode"].Text = "54321";
                    Check(!submit.Enabled, "修改条码后未使预览失效");
                    break;
                case LabelLogsForm logs:
                    Check(Field<DataGridView>(logs, "_grid").Rows.Count == 5, "打印日志加载失败");
                    break;
                default: throw new Exception($"路由未注册：{key}");
            }
        }
        using (var reprint = new LabelPrintForm(original) { TopLevel = false })
        {
            host.Controls.Add(reprint);
            reprint.Show();
            var editors = Field<Dictionary<string, TextBox>>(reprint, "_editors");
            Check(editors.Values.All(e => e.ReadOnly) && editors["Date"].Text == "2020-02-02", "重打字段未冻结");
            Check(Field<NumericUpDown>(reprint, "_copies").Value == 1, "重打份数没有重置");
            var printers = Field<ComboBox>(reprint, "_printers");
            printers.SelectedIndex = printers.Items.Add(new LabelPrinter { Name = "换机", Ip = "192.0.2.2", Dpi = 300 });
            typeof(LabelPrintForm).GetMethod("Preview", binding)!.Invoke(reprint, null);
            var snapshot = Field<LabelSnapshot>(reprint, "_preview");
            Check(snapshot.Printer.Dpi == 300 && snapshot.Values["Date"] == "2020-02-02", "换机重打日期改变");
        }
        var history = new LabelHistory();
        var design = new LabelDesign { Elements = [new() { X = 10, Y = 10, Text = "测试" }] };
        history.Reset(design);
        var item = design.Elements.Single();
        host.ClientSize = new Size(700, 500);
        using var canvas = new LabelCanvas();
        host.Controls.Add(canvas);
        canvas.Bind(design, item, true);
        canvas.Edited += () => history.Record(item);
        using var preview = new Bitmap(canvas.Width, canvas.Height);
        canvas.DrawToBitmap(preview, canvas.ClientRectangle);
        var origin = (PointF)typeof(LabelCanvas).GetProperty("Origin", binding)!.GetValue(canvas)!;
        var scale = (float)typeof(LabelCanvas).GetField("_scale", binding)!.GetValue(canvas)!;
        void Mouse(string name, float x) => typeof(LabelCanvas).GetMethod(name, binding)!.Invoke(canvas,
            [new MouseEventArgs(MouseButtons.Left, 1, (int)(origin.X + scale * x), (int)(origin.Y + scale * 13), 0)]);
        Mouse("OnMouseDown", 20);
        Mouse("OnMouseMove", 25);
        Mouse("OnMouseUp", 25);
        canvas.Capture = false; // 直接调用事件方法不经过 Windows 的 WM_LBUTTONUP。
        Check(item.X > 14 && history.CanUndo, "画布拖动失败");
        history.Move(-1);
        Check(history.Design.Elements[0].X == 10 && history.CanRedo, "撤销失败");
        history.Move(1);
        Check(history.Design.Elements[0].X > 14, "重做失败");
        using var input = new TextBox { Text = "ABC-001" };
        string? read = null;
        ScanCapture.Bind(input, text => { read = text; return Task.CompletedTask; }, new ScanCaptureOptions { ClearAfterRead = false });
        var enter = new KeyEventArgs(Keys.Enter);
        typeof(TextBox).GetMethod("OnKeyDown", binding)!.Invoke(input, [enter]);
        Check(enter.SuppressKeyPress && read == input.Text, "扫码未填值或回车未拦截");
    }
}
