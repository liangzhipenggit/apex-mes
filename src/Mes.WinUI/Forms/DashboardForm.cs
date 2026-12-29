using System.Text.Json;
using Mes.BLL;
using Mes.Common;
using Mes.Models;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace Mes.WinUI;

public sealed class DashboardForm : SecureForm, ITabCloseGuard
{
    private const string DashboardHost = "dashboard.local";
    private readonly bool _designer;
    private readonly string _page;
    private readonly long _userId = AppSession.UserId;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly WebView2 _web = new() { Dock = DockStyle.Fill };
    private readonly Label _status = new()
    {
        Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter, Text = "正在加载看板…"
    };
    private Form? _fullscreen;
    private bool _htmlFullscreen;
    private bool _dirty;

    private Form Host => TopLevelControl as Form ?? this;
    private bool Allowed => AppSession.IsAuthenticated && AppSession.UserId == _userId &&
        AppSession.HasPermission(_designer ? DashboardPermissions.Design : DashboardPermissions.View);

    public DashboardForm(bool designer)
    {
        _designer = designer;
        _page = $"https://{DashboardHost}/index.html?mode={(designer ? "design" : "view")}";
        Text = designer ? "看板设计" : "看板展示";
        Controls.Add(_status);
        Controls.Add(_web);
        _web.KeyDown += OnFullscreenKeyDown;
    }

    public bool CanCloseTab() => !_dirty ||
        UiNotify.Confirm(_fullscreen ?? Host, "看板尚未保存，确定放弃修改吗？", "未保存的看板");

    protected override async void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        if (TopLevel) FormClosing += (_, args) => args.Cancel |= !CanCloseTab();
        if (!Allowed)
        {
            _status.Text = "当前账号没有访问此看板页面的权限。";
            return;
        }

        var folder = Path.Combine(AppContext.BaseDirectory, "Dashboard");
        if (!File.Exists(Path.Combine(folder, "index.html")))
        {
            _status.Text = "未找到看板资源，请检查程序目录下的 Dashboard 文件夹。";
            return;
        }

        try
        {
            _web.CreationProperties = new CoreWebView2CreationProperties
            {
                UserDataFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "IndustrialMES", "DashboardWebView2")
            };
            await _web.EnsureCoreWebView2Async();
            if (_lifetime.IsCancellationRequested) return;
            if (!Allowed)
            {
                _status.Text = "当前账号没有访问此看板页面的权限。";
                return;
            }

            _web.AllowExternalDrop = false;
            var core = _web.CoreWebView2;
            core.Settings.AreHostObjectsAllowed = false;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.AreBrowserAcceleratorKeysEnabled = false;
            core.Settings.IsWebMessageEnabled = true;
            core.SetVirtualHostNameToFolderMapping(DashboardHost, folder, CoreWebView2HostResourceAccessKind.Deny);

