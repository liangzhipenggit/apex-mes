#if WINDOWS
using Mes.Dashboard.Web;
using Microsoft.Data.SqlClient;

internal static class PasswordDialogChecks
{
    internal static void Run(SqlConnectionStringBuilder target, DashboardPassword store, Action<bool, string> check)
    {
        var run = new Task(() =>
        {
            using var dialog = new DashboardPasswordDialog(target, store, false)
                { Opacity = 0, ShowInTaskbar = false };
            dialog.Show();
            var panel = dialog.Controls.OfType<TableLayoutPanel>().Single();
            var boxes = panel.Controls.OfType<TextBox>().ToArray();
            var reveal = panel.Controls.OfType<CheckBox>().Single();
            var save = (Button)dialog.AcceptButton!;
            var actions = save.Parent!;
            check(dialog.ClientSize.Width >= 420 && dialog.ClientRectangle.Contains(panel.Bounds)
                && panel.ClientRectangle.Contains(actions.Bounds) && actions.ClientRectangle.Contains(save.Bounds),
                $"窗口 {dialog.ClientSize}，布局 {panel.Bounds}，操作栏 {actions.Bounds}，保存按钮 {save.Bounds}");
            check(boxes.Length == 2 && boxes.All(box => box.UseSystemPasswordChar), "密码默认隐藏");
            reveal.Checked = true;
            check(boxes.All(box => !box.UseSystemPasswordChar), "显示密码");
            reveal.Checked = false;
            save.PerformClick();
            check(dialog.DialogResult == DialogResult.None && store.Load() == null, "空密码保留窗口");
            boxes[0].Text = "test-only; 123";
            boxes[1].Text = "test-only";
            save.PerformClick();
            check(dialog.DialogResult == DialogResult.None && store.Load() == null &&
                panel.Controls.OfType<Label>().Any(label => label.Text.Contains("不一致")), "密码不匹配时不退出、不保存");
            boxes[1].Text = boxes[0].Text;
            save.PerformClick();
            check(dialog.DialogResult == DialogResult.OK && store.Load() == "test-only; 123", "更正后保存加密副本");
            dialog.Close();

            using var change = new DashboardPasswordDialog(target, store, true)
                { Opacity = 0, ShowInTaskbar = false };
            change.Show();
            ((Button)change.CancelButton!).PerformClick();
            check(change.DialogResult == DialogResult.Cancel && store.Load() == "test-only; 123", "取消更新保留原值");
        });
        var thread = new Thread(run.RunSynchronously);
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        run.GetAwaiter().GetResult();
    }
}
#endif
