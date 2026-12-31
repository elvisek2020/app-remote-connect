// Copyright © 2026 Turing Software, LLC
// SPDX-License-Identifier: Apache-2.0
// Převedeno do C# z Marionette v1.0.2 (ARDProtocol/Wire.swift), upraveno pro RemoteApps.

using System.Buffers.Binary;

namespace Rfb.Core.Wire;

/// <summary>Bajty nejsou platná zpráva a žádné další to nezmění.</summary>
public sealed class MalformedException(string message) : Exception(message);

/// <summary>Zpráva ještě nedorazila celá. <see cref="Needed"/> je nejmenší délka od začátku zprávy,
/// při které má smysl to zkusit znovu. Ven z jádra se nedostane, chytá ji <see cref="InboundBuffer"/>.</summary>
public sealed class TruncatedException(int needed) : Exception("Zpráva nedorazila celá.")
{
    public int Needed { get; } = needed;
}

/// <summary>
/// Čte pole v pořadí big-endian a nikdy nesáhne za konec. Čtečka z <see cref="Sub"/> je ohraničená:
/// její konec je konec pole s danou délkou, takže čtení za něj je chyba, ne čekání na další data.
/// </summary>
public ref struct WireReader
{
    private readonly ReadOnlySpan<byte> _data;
    private readonly bool _bounded;

    public WireReader(ReadOnlySpan<byte> data) : this(data, false) { }

    private WireReader(ReadOnlySpan<byte> data, bool bounded)
    {
        _data = data;
        _bounded = bounded;
        Offset = 0;
    }

    public int Offset { get; private set; }
    public readonly int Remaining => _data.Length - Offset;
    public readonly bool IsAtEnd => Remaining == 0;

    /// <summary>Dalších <paramref name="count"/> bajtů bez kopírování. Platí jen, dokud platí zdroj.</summary>
    public ReadOnlySpan<byte> Span(int count)
    {
        if (count < 0) throw new MalformedException("záporná délka");
        if (count > Remaining)
        {
            if (_bounded) throw new MalformedException($"pole přesahuje konec zprávy o {count - (long)Remaining} B");
            // Součet se musí vejít do int, jinak by se z obří délky stalo záporné číslo.
            throw new TruncatedException((int)Math.Min((long)Offset + count, int.MaxValue));
        }
        var span = _data.Slice(Offset, count);
        Offset += count;
        return span;
    }

    public byte U8() => Span(1)[0];
    public ushort U16() => BinaryPrimitives.ReadUInt16BigEndian(Span(2));
    public uint U32() => BinaryPrimitives.ReadUInt32BigEndian(Span(4));
    public ulong U64() => BinaryPrimitives.ReadUInt64BigEndian(Span(8));
    public short I16() => BinaryPrimitives.ReadInt16BigEndian(Span(2));
    public int I32() => BinaryPrimitives.ReadInt32BigEndian(Span(4));
    public double F64() => BinaryPrimitives.ReadDoubleBigEndian(Span(8));

    /// <summary>Délka z drátu (u32) omezená na <paramref name="limit"/>; větší je chyba dřív, než se na ni čeká.</summary>
    public int Length32(int limit, string what)
    {
        var length = U32();
        if (length > (uint)limit) throw new MalformedException($"{what}: {length} B");
        return (int)length;
    }

    public byte[] Take(int count) => Span(count).ToArray();
    public void Skip(int count) => Span(count);
    public WireReader Sub(int count) => new(Span(count), true);
    public byte[] Rest() => Take(Remaining);
}

/// <summary>Skládá zprávu z polí v pořadí big-endian.</summary>
public sealed class WireWriter(int capacity = 64)
{
    private byte[] _data = new byte[Math.Max(16, capacity)];

    public int Count { get; private set; }

    private Span<byte> Grow(int count)
    {
        var needed = checked(Count + count);
        if (needed > _data.Length) Array.Resize(ref _data, Math.Max(needed, (int)Math.Min(_data.Length * 2L, Array.MaxLength)));
        var span = _data.AsSpan(Count, count);
        Count = needed;
        return span;
    }

    public WireWriter U8(byte value) { Grow(1)[0] = value; return this; }
    public WireWriter U16(ushort value) { BinaryPrimitives.WriteUInt16BigEndian(Grow(2), value); return this; }
    public WireWriter U32(uint value) { BinaryPrimitives.WriteUInt32BigEndian(Grow(4), value); return this; }
    public WireWriter U64(ulong value) { BinaryPrimitives.WriteUInt64BigEndian(Grow(8), value); return this; }
    public WireWriter I16(short value) { BinaryPrimitives.WriteInt16BigEndian(Grow(2), value); return this; }
    public WireWriter I32(int value) { BinaryPrimitives.WriteInt32BigEndian(Grow(4), value); return this; }
    public WireWriter F32(float value) { BinaryPrimitives.WriteSingleBigEndian(Grow(4), value); return this; }
    public WireWriter F64(double value) { BinaryPrimitives.WriteDoubleBigEndian(Grow(8), value); return this; }
    public WireWriter Bytes(ReadOnlySpan<byte> bytes) { bytes.CopyTo(Grow(bytes.Length)); return this; }
    public WireWriter Zeros(int count) { Grow(count).Clear(); return this; }
    public WireWriter PadTo(int length) => Count < length ? Zeros(length - Count) : this;
    public byte[] ToArray() => _data.AsSpan(0, Count).ToArray();
}

public delegate T WireParser<out T>(ref WireReader reader);

/// <summary>Sbírá bajty ze spojení a vydává z nich celé zprávy.</summary>
public sealed class InboundBuffer
{
    private byte[] _storage = [];
    private int _start;
    private int _end;
    /// <summary>Dokud nedorazí aspoň tolik bajtů, nemá smysl zprávu zkoušet číst znovu.</summary>
    private int _wanted;

    public int Count => _end - _start;
    public bool IsEmpty => Count == 0;

    public void Append(ReadOnlySpan<byte> data) { data.CopyTo(GetSpan(data.Length)); Advance(data.Length); }

    /// <summary>Volné místo aspoň <paramref name="size"/> bajtů za daty; zapsané potvrď přes <see cref="Advance"/>.</summary>
    public Span<byte> GetSpan(int size) => Reserve(size).Span;

    public Memory<byte> Reserve(int size)
    {
        if (_storage.Length - _end < size)
        {
            var needed = checked(Count + size);
            var target = needed <= _storage.Length / 2 ? _storage : new byte[(int)Math.Max(needed, Math.Min(_storage.Length * 2L, Array.MaxLength))];
            _storage.AsSpan(_start, Count).CopyTo(target);
            _end = Count;
            _start = 0;
            _storage = target;
        }
        return _storage.AsMemory(_end);
    }

    public void Advance(int count)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(count, _storage.Length - _end);
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        _end += count;
    }

    /// <summary>Přečte jednu zprávu. Když nedorazila celá, nic nespotřebuje a vrátí false.</summary>
    public bool TryParse<T>(WireParser<T> parse, out T value)
    {
        value = default!;
        if (Count < _wanted) return false;
        var reader = new WireReader(_storage.AsSpan(_start, Count));
        try
        {
            value = parse(ref reader);
        }
        catch (TruncatedException error)
        {
            _wanted = Math.Max(error.Needed, Count + 1);
            return false;
        }
        _start += reader.Offset;
        _wanted = 0;
        if (_start == _end) _start = _end = 0;
        return true;
    }
}
