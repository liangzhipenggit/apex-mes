#if WINDOWS
using System.Security.Cryptography;
using Microsoft.Data.SqlClient;

namespace Mes.Dashboard.Web;

internal sealed class DashboardPasswordDialog : Form
{
    private readonly TextBox _password = PasswordBox("数据库密码");
    private readonly TextBox _confirm = PasswordBox("确认密码");
    private readonly Label _error = new()
    {
        AutoSize = true, ForeColor = Color.Firebrick, Margin = new Padding(0, 4, 0, 8)
    };

    // Web 宿主的入口不是 STA。仅在本机需要输入密码时创建桌面线程，支持剪贴板粘贴。
    internal static string? Prompt(SqlConnectionStringBuilder sql, DashboardPassword store, bool configureOnly)
    {
        var result = new TaskCompletionSource<string?>();
        var thread = new Thread(() =>
        {
            try
            {
                Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
                Application.EnableVisualStyles();
                using var dialog = new DashboardPasswordDialog(sql, store, configureOnly);
                result.SetResult(dialog.ShowDialog() == DialogResult.OK ? dialog._password.Text : null);
            }
            catch (Exception ex) { result.SetException(ex); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return result.Task.GetAwaiter().GetResult();
    }

    internal DashboardPasswordDialog(SqlConnectionStringBuilder sql, DashboardPassword store, bool configureOnly)
    {
        Text = "车间看板 · 数据库连接";
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96, 96);
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        BackColor = Color.White;
        ForeColor = Color.FromArgb(29, 48, 74);
        Font = new Font("Microsoft YaHei UI", 10);

        var panel = new TableLayoutPanel
        {
            ColumnCount = 1, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = new Padding(26, 20, 26, 20), Margin = Padding.Empty
        };
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 428));
        Controls.Add(panel);
        Label Caption(string text) => new()
        {
            Text = text, UseMnemonic = false, AutoSize = true, MaximumSize = new Size(428, 0),
            Margin = new Padding(0, 6, 0, 4)
        };
        var heading = Caption("配置看板数据库密码");
        heading.Font = new Font(Font.FontFamily, 15, FontStyle.Bold);
        var target = Caption($"服务器　{sql.DataSource}\n数据库　{sql.InitialCatalog}\n账　号　{sql.UserID}");
        target.ForeColor = Color.FromArgb(70, 93, 121);
        var hint = Caption("请输入此 SQL 账号的现有密码。仅在本机加密保存，不会修改数据库密码。");
        var reveal = new CheckBox { Text = "显示密码", AutoSize = true, Margin = new Padding(0, 8, 0, 0) };
        reveal.CheckedChanged += (_, _) =>
            _password.UseSystemPasswordChar = _confirm.UseSystemPasswordChar = !reveal.Checked;
        Deactivate += (_, _) => reveal.Checked = false;
        _password.TextChanged += (_, _) => _error.Text = "";
        _confirm.TextChanged += (_, _) => _error.Text = "";

        var actions = new FlowLayoutPanel
        {
            AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Dock = DockStyle.Fill, Margin = Padding.Empty
        };
        var save = new Button
        {
            Text = configureOnly ? "保存密码" : "保存并启动", Size = new Size(116, 38),
            BackColor = Color.FromArgb(21, 99, 213), ForeColor = Color.White, FlatStyle = FlatStyle.Flat
        };
        save.FlatAppearance.BorderSize = 0;
        var cancel = new Button { Text = "取消", DialogResult = DialogResult.Cancel, Size = new Size(88, 38) };
        actions.Controls.AddRange(save, cancel);
        panel.Controls.AddRange(heading, target, hint, Caption("数据库密码"), _password,
            Caption("确认密码"), _confirm, reveal, _error, actions);
        AcceptButton = save;
        CancelButton = cancel;
        Shown += (_, _) => _password.Focus();
        save.Click += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(_password.Text))
            {
                _error.Text = "请输入数据库密码。";
                _password.Focus();
                return;
            }
            if (_password.Text != _confirm.Text)
            {
                _error.Text = "两次密码不一致，请重新输入确认密码。";
                _confirm.Focus();
                _confirm.SelectAll();
                return;
            }
            try
            {
                store.Save(_password.Text);
                DialogResult = DialogResult.OK;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
            {
                _error.Text = "无法加密保存，请检查当前用户的本地目录权限。";
            }
        };
    }

    private static TextBox PasswordBox(string name) => new()
    {
        AccessibleName = name, UseSystemPasswordChar = true, Dock = DockStyle.Fill,
        Margin = new Padding(0, 2, 0, 6)
    };
}
#endif
