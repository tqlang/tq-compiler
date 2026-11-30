using System.Numerics;

namespace Tqc.Dotnet.Cache;

/// <summary>What of the module cannot be written in the cache. The module is then left out of it, and read again from the assemblies.</summary>
internal sealed class CacheNotSupportedException(string message) : NotSupportedException(message);

/// <summary>The binary form: numbers with a variable size, and each string written once (the next times, its number).</summary>
internal sealed class CacheWriter(BinaryWriter inner)
{
    private readonly Dictionary<string, int> _strings = [];

    public void Byte(byte value) => inner.Write(value);
    public void Int(int value) => inner.Write7BitEncodedInt(value);
    public void Bool(bool value) => inner.Write(value);
    public void Long(long value) => inner.Write(value);
    public void ULong(ulong value) => inner.Write(value);
    public void Single(float value) => inner.Write(value);
    public void Double(double value) => inner.Write(value);
    public void Char(char value) => inner.Write(value);

    public void String(string? value)
    {
        if (value == null) { Int(0); return; }

        if (_strings.TryGetValue(value, out var id)) { Int(2 + id); return; }

        _strings.Add(value, _strings.Count);
        Int(1);
        inner.Write(value);
    }

    public void Bytes(byte[]? value)
    {
        Int(value == null ? 0 : value.Length + 1);
        if (value != null) inner.Write(value);
    }

    public void BigInt(BigInteger value) => Bytes(value.ToByteArray());

    public void Version(Version? version)
    {
        Bool(version != null);
        if (version == null) return;
        Int(Math.Max(0, version.Major)); Int(Math.Max(0, version.Minor)); Int(Math.Max(0, version.Build)); Int(Math.Max(0, version.Revision));
    }
}

internal sealed class CacheReader(BinaryReader inner)
{
    private readonly List<string> _strings = [];

    public byte Byte() => inner.ReadByte();
    public int Int() => inner.Read7BitEncodedInt();
    public bool Bool() => inner.ReadBoolean();
    public long Long() => inner.ReadInt64();
    public ulong ULong() => inner.ReadUInt64();
    public float Single() => inner.ReadSingle();
    public double Double() => inner.ReadDouble();
    public char Char() => inner.ReadChar();

    public string? String()
    {
        var code = Int();
        switch (code)
        {
            case 0: return null;
            case 1:
                var text = inner.ReadString();
                _strings.Add(text);
                return text;
            default:
                if (code - 2 >= _strings.Count) throw new InvalidDataException("String that was not written.");
                return _strings[code - 2];
        }
    }

    public string RequiredString() => String() ?? throw new InvalidDataException("A string was expected.");

    public byte[]? Bytes()
    {
        var length = Int();
        if (length == 0) return null;
        return inner.ReadBytes(length - 1) is { } bytes && bytes.Length == length - 1 ? bytes : throw new EndOfStreamException();
    }

    public BigInteger BigInt() => new(Bytes() ?? throw new InvalidDataException("A number was expected."));

    public Version? Version() => Bool() ? new Version(Int(), Int(), Int(), Int()) : null;
}
