using DebuggingTool.Database.Entity;
using DebuggingTool.PLC;
using S7.Net;
using S7.Net.Types;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace DebuggingTool.PLC;

public enum StringEncoding
{
    ASCII,
    UTF8,
    Unicode,
}

public static class S7PlcExtension
{
    #region 批量读取核心方法
    public static Task BatchRead(this Plc plc, List<PointBase> points)
    {
        var targets = points.Select(point => new ReadTarget(point.MemoryArea,
            point.MemoryArea == DataType.DataBlock ? point.DB : 0, point.StartAddress,
            point.Length, point.BitAddress, point.DataType,
            point is Point<string> stringPoint ? stringPoint.Encoding : StringEncoding.ASCII,
            point.SetValue));
        return BuildPlan(targets, plc.MaxPDUSize).ReadAsync(plc, default);
    }

    public static Task BatchRead(this Plc plc, List<MonitorItem> points) =>
        CreateReadPlan(points, plc.MaxPDUSize).ReadAsync(plc, default);

    internal static int GetPointLength(MonitorItem point)
    {
        var type = GetTypeFromVarType(point.VarType);
        int length = type == typeof(string) ? point.Count : GetMinBytesRequired(type);
        if (type == typeof(string) && length is < 2 or > 256)
            throw new ArgumentException("STRING 总长度须为 2–256 字节（含两个头字节）");
        if (point.StartByteAdr < 0 || (long)point.StartByteAdr + length > 0x200000)
            throw new ArgumentException("点位地址超出范围");
        if (point.DataType == DataType.DataBlock && point.DB is < 1 or > ushort.MaxValue)
            throw new ArgumentException("DB 编号须为 1–65535");
        if (type == typeof(bool))
            ValidateBitAddress(point.BitAdr);
        return length;
    }

    internal sealed record ReadTarget(DataType Area, int Db, int Start, int Length,
        int Bit, Type Type, StringEncoding Encoding, Action<object> SetValue, Action<string>? SetReadError = null);

    internal sealed record ReadBlock(DataType Area, int Db, int Start, int Length, ReadTarget[] Targets);

    internal sealed record ReadPlan(List<ReadBlock> Blocks)
    {
        internal async Task ReadAsync(Plc plc, CancellationToken token)
        {
            foreach (var block in Blocks)
            {
                var bytes = await plc.ReadBytesAsync(block.Area, block.Db, block.Start, block.Length, token)
                    .ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                foreach (var target in block.Targets)
                {
                    int offset = target.Start - block.Start;
                    object value;
                    try
                    {
                        value = target.Type == typeof(string)
                            ? ExtractStringValue(bytes, offset, target.Length, target.Encoding)
                            : ExtractValueFromBytes(bytes, offset, target.Length, target.Bit, target.Type);
                    }
                    catch (FormatException ex) when (target.SetReadError != null)
                    {
                        target.SetReadError(ex.Message);
                        continue;
                    }
                    target.SetValue(value);
                }
            }
        }
    }

