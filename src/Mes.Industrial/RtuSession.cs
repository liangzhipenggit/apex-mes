using System.Buffers.Binary;
using System.Diagnostics;
using Mes.Models;

namespace Mes.Devices;

internal sealed class RtuSession(IRtuPort port, DeviceConfig config, CancellationToken ct)
    : IModbusReader, IModbusWriter
{
    private const int ResponseTimeoutMs = 1000;
    // 每帧前至少静默 3.5 个字符（按最长 12 位计算）；高速总线至少 1.75 ms。
    private readonly int _silenceMs = Math.Max(2, (int)Math.Ceiling(42000d / config.Baud));

    public bool ReadCoil(ushort address) => Exchange(1, address, 1)[3] switch
    {
        0 => false,
        1 => true,
        _ => throw new InvalidDataException("线圈响应的填充位不为零。")
    };

    public ushort ReadRegister(ushort address) =>
        BinaryPrimitives.ReadUInt16BigEndian(Exchange(3, address, 1).AsSpan(3));

    public void WriteCoil(ushort address, bool value) => Exchange(5, address, value ? (ushort)0xff00 : (ushort)0);

    public void WriteRegister(ushort address, ushort value) => Exchange(6, address, value);

    private byte[] Exchange(byte function, ushort address, ushort argument)
    {
        byte[] request = new byte[8];
        request[0] = (byte)config.Station;
        request[1] = function;
        BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(2), address);
        BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(4), argument);
        BinaryPrimitives.WriteUInt16LittleEndian(request.AsSpan(6), Crc(request.AsSpan(0, 6)));

        Thread.Sleep(_silenceMs);
        ct.ThrowIfCancellationRequested();
        port.Send(request);

        // 异常帧只有 5 字节；先收头，再按功能码收取固定长度，不能信任对端的长度字段。
        byte[] response = new byte[8];
        long start = Stopwatch.GetTimestamp();
        int received = 0;
        void ReceiveTo(int length)
        {
            while (received < length)
            {
                ct.ThrowIfCancellationRequested();
                int remaining = ResponseTimeoutMs - (int)Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                if (remaining <= 0) throw new TimeoutException("Modbus RTU 响应超时。");
                int read = port.Read(response, received, length - received, remaining);
                if (read <= 0) throw new EndOfStreamException("串口响应中断。");
                received += read;
            }
        }

        ReceiveTo(3);
        if (response[0] != request[0])
            throw new InvalidDataException("Modbus 响应站号不符。");
        bool exception = response[1] == (function | 0x80);
        if (!exception && response[1] != function)
            throw new InvalidDataException("Modbus 响应功能码不符。");
        int bytes = function switch { 1 => 1, 3 => 2, _ => 0 };
        if (!exception && bytes != 0 && response[2] != bytes)
            throw new InvalidDataException("Modbus 数据字节数不符。");
        int size = exception ? 5 : bytes == 0 ? 8 : 5 + bytes;
        ReceiveTo(size);
        if (BinaryPrimitives.ReadUInt16LittleEndian(response.AsSpan(size - 2)) != Crc(response.AsSpan(0, size - 2)))
            throw new InvalidDataException("Modbus 响应 CRC 错误。");
        if (exception)
            throw new IOException($"Modbus 站号 {config.Station} 功能码 0x{function:X2} 返回异常码 0x{response[2]:X2}。");
        if (bytes == 0 && !request.AsSpan().SequenceEqual(response))
            throw new InvalidDataException("Modbus 写入应答的地址或数值不符。");
        return response;
    }

    private static ushort Crc(ReadOnlySpan<byte> data)
    {
        ushort crc = 0xffff;
        foreach (byte b in data)
        {
            crc ^= b;
            for (int i = 0; i < 8; i++)
                crc = (ushort)((crc >> 1) ^ ((crc & 1) != 0 ? 0xa001 : 0));
        }
        return crc;
    }
}
