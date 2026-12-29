using System.Collections.Concurrent;
using Mes.Devices;
using Mes.Models;

// 使用独立的完整十六进制样帧，不复用被测驱动的组帧与 CRC 逻辑。
internal sealed class FakeSerial(params (string Request, string? Response)[] frames)
{
    private readonly ConcurrentQueue<(string Request, string? Response)> _frames = new(frames);
    private int _opens, _closes, _sends;
    public Action<int>? Sending { get; init; }
    public int Sends => _sends;

    public IRtuPort Open(DeviceConfig config)
    {
        Interlocked.Increment(ref _opens);
        return new FakePort(this);
    }

    public void Verify(int opens)
    {
        if (!_frames.IsEmpty || _sends != frames.Length || _opens != opens || _closes != opens)
            throw new Exception($"收发次数 {_sends}/{frames.Length}，开关次数 {_opens}/{_closes}，预期各 {opens} 次。");
    }

    private sealed class FakePort(FakeSerial owner) : IRtuPort
    {
        private byte[]? _reply;
        private int _offset;
        private bool _disposed;

        public void Send(byte[] frame)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            int index = Interlocked.Increment(ref owner._sends);
            string actual = Convert.ToHexString(frame);
            if (!owner._frames.TryDequeue(out var item) || item.Request != actual)
                throw new Exception($"第 {index} 帧预期 {item.Request}，实际 {actual}。");
            owner.Sending?.Invoke(index);
            _reply = item.Response is null ? null : Convert.FromHexString(item.Response);
            _offset = 0;
        }

        public int Read(byte[] buffer, int offset, int count, int timeoutMs)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (timeoutMs is <= 0 or > 1000 || count <= 0) throw new Exception("读取参数错误。");
            if (_reply == null) throw new TimeoutException("模拟响应超时。");
            if (_offset == _reply.Length) return 0;
            buffer[offset] = _reply[_offset++]; // 每次只返回一字节，模拟拆包。
            return 1;
        }

        public void Dispose()
        {
            _disposed = true;
            Interlocked.Increment(ref owner._closes);
        }
    }
}