            // 只允许首次加载指定模式的入口；刷新也会丢失编辑状态。
            bool started = false;
            core.NavigationStarting += (_, args) =>
            {
                if (started || args.Uri != _page || !Allowed) args.Cancel = true;
                else started = true;
            };
            core.FrameNavigationStarting += (_, args) => args.Cancel = true;
            core.NewWindowRequested += (_, args) => args.Handled = true;
            core.LaunchingExternalUriScheme += (_, args) => args.Cancel = true;
            core.NavigationCompleted += (_, args) =>
            {
                if (_lifetime.IsCancellationRequested) return;
                if (args.IsSuccess && core.Source == _page) _status.Visible = false;
                else if (args.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled)
                    _status.Text = "看板加载失败，请检查看板资源后重新打开。";
            };
            core.ContainsFullScreenElementChanged += (_, _) =>
            {
                if (_lifetime.IsCancellationRequested) return;
                _htmlFullscreen = core.ContainsFullScreenElement;
                if (_htmlFullscreen && (!Allowed || core.Source != _page)) return;
                try { SetFullscreen(_htmlFullscreen); }
                catch (Exception ex) { ErrorLog.Write(ex, "切换看板全屏"); }
            };
            core.WebMessageReceived += OnWebMessage;
            core.Navigate(_page);
        }
        catch (Exception ex)
        {
            if (_lifetime.IsCancellationRequested) return;
            _status.Text = ex is WebView2RuntimeNotFoundException
                ? "请先安装 Microsoft Edge WebView2 运行时。"
                : "看板初始化失败，请重新打开。";
            ErrorLog.Write(ex, "初始化看板");
        }
    }

    private async void OnWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            if (_lifetime.IsCancellationRequested || e.Source != _page || _web.CoreWebView2.Source != _page) return;
            using var document = JsonDocument.Parse(e.WebMessageAsJson);
            var request = document.RootElement;
            if (request.ValueKind != JsonValueKind.Object ||
                !request.TryGetProperty("id", out var key) || key.ValueKind != JsonValueKind.Number ||
                !key.TryGetInt64(out long id)) return;

            object response = await DispatchAsync(id, request, _lifetime.Token);
            if (_lifetime.IsCancellationRequested || _web.CoreWebView2.Source != _page) return;
            if (!Allowed) response = Failure(id, 403, "没有访问权限。");
            string json;
            try { json = JsonSerializer.Serialize(response, JsonSerializerOptions.Web); }
            catch (Exception ex)
            {
                ErrorLog.Write(ex, "序列化看板响应");
                json = JsonSerializer.Serialize(Failure(id, 500, "无法返回看板数据。"));
            }
            _web.CoreWebView2.PostWebMessageAsJson(json);
        }
        catch (Exception ex)
        {
            if (!_lifetime.IsCancellationRequested) ErrorLog.Write(ex, "看板消息通信");
        }
    }

    private static object Failure(long id, int code, string error) => new { id, ok = false, error, code };

    private async Task<object> DispatchAsync(long id, JsonElement request, CancellationToken ct)
    {
        if (!Allowed) return Failure(id, 403, "没有访问权限。");
        if (!request.TryGetProperty("action", out var name) || name.ValueKind != JsonValueKind.String ||
            name.GetString() is not string action || string.IsNullOrWhiteSpace(action) ||
            !request.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Object)
            return Failure(id, 500, "看板请求格式不正确。");

        try
        {
            object? result;
            switch (action)
            {
                case "dirty":
                    if (!payload.TryGetProperty("value", out var value) ||
                        value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        return Failure(id, 500, "未保存状态必须是布尔值。");
                    result = _dirty = value.GetBoolean();
                    break;
                case "fullscreen":
                    SetFullscreen(_fullscreen == null);
                    result = _fullscreen != null;
                    break;
                default:
                    result = await DashboardService.DesktopAsync(action, payload, _designer, ct);
                    break;
            }
            return new { id, ok = true, result };
        }
        catch (UnauthorizedAccessException) { return Failure(id, 403, "没有执行此操作的权限。"); }
        catch (KeyNotFoundException) { return Failure(id, 404, "未找到请求的看板或数据。"); }
        catch (Exception ex) when (action != "fullscreen" && ex is ArgumentException or InvalidOperationException)
        {
            return Failure(id, 500, ex.Message);
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested) ErrorLog.Write(ex, "处理看板请求");
            return Failure(id, 500, "看板操作失败，请稍后重试。");
        }
    }

    private void SetFullscreen(bool enabled)
    {
        if (!enabled)
        {
            _fullscreen?.Close();
            return;
        }
        if (_fullscreen != null || !Visible) return;

        // 移动现有控件，保留页面、消息通道和未保存的布局。
        var window = new Form
        {
            Text = Text, FormBorderStyle = FormBorderStyle.None, ShowInTaskbar = false,
            StartPosition = FormStartPosition.Manual, Bounds = Screen.FromControl(_web).Bounds,
            KeyPreview = true
        };
        window.KeyDown += OnFullscreenKeyDown;
        window.FormClosing += (_, _) =>
        {
            _fullscreen = null;
            if (_lifetime.IsCancellationRequested) return;
            Controls.Add(_web);
            _web.Focus();
        };
        window.Show(Host);
        _fullscreen = window;
        window.Controls.Add(_web);
        _web.Focus();
    }

    private void OnFullscreenKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyCode != Keys.Escape || _fullscreen is not { } window) return;
        e.Handled = !_htmlFullscreen;
        // 等 WebView2 的同步键盘回调返回后再切换父窗口。
        BeginInvoke(() => { if (_fullscreen == window) window.Close(); });
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_lifetime.IsCancellationRequested)
        {
            _ = CancelPendingAsync();
            _fullscreen?.Dispose();
            _fullscreen = null;
        }
        base.Dispose(disposing);
    }

    private async Task CancelPendingAsync()
    {
        try { await _lifetime.CancelAsync(); }
        catch (Exception ex) { ErrorLog.Write(ex, "取消看板请求"); }
        finally { _lifetime.Dispose(); }
    }
}
