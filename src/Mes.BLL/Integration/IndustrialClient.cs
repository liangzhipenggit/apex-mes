using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Mes.Common;
using Mes.Models;

namespace Mes.BLL;

public sealed class IndustrialRejection(string message) : InvalidOperationException(message);

public sealed class IndustrialClient(string address, bool demo)
{
    // 系统代理可能拦截 localhost 的 TLS 握手，仅回环地址直连。
    private static readonly HttpClient LoopbackHttp = CreateHttpClient(useProxy: false);
    private static readonly HttpClient RemoteHttp = CreateHttpClient(useProxy: true);

    private static HttpClient CreateHttpClient(bool useProxy) => new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseProxy = useProxy
    })
    {
        Timeout = TimeSpan.FromSeconds(20)
    };

    private readonly DemoDevices? _demo = demo ? new() : null;
    private string? _token;
    private int _generation;
    public bool Connected => _demo != null || _token != null;
    public IReadOnlyList<DeviceSample> DemoSamples => _demo?.Samples ?? [];

    public async Task LoginAsync(Credentials credentials)
    {
        if (!AppSession.IsAuthenticated || !string.Equals(credentials.Account, AppSession.UserName, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("必须使用当前 MES 登录账号。");
        if (_demo != null) return;
        int generation = _generation;
        using var response = await SendAsync("login", credentials);
        var token = await response.Content.ReadFromJsonAsync<string>();
        if (generation == _generation) _token = token;
    }

    public async Task LogoutAsync()
    {
        _generation++;
        if (_token == null) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try { using var response = await SendAsync("logout", new { }, timeout.Token); }
        catch (Exception ex) { ErrorLog.Write(ex, "退出工业互联服务"); }
        finally { _token = null; }
    }

    private async Task<HttpResponseMessage> SendAsync(string path, object? body, CancellationToken ct = default)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var root) || root.Scheme != Uri.UriSchemeHttps)
            throw new InvalidOperationException("请配置 Industrial:ServiceUrl 为 HTTPS 采集服务地址。");
        var token = _token;
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, new Uri(root, "/" + path));
        if (path != "login")
        {
            if (token == null) throw new UnauthorizedAccessException("请登录采集服务。");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        if (body != null) request.Content = JsonContent.Create(body, body.GetType());
        var http = root.IsLoopback ? LoopbackHttp : RemoteHttp;
        var response = await http.SendAsync(request, ct);
        if (response.IsSuccessStatusCode) return response;
        using (response)
        {
            if (response.StatusCode == HttpStatusCode.Unauthorized && token == _token) _token = null;
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
                throw new IndustrialRejection("请求过于频繁，请稍后再试。");
            var message = response.Content.Headers.ContentType?.MediaType == "application/json"
                ? await response.Content.ReadFromJsonAsync<string>(ct) : null;
            if (message != null && response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                    or HttpStatusCode.Conflict or HttpStatusCode.BadRequest)
                throw new IndustrialRejection(message);
            throw new InvalidOperationException(message ?? $"采集服务返回 {(int)response.StatusCode}。");
        }
    }

    private async Task<T> GetResultAsync<T>(string path, object? action = null)
    {
        using var response = await SendAsync(path, action);
        return await response.Content.ReadFromJsonAsync<T>() ?? throw new InvalidDataException("服务未返回结果。");
    }

    public Task<IndustrialStatus> StatusAsync() => _demo == null
        ? GetResultAsync<IndustrialStatus>("status") : Task.FromResult(_demo.Status());

    public async Task SaveAsync(DeviceConfig config)
    {
        if (_demo != null) { _demo.Save(config); return; }
        using var response = await SendAsync("devices", config);
    }

    public Task<DeviceState> ProbeAsync(DeviceAction request) => _demo == null
        ? GetResultAsync<DeviceState>("probe", request) : Task.FromResult(_demo.Probe(request));

    public async Task RunAsync(RunRequest request)
    {
        if (_demo != null) { _demo.Run(request); return; }
        using var response = await SendAsync("run", request);
    }

    public async Task<PlcResult> WriteAsync(PlcRequest request)
    {
        if (_demo != null) return await _demo.WriteAsync(request);
        try { return await GetResultAsync<PlcResult>("write", request); }
        catch (Exception ex) when (ex is not (InvalidOperationException or UnauthorizedAccessException))
        {
            throw new IOException($"指令 {request.Id} 结果未知，请现场核实，勿重复下发。", ex);
        }
    }
}
