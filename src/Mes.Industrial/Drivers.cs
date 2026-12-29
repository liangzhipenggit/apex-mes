using Mes.Models;

namespace Mes.Devices;

/// <summary>驱动在端口队列内同步执行，不能保留会话；不同端口可并发调用同一驱动。</summary>
public interface IDeviceReader
{
    void Validate(DeviceConfig config);
    decimal Read(IModbusReader session, DevicePoint point);
}

/// <summary>可选的写能力。只发送一次，回读由 DeviceBus 在同一会话内执行。</summary>
public interface IDeviceWriter
{
    void ValidateWrite(DevicePoint point, decimal value);
    void Write(IModbusWriter session, DevicePoint point, decimal value);
}

public interface IModbusReader
{
    bool ReadCoil(ushort address);
    ushort ReadRegister(ushort address);
}

public interface IModbusWriter
{
    void WriteCoil(ushort address, bool value);
    void WriteRegister(ushort address, ushort value);
}

internal sealed class Hz8706 : IDeviceReader
{
    public void Validate(DeviceConfig config)
    {
        // 记录相等性同时约束地址、类型、单位、倍率、上下限和只读标志。
        if (!config.Points.OrderBy(p => p.Address).SequenceEqual(Industrial.HzPoints()))
            throw new ArgumentException("HZ8706-485 仅支持固定的温度和湿度只读点。");
    }

    public decimal Read(IModbusReader session, DevicePoint point)
    {
        ushort raw = session.ReadRegister((ushort)point.Address);
        return point.Address == 1 ? unchecked((short)raw) / 10m : raw / 10m;
    }
}

internal sealed class ModbusPlc : IDeviceReader, IDeviceWriter
{
    public void Validate(DeviceConfig config)
    {
        var addresses = new HashSet<(bool Coil, int Address)>();
        foreach (var point in config.Points)
        {
            if (!addresses.Add((point.Type == "Coil", point.Address)))
                throw new ArgumentException($"点位 {point.Code} 的地址重复。");
            if (point.Scale <= 0 || decimal.Round(point.Scale, 6) != point.Scale)
                throw new ArgumentException($"点位 {point.Code} 的倍率必须为正数，最多 6 位小数。");

            (int low, int high) = point.Type switch
            {
                "Coil" when point.Scale == 1m => (0, 1),
                "Coil" => throw new ArgumentException("线圈倍率必须为 1。"),
                "UInt16" => (0, ushort.MaxValue),
                "Int16" => (short.MinValue, short.MaxValue),
                _ => throw new ArgumentException($"点位 {point.Code} 的类型必须为 Coil、UInt16 或 Int16。")
            };
            // 采样和指令都以 DECIMAL(24,6) 入库，必须能保存整个原始量程。
            if (point.Scale > 999999999999999999.999999m / Math.Max(-low, high))
                throw new ArgumentException($"点位 {point.Code} 的倍率过大。");
            decimal min = point.Min ?? low * point.Scale;
            decimal max = point.Max ?? high * point.Scale;
            if (min < low * point.Scale || max > high * point.Scale || min > max ||
                decimal.Ceiling(min / point.Scale) > decimal.Floor(max / point.Scale))
                throw new ArgumentException($"点位 {point.Code} 的上下限超出类型范围或没有可表示的值。");
        }
    }

    public decimal Read(IModbusReader session, DevicePoint point)
    {
        var address = (ushort)point.Address;
        if (point.Type == "Coil")
            return session.ReadCoil(address) ? 1m : 0m;
        ushort raw = session.ReadRegister(address);
        int number = point.Type == "Int16" ? unchecked((short)raw) : raw;
        return number * point.Scale;
    }

    public void ValidateWrite(DevicePoint point, decimal value)
    {
        if (value < point.Min || value > point.Max)
            throw new ArgumentOutOfRangeException(nameof(value), $"写入值超出点位 {point.Code} 的上下限。");
        if (point.Type == "Coil")
        {
            if (value is not (0m or 1m))
                throw new ArgumentException("线圈只能写入 0 或 1。");
            return;
        }

        int low = point.Type == "Int16" ? short.MinValue : 0;
        int high = point.Type == "Int16" ? short.MaxValue : ushort.MaxValue;
        if (value < low * point.Scale || value > high * point.Scale || value % point.Scale != 0)
            throw new ArgumentOutOfRangeException(nameof(value), "写入值无法按倍率精确转换为目标寄存器值。");
    }

    public void Write(IModbusWriter session, DevicePoint point, decimal value)
    {
        var address = (ushort)point.Address;
        if (point.Type == "Coil")
            session.WriteCoil(address, value == 1m);
        else
            session.WriteRegister(address, unchecked((ushort)(int)(value / point.Scale)));
    }
}
