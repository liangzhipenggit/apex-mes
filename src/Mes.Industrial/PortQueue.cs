using System.IO.Ports;
using Mes.Models;

namespace Mes.Devices;

internal interface IRtuPort : IDisposable
{
    void Send(byte[] frame);
    int Read(byte[] buffer, int offset, int count, int timeoutMs);
}

internal sealed class SerialRtuPort : IRtuPort
{
    private readonly SerialPort _port;

    public SerialRtuPort(DeviceConfig config)
    {
        _port = new SerialPort(config.Port.ToUpperInvariant(), config.Baud,
            Enum.Parse<Parity>(config.Parity), 8, (StopBits)config.StopBits)
        {
            WriteTimeout = 1000
        };
        try { _port.Open(); }
        catch
        {
            _port.Dispose();
            throw;
        }
    }

    public void Send(byte[] frame)
    {
        _port.DiscardInBuffer();
        _port.Write(frame, 0, frame.Length);
    }

    public int Read(byte[] buffer, int offset, int count, int timeoutMs)
    {
        _port.ReadTimeout = timeoutMs;
        return _port.Read(buffer, offset, count);
    }

    public void Dispose() => _port.Dispose();
}

internal sealed class PortQueue(Func<DeviceConfig, IRtuPort> open) : IDisposable
{
    private readonly SemaphoreSlim _queue = new(1, 1);
    private readonly CancellationTokenSource _shutdown = new();
    private IRtuPort? _port;
    private (int Baud, string Parity, int StopBits) _settings;

    public async Task<T> RunAsync<T>(DeviceConfig config, Func<RtuSession, T> operation, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdown.Token);
        var token = linked.Token;
        await _queue.WaitAsync(token).ConfigureAwait(false);
        try
        {
            // SerialPort 的同步读写支持硬超时。不能只取消等待、让旧 I/O 继续占用端口。
            return await Task.Run(() =>
            {
                var settings = (config.Baud, config.Parity, config.StopBits);
                if (_settings != settings)
                {
                    Disconnect();
                    _settings = settings;
                }
                _port ??= open(config);
                return operation(new RtuSession(_port, config, token));
            }, token).ConfigureAwait(false);
        }
        catch
        {
            // 失败的操作原样返回；只允许下一次独立请求重新打开端口。
            Disconnect();
            throw;
        }
        finally
        {
            _queue.Release();
        }
    }

    public async Task CloseAsync()
    {
        await _queue.WaitAsync().ConfigureAwait(false);
        try { Disconnect(); }
        finally { _queue.Release(); }
    }

    private void Disconnect()
    {
        var port = _port;
        _port = null;
        try { port?.Dispose(); }
        catch (IOException) { /* 拔线后关闭可能再次失败，保留原始通信错误。 */ }
    }

    public void Dispose()
    {
        _shutdown.Cancel();
        _queue.Wait();
        try { Disconnect(); }
        finally
        {
            _queue.Release();
            _shutdown.Dispose();
        }
    }
}
