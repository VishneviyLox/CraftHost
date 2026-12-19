using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace CraftHost.Services;

public enum NbtTagType : byte
{
    End = 0,
    Byte = 1,
    Short = 2,
    Int = 3,
    Long = 4,
    Float = 5,
    Double = 6,
    ByteArray = 7,
    String = 8,
    List = 9,
    Compound = 10,
    IntArray = 11,
    LongArray = 12
}

public abstract class NbtTag
{
    public abstract NbtTagType Type { get; }
    public abstract NbtTag Clone();
}

public sealed class NbtByte : NbtTag
{
    public sbyte Value { get; set; }
    public NbtByte(sbyte value = 0) => Value = value;
    public override NbtTagType Type => NbtTagType.Byte;
    public override NbtTag Clone() => new NbtByte(Value);
}

public sealed class NbtShort : NbtTag
{
    public short Value { get; set; }
    public NbtShort(short value = 0) => Value = value;
    public override NbtTagType Type => NbtTagType.Short;
    public override NbtTag Clone() => new NbtShort(Value);
}

public sealed class NbtInt : NbtTag
{
    public int Value { get; set; }
    public NbtInt(int value = 0) => Value = value;
    public override NbtTagType Type => NbtTagType.Int;
    public override NbtTag Clone() => new NbtInt(Value);
}

public sealed class NbtLong : NbtTag
{
    public long Value { get; set; }
    public NbtLong(long value = 0) => Value = value;
    public override NbtTagType Type => NbtTagType.Long;
    public override NbtTag Clone() => new NbtLong(Value);
}

public sealed class NbtFloat : NbtTag
{
    public float Value { get; set; }
    public NbtFloat(float value = 0) => Value = value;
    public override NbtTagType Type => NbtTagType.Float;
    public override NbtTag Clone() => new NbtFloat(Value);
}

public sealed class NbtDouble : NbtTag
{
    public double Value { get; set; }
    public NbtDouble(double value = 0) => Value = value;
    public override NbtTagType Type => NbtTagType.Double;
    public override NbtTag Clone() => new NbtDouble(Value);
}

public sealed class NbtByteArray : NbtTag
{
    public byte[] Value { get; set; }
    public NbtByteArray(byte[]? value = null) => Value = value ?? Array.Empty<byte>();
    public override NbtTagType Type => NbtTagType.ByteArray;
    public override NbtTag Clone() => new NbtByteArray((byte[])Value.Clone());
}

public sealed class NbtString : NbtTag
{
    public string Value { get; set; }
    public NbtString(string value = "") => Value = value;
    public override NbtTagType Type => NbtTagType.String;
    public override NbtTag Clone() => new NbtString(Value);
}

public sealed class NbtIntArray : NbtTag
{
    public int[] Value { get; set; }
    public NbtIntArray(int[]? value = null) => Value = value ?? Array.Empty<int>();
    public override NbtTagType Type => NbtTagType.IntArray;
    public override NbtTag Clone() => new NbtIntArray((int[])Value.Clone());
}

public sealed class NbtLongArray : NbtTag
{
    public long[] Value { get; set; }
    public NbtLongArray(long[]? value = null) => Value = value ?? Array.Empty<long>();
    public override NbtTagType Type => NbtTagType.LongArray;
    public override NbtTag Clone() => new NbtLongArray((long[])Value.Clone());
}

public sealed class NbtList : NbtTag
{
    public NbtTagType ElementType { get; set; } = NbtTagType.End;
    public List<NbtTag> Items { get; } = new();

    public NbtList() { }

    public NbtList(NbtTagType elementType, IEnumerable<NbtTag>? items = null)
    {
        ElementType = elementType;
        if (items != null) Items.AddRange(items);
    }

    public override NbtTagType Type => NbtTagType.List;

    public override NbtTag Clone()
    {
        var copy = new NbtList(ElementType);
        foreach (NbtTag item in Items) copy.Items.Add(item.Clone());
        return copy;
    }
}

public sealed class NbtCompound : NbtTag
{
    private readonly Dictionary<string, NbtTag> _values = new(StringComparer.Ordinal);

    public override NbtTagType Type => NbtTagType.Compound;
    public IReadOnlyDictionary<string, NbtTag> Values => _values;

    public bool Contains(string name) => _values.ContainsKey(name);
    public NbtTag? Get(string name) => _values.TryGetValue(name, out NbtTag? value) ? value : null;
    public void Set(string name, NbtTag tag) => _values[name] = tag;
    public bool Remove(string name) => _values.Remove(name);