    internal static ReadPlan CreateReadPlan(IEnumerable<MonitorItem> points, int pduSize)
    {
        var targets = new List<ReadTarget>();
        foreach (var point in points)
        {
            try
            {
                targets.Add(new ReadTarget(point.DataType, point.DataType == DataType.DataBlock ? point.DB : 0,
                    point.StartByteAdr, GetPointLength(point), point.BitAdr, GetTypeFromVarType(point.VarType),
                    StringEncoding.ASCII, value => point.Value = value, error => point.Value = $"读取失败：{error}"));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
            {
                point.Value = $"配置无效：{ex.Message}";
            }
        }
        return BuildPlan(targets, pduSize);
    }

    private static ReadPlan BuildPlan(IEnumerable<ReadTarget> targets, int pduSize)
    {
        const int maxGap = 16;
        var blocks = new List<ReadBlock>();
        foreach (var group in targets.GroupBy(target => (target.Area, target.Db)))
        {
            var pending = new List<ReadTarget>();
            int start = 0, end = 0;
            void Flush()
            {
                if (pending.Count == 0) return;
                blocks.Add(new ReadBlock(group.Key.Area, group.Key.Db, start, end - start, pending.ToArray()));
                pending.Clear();
            }
            foreach (var target in group.OrderBy(target => target.Start))
            {
                if (target.Length <= 0 || target.Start < 0)
                    throw new ArgumentException("点位地址或长度无效");
                int targetEnd = checked(target.Start + target.Length);
                if (pending.Count > 0 && (target.Start - end > maxGap || targetEnd - start > pduSize - 18))
                    Flush();
                if (pending.Count == 0)
                {
                    start = target.Start;
                    end = targetEnd;
                }
                end = Math.Max(end, targetEnd);
                pending.Add(target);
            }
            Flush();
        }
        return new ReadPlan(blocks);
    }

    #endregion

    #region 类型转换辅助方法

    private static Type GetTypeFromVarType(VarType varType)
    {
        return varType switch
        {
            VarType.Bit => typeof(bool),
            VarType.Byte => typeof(byte),
            VarType.Word => typeof(ushort),
            VarType.DWord => typeof(uint),
            VarType.Int => typeof(short),
            VarType.DInt => typeof(int),
            VarType.Real => typeof(float),
            VarType.LReal => typeof(double),
            VarType.String or VarType.S7String => typeof(string),
            VarType.Timer => typeof(ushort),
            VarType.Counter => typeof(ushort),
            _ => throw new NotSupportedException($"不支持的VarType: {varType}"),
        };
    }

    private static string ExtractStringValue(byte[] bytes, int offset, int length, StringEncoding encoding)
    {
        if (length < 2 || bytes[offset + 1] > bytes[offset] || bytes[offset + 1] > length - 2)
            throw new FormatException("STRING 头部长度与点位配置不符");
        var decoder = encoding switch
        {
            StringEncoding.UTF8 => Encoding.UTF8,
            StringEncoding.Unicode => Encoding.BigEndianUnicode,
            _ => Encoding.ASCII
        };
        return decoder.GetString(bytes, offset + 2, bytes[offset + 1]);
    }

    private static byte[] EncodeString(string value, int totalLength)
    {
        if (totalLength is < 2 or > 256)
            throw new ArgumentOutOfRangeException(nameof(totalLength), "STRING 总长度须为 2–256 字节");
        return S7String.ToByteArray(value, totalLength - 2);
    }

    #endregion

    #region 核心值提取方法

    public static object ExtractValueFromBytes(
        byte[] bytes,
        int offset,
        int length,
        int bitAddress,
        Type targetType
    )
    {
        ValidateInput(bytes, offset, length, targetType);

        if (targetType == typeof(bool))
            return ExtractBit(bytes, offset, bitAddress);

        byte[] buffer = ExtractBuffer(bytes, offset, length, targetType);

        return targetType switch
        {
            Type t when t == typeof(byte) => buffer[0],
            Type t when t == typeof(sbyte) => (sbyte)buffer[0],
            Type t when t == typeof(short) => BitConverter.ToInt16(buffer, 0),
            Type t when t == typeof(ushort) => BitConverter.ToUInt16(buffer, 0),
            Type t when t == typeof(int) => BitConverter.ToInt32(buffer, 0),
            Type t when t == typeof(uint) => BitConverter.ToUInt32(buffer, 0),
            Type t when t == typeof(long) => BitConverter.ToInt64(buffer, 0),
            Type t when t == typeof(ulong) => BitConverter.ToUInt64(buffer, 0),
            Type t when t == typeof(float) => BitConverter.ToSingle(buffer, 0),
            Type t when t == typeof(double) => BitConverter.ToDouble(buffer, 0),
            Type t when t == typeof(byte[]) => buffer,
            _ => throw new NotSupportedException($"不支持的类型: {targetType}"),
        };
    }

    private static bool ExtractBit(byte[] bytes, int offset, int bitAddress)
    {
        ValidateBitAddress(bitAddress);
        byte mask = (byte)(1 << bitAddress);
        return (bytes[offset] & mask) != 0;
    }

    private static byte[] ExtractBuffer(byte[] bytes, int offset, int length, Type targetType)
    {
        byte[] buffer = new byte[length];
        Array.Copy(bytes, offset, buffer, 0, length);

        if (length > 1 && BitConverter.IsLittleEndian && !IsByteArrayType(targetType))
        {
            Array.Reverse(buffer);
        }

        return buffer;
    }

    #endregion

    #region 验证方法

    private static void ValidateInput(byte[] bytes, int offset, int length, Type targetType)
    {
        if (bytes == null || bytes.Length == 0)
            throw new ArgumentNullException(nameof(bytes));

        if (offset < 0 || offset >= bytes.Length)
            throw new ArgumentOutOfRangeException(nameof(offset));

        int minLength = GetMinBytesRequired(targetType);
        if (length < minLength)
        {
            throw new ArgumentException(
                $"{targetType.Name}需要至少{minLength}字节，但指定了{length}字节"
            );
        }

        if (offset + length > bytes.Length)
        {
            throw new ArgumentOutOfRangeException(
                $"数据范围越界：偏移量{offset}，长度{length}，总长度{bytes.Length}"
            );
        }
    }

    private static void ValidateBitAddress(int bitAddress)
    {
        if (bitAddress < 0 || bitAddress > 7)
            throw new ArgumentOutOfRangeException(nameof(bitAddress), "位地址必须在0-7之间");
    }

    private static int GetMinBytesRequired(Type targetType)
    {
        return targetType switch
        {
            Type t when t == typeof(bool) => 1,
            Type t when t == typeof(byte) => 1,
            Type t when t == typeof(sbyte) => 1,
            Type t when t == typeof(short) => 2,
            Type t when t == typeof(ushort) => 2,
            Type t when t == typeof(int) => 4,
            Type t when t == typeof(uint) => 4,
            Type t when t == typeof(long) => 8,
            Type t when t == typeof(ulong) => 8,
            Type t when t == typeof(float) => 4,
            Type t when t == typeof(double) => 8,
            Type t when t == typeof(byte[]) => 1,
            Type t when t == typeof(string) => 2,
            _ => 1,
        };
    }

    private static bool IsByteArrayType(Type targetType)
    {
        return targetType == typeof(byte[]) || targetType == typeof(string);
    }

    #endregion

    #region 单点读取方法

    public static async Task<string> ReadString(
        this Plc plc,
        int dbNum,
        int startAddress,
        int maxStringLength = 254,
        StringEncoding encoding = StringEncoding.ASCII
    )
    {
        if (!plc.IsConnected)
            throw new Exception("PLC未连接，无法读取");

        if (maxStringLength is < 0 or > 254)
            throw new ArgumentOutOfRangeException(nameof(maxStringLength));
        var bytes = await plc.ReadBytesAsync(DataType.DataBlock, dbNum, startAddress, maxStringLength + 2)
            .ConfigureAwait(false);
        return ExtractStringValue(bytes, 0, bytes.Length, encoding);
    }

    public static async Task<T> ReadByType<T>(
        this Plc plc,
        int dbNum,
        int startAddress,
        int length,
        int bitAddress = 0
    )
        where T : struct
    {
        if (!plc.IsConnected)
            throw new Exception("PLC未连接，无法读取");

        Type targetType = typeof(T);
        int minBytesRequired = GetMinBytesRequired(targetType);

        if (length < minBytesRequired)
        {
            throw new ArgumentException(
                $"{targetType.Name}需要至少{minBytesRequired}字节，但指定了{length}字节"
            );
        }

        byte[] data = await plc.ReadBytesAsync(DataType.DataBlock, dbNum, startAddress, length)
            .ConfigureAwait(false);

        if (data == null || data.Length < length)
            throw new Exception($"读取数据失败，预期{length}字节，实际{data?.Length ?? 0}字节");

        return (T)ExtractValueFromBytes(data, 0, length, bitAddress, targetType);
    }

    #endregion

    #region PLC写入方法

    /// <summary>
    /// 根据MonitorItem配置向PLC写入字符串值
    /// </summary>
    public static Task WriteValue(this Plc plc, MonitorItem monitorItem, string writeValue,
        CancellationToken token = default)
    {
        int length = GetPointLength(monitorItem);
        int db = monitorItem.DataType == DataType.DataBlock ? monitorItem.DB : 0;
        if (monitorItem.VarType is VarType.String or VarType.S7String)
            return plc.WriteBytesAsync(monitorItem.DataType, db, monitorItem.StartByteAdr,
                EncodeString(writeValue, length), token);
        var value = ConvertWriteValue(monitorItem.VarType, writeValue);
        return plc.WriteAsync(monitorItem.DataType, db, monitorItem.StartByteAdr, value,
            monitorItem.VarType == VarType.Bit ? monitorItem.BitAdr : -1, token);
    }

    /// <summary>
    /// 根据VarType转换WriteValue字符串为对应的数据类型
    /// </summary>
    private static object ConvertWriteValue(VarType varType, string writeValue)
    {
        return varType switch
        {
            VarType.Bit => Convert.ToBoolean(writeValue),
            VarType.Byte => Convert.ToByte(writeValue),
            VarType.Word => Convert.ToUInt16(writeValue),
            VarType.DWord => Convert.ToUInt32(writeValue),
            VarType.Int => Convert.ToInt16(writeValue),
            VarType.DInt => Convert.ToInt32(writeValue),
            VarType.Real => Convert.ToSingle(writeValue),
            VarType.LReal => Convert.ToDouble(writeValue),
            VarType.String => writeValue,
            VarType.Timer => Convert.ToUInt16(writeValue),
            VarType.Counter => Convert.ToUInt16(writeValue),
            _ => throw new NotSupportedException($"不支持的VarType: {varType}"),
        };
    }

    public static async Task WriteValue<T>(
        this Plc plc,
        int db,
        int startAddress,
        int length,
        byte bitAddress,
        T t
    )
    {
        if (!plc.IsConnected)
            throw new Exception("PLC未连接，无法写入");

        if (t is null)
            throw new ArgumentException("写入值不能为空");

        var varType = GetVarType<T>();

        if (varType == VarType.String)
        {
            var bytes = EncodeString((string)(object)t, length);
            await plc.WriteBytesAsync(DataType.DataBlock, db, startAddress, bytes)
                .ConfigureAwait(false);
        }
        else
        {
            var dataItem = new DataItem
            {
                DataType = DataType.DataBlock,
                DB = db,
                StartByteAdr = startAddress,
                VarType = varType,
                BitAdr = bitAddress,
                Count = length,
                Value = t,
            };

            await plc.WriteAsync(new DataItem[1] { dataItem }).ConfigureAwait(false);
        }
    }

    public static VarType GetVarType<T>()
    {
        return typeof(T) switch
        {
            var t when t == typeof(bool) => VarType.Bit,
            var t when t == typeof(byte) => VarType.Byte,
            var t when t == typeof(short) => VarType.Int,
            var t when t == typeof(ushort) => VarType.Word,
            var t when t == typeof(int) => VarType.DInt,
            var t when t == typeof(uint) => VarType.DWord,
            var t when t == typeof(float) => VarType.Real,
            var t when t == typeof(double) => VarType.LReal, // 如果扩展了 LReal
            var t when t == typeof(string) => VarType.String,
            _ => throw new NotSupportedException($"不支持的类型: {typeof(T).Name}"),
        };
    }

    #endregion
}