    public NbtCompound? GetCompound(string name) => Get(name) as NbtCompound;
    public NbtList? GetList(string name) => Get(name) as NbtList;
    public string GetString(string name, string defaultValue = "") => Get(name) is NbtString s ? s.Value : defaultValue;
    public int GetInt(string name, int defaultValue = 0) => Get(name) is NbtInt i ? i.Value : defaultValue;
    public long GetLong(string name, long defaultValue = 0) => Get(name) is NbtLong l ? l.Value : defaultValue;
    public float GetFloat(string name, float defaultValue = 0) => Get(name) is NbtFloat f ? f.Value : defaultValue;
    public double GetDouble(string name, double defaultValue = 0) => Get(name) is NbtDouble d ? d.Value : defaultValue;
    public sbyte GetByte(string name, sbyte defaultValue = 0) => Get(name) is NbtByte b ? b.Value : defaultValue;
    public short GetShort(string name, short defaultValue = 0) => Get(name) is NbtShort s ? s.Value : defaultValue;

    public override NbtTag Clone()
    {
        var copy = new NbtCompound();
        foreach (KeyValuePair<string, NbtTag> pair in _values) copy._values[pair.Key] = pair.Value.Clone();
        return copy;
    }
}

/// <summary>Чтение и запись NBT (формат Minecraft, big-endian, gzip для .dat).</summary>
public static class NbtFile
{
    public static NbtCompound Load(string path)
    {
        using FileStream file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var gzip = new GZipStream(file, CompressionMode.Decompress);
        using var buffered = new BufferedStream(gzip);
        return Read(buffered);
    }

    public static NbtCompound Read(Stream stream)
    {
        var reader = new NbtReader(stream);
        NbtTagType rootType = reader.ReadTagType();
        if (rootType != NbtTagType.Compound) throw new InvalidDataException("Корневой тег NBT не является Compound.");
        reader.ReadString(); // имя корня
        return (NbtCompound)reader.ReadPayload(NbtTagType.Compound, 0);
    }

    public static void Save(string path, NbtCompound root, string rootName = "")
    {
        string temp = path + ".tmp";
        using (FileStream file = File.Create(temp))
        using (var gzip = new GZipStream(file, CompressionLevel.Optimal))
        using (var buffered = new BufferedStream(gzip))
        {
            Write(buffered, root, rootName);
        }
        File.Move(temp, path, overwrite: true);
    }

    public static void Write(Stream stream, NbtCompound root, string rootName = "")
    {
        var writer = new NbtWriter(stream);
        writer.WriteTagType(NbtTagType.Compound);
        writer.WriteString(rootName);
        writer.WritePayload(root);
    }

    private sealed class NbtReader
    {
        private readonly Stream _stream;
        private readonly byte[] _buffer = new byte[8];

        public NbtReader(Stream stream) => _stream = stream;

        public NbtTagType ReadTagType()
        {
            int b = _stream.ReadByte();
            if (b < 0) throw new EndOfStreamException();
            return (NbtTagType)b;
        }

        public string ReadString()
        {
            ReadExactly(_buffer, 2);
            int length = BinaryPrimitives.ReadUInt16BigEndian(_buffer);
            if (length == 0) return "";
            byte[] bytes = new byte[length];
            ReadExactly(bytes, length);
            return Encoding.UTF8.GetString(bytes);
        }

        private void ReadExactly(byte[] buffer, int count)
        {
            int read = 0;
            while (read < count)
            {
                int n = _stream.Read(buffer, read, count - read);
                if (n <= 0) throw new EndOfStreamException();
                read += n;
            }
        }

        private short ReadInt16() { ReadExactly(_buffer, 2); return BinaryPrimitives.ReadInt16BigEndian(_buffer); }
        private ushort ReadUInt16() { ReadExactly(_buffer, 2); return BinaryPrimitives.ReadUInt16BigEndian(_buffer); }
        private int ReadInt32() { ReadExactly(_buffer, 4); return BinaryPrimitives.ReadInt32BigEndian(_buffer); }
        private long ReadInt64() { ReadExactly(_buffer, 8); return BinaryPrimitives.ReadInt64BigEndian(_buffer); }
        private float ReadSingle() => BitConverter.Int32BitsToSingle(ReadInt32());
        private double ReadDouble() => BitConverter.Int64BitsToDouble(ReadInt64());

        public NbtTag ReadPayload(NbtTagType type, int depth)
        {
            if (depth > 512) throw new InvalidDataException("Слишком большая вложенность NBT.");
            switch (type)
            {
                case NbtTagType.Byte: return new NbtByte(unchecked((sbyte)_stream.ReadByte()));
                case NbtTagType.Short: return new NbtShort(ReadInt16());
                case NbtTagType.Int: return new NbtInt(ReadInt32());
                case NbtTagType.Long: return new NbtLong(ReadInt64());
                case NbtTagType.Float: return new NbtFloat(ReadSingle());
                case NbtTagType.Double: return new NbtDouble(ReadDouble());
                case NbtTagType.ByteArray:
                {
                    int length = ReadInt32();
                    if (length < 0 || length > 64 * 1024 * 1024) throw new InvalidDataException("Некорректная длина ByteArray.");
                    byte[] bytes = new byte[length];
                    ReadExactly(bytes, length);
                    return new NbtByteArray(bytes);
                }
                case NbtTagType.String: return new NbtString(ReadString());
                case NbtTagType.List:
                {
                    NbtTagType elementType = ReadTagType();
                    int length = ReadInt32();
                    if (length < 0 || length > 10_000_000) throw new InvalidDataException("Некорректная длина списка NBT.");
                    var list = new NbtList(elementType);
                    for (int i = 0; i < length; i++) list.Items.Add(ReadPayload(elementType, depth + 1));
                    return list;
                }
                case NbtTagType.Compound:
                {
                    var compound = new NbtCompound();
                    while (true)
                    {
                        NbtTagType childType = ReadTagType();
                        if (childType == NbtTagType.End) break;
                        string name = ReadString();
                        compound.Set(name, ReadPayload(childType, depth + 1));
                    }
                    return compound;
                }
                case NbtTagType.IntArray:
                {
                    int length = ReadInt32();
                    if (length < 0 || length > 10_000_000) throw new InvalidDataException("Некорректная длина IntArray.");
                    int[] values = new int[length];
                    for (int i = 0; i < length; i++) values[i] = ReadInt32();
                    return new NbtIntArray(values);
                }
                case NbtTagType.LongArray:
                {
                    int length = ReadInt32();
                    if (length < 0 || length > 10_000_000) throw new InvalidDataException("Некорректная длина LongArray.");
                    long[] values = new long[length];
                    for (int i = 0; i < length; i++) values[i] = ReadInt64();
                    return new NbtLongArray(values);
                }
                default:
                    throw new InvalidDataException($"Неизвестный тип NBT: {type}.");
            }
        }
    }

    private sealed class NbtWriter
    {
        private readonly Stream _stream;
        private readonly byte[] _buffer = new byte[8];

        public NbtWriter(Stream stream) => _stream = stream;

        public void WriteTagType(NbtTagType type) => _stream.WriteByte((byte)type);

        public void WriteString(string value)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(value ?? "");
            if (bytes.Length > ushort.MaxValue) throw new InvalidDataException("Строка NBT слишком длинная.");
            BinaryPrimitives.WriteUInt16BigEndian(_buffer, (ushort)bytes.Length);
            _stream.Write(_buffer, 0, 2);
            _stream.Write(bytes, 0, bytes.Length);
        }

        private void WriteInt16(short value) { BinaryPrimitives.WriteInt16BigEndian(_buffer, value); _stream.Write(_buffer, 0, 2); }
        private void WriteInt32(int value) { BinaryPrimitives.WriteInt32BigEndian(_buffer, value); _stream.Write(_buffer, 0, 4); }
        private void WriteInt64(long value) { BinaryPrimitives.WriteInt64BigEndian(_buffer, value); _stream.Write(_buffer, 0, 8); }

        public void WritePayload(NbtTag tag)
        {
            switch (tag)
            {
                case NbtByte b: _stream.WriteByte(unchecked((byte)b.Value)); break;
                case NbtShort s: WriteInt16(s.Value); break;
                case NbtInt i: WriteInt32(i.Value); break;
                case NbtLong l: WriteInt64(l.Value); break;
                case NbtFloat f: WriteInt32(BitConverter.SingleToInt32Bits(f.Value)); break;
                case NbtDouble d: WriteInt64(BitConverter.DoubleToInt64Bits(d.Value)); break;
                case NbtByteArray ba: WriteInt32(ba.Value.Length); _stream.Write(ba.Value, 0, ba.Value.Length); break;
                case NbtString str: WriteString(str.Value); break;
                case NbtList list:
                    WriteTagType(list.ElementType);
                    WriteInt32(list.Items.Count);
                    foreach (NbtTag item in list.Items) WritePayload(item);
                    break;
                case NbtCompound compound:
                    foreach (KeyValuePair<string, NbtTag> pair in compound.Values)
                    {
                        WriteTagType(pair.Value.Type);
                        WriteString(pair.Key);
                        WritePayload(pair.Value);
                    }
                    WriteTagType(NbtTagType.End);
                    break;
                case NbtIntArray ia:
                    WriteInt32(ia.Value.Length);
                    foreach (int value in ia.Value) WriteInt32(value);
                    break;
                case NbtLongArray la:
                    WriteInt32(la.Value.Length);
                    foreach (long value in la.Value) WriteInt64(value);
                    break;
                default:
                    throw new InvalidDataException($"Неподдерживаемый тег NBT: {tag.GetType().Name}.");
            }
        }
    }
}
