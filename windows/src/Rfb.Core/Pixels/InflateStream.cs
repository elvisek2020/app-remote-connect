// Copyright © 2026 Turing Software, LLC
// SPDX-License-Identifier: Apache-2.0
// Převedeno do C# z Marionette v1.0.2 (ARDProtocol/Compression.swift), upraveno pro RemoteApps.

using System.Buffers;
using System.IO.Compression;

namespace Rfb.Core.Pixels;

public enum CompressionFailure
{
    Corrupt,
    /// <summary>Data se rozbalí na víc, než volající dovolil.</summary>
    TooLarge,
    /// <summary>Data skončila dřív, než dala požadovaný počet bajtů.</summary>
    TooShort,
}

public sealed class CompressionException(CompressionFailure failure, string message, Exception? inner = null) : Exception(message, inner)
{
    public CompressionFailure Failure { get; } = failure;
}

/// <summary>
/// Jeden proud zlib na celé spojení: každý obdélník je jeho další kus a odkazuje se na předchozí. Není pro souběžné použití.
/// Po poškozených nebo přerostlých datech začíná znovu, protože jeho historie už k ničemu není.
/// </summary>
public sealed class InflateStream : IDisposable
{
    private const int StagingSize = 64 * 1024;

    private readonly ChunkFeed _feed = new();
    private ZLibStream _zlib;
    private bool _disposed;

    public InflateStream() => _zlib = Open();

    /// <summary>Rozbalí další kus přesně na <paramref name="expected"/> bajtů.</summary>
    /// <remarks>Výstup roste podle toho, co z dat opravdu leze: <paramref name="expected"/> píše protistrana
    /// a pár bajtů nesmí stačit na gigabajtovou alokaci.</remarks>
    public byte[] Inflate(ReadOnlySpan<byte> chunk, int expected)
    {
        if (expected < 0) throw TooShort(expected, 0);
        var output = Grow(chunk, expected);
        return output.Length == expected ? output : throw TooShort(expected, output.Length);
    }

    /// <summary>Totéž rovnou do cíle, bez alokace. Při chybě v něm zůstane, co se stihlo rozbalit.</summary>
    public void InflateInto(ReadOnlySpan<byte> chunk, Span<byte> output) => InflateRows(chunk, output, output.Length, 1, output.Length);

    /// <summary>Rozbalí samostatný proud, ať vyjde jakkoli dlouhý, nejvýš však <paramref name="limit"/> bajtů.</summary>
    public static byte[] InflateWhole(ReadOnlySpan<byte> data, int limit)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(limit);
        using var stream = new InflateStream();
        return stream.Grow(data, limit);
    }

    /// <summary>Rozbalí další kus do řádků obrazu, které začínají po <paramref name="stride"/> bajtech.</summary>
    internal unsafe void InflateRows(ReadOnlySpan<byte> chunk, Span<byte> target, int rowBytes, int rows, int stride)
    {
        var total = (long)rowBytes * rows;
        Admit(chunk, total);
        if (total == 0) return;
        fixed (byte* start = chunk)
        {
            try
            {
                _feed.Lend(start, chunk.Length);
                if (rowBytes == stride || rows == 1)
                {
                    var written = Fill(target[..checked((int)total)]);
                    if (written < total) throw TooShort(total, written);
                }
                else
                {
                    FillRows(target, rowBytes, rows, stride);
                }
                ExpectEnd(total);
            }
            finally
            {
                _feed.TakeBack();
            }
        }
    }

    /// <summary>Po jednom úzkém řádku by zlib nejel svou rychlou cestou, proto se rozbaluje po dávkách řádků.</summary>
    private void FillRows(Span<byte> target, int rowBytes, int rows, int stride)
    {
        var batch = Math.Clamp(StagingSize / rowBytes, 1, rows);
        var staging = ArrayPool<byte>.Shared.Rent(checked(batch * rowBytes));
        try
        {
            for (var row = 0; row < rows; row += batch)
            {
                var count = Math.Min(batch, rows - row);
                var written = Fill(staging.AsSpan(0, count * rowBytes));
                if (written < count * rowBytes) throw TooShort((long)rowBytes * rows, (long)row * rowBytes + written);
                for (var line = 0; line < count; line++)
                    staging.AsSpan(line * rowBytes, rowBytes).CopyTo(target[((row + line) * stride)..]);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(staging);
        }
    }

    private unsafe byte[] Grow(ReadOnlySpan<byte> chunk, int limit)
    {
        Admit(chunk, limit);
        if (limit == 0) return [];
        fixed (byte* start = chunk)
        {
            try
            {
                _feed.Lend(start, chunk.Length);
                var output = new byte[(int)Math.Min(limit, Math.Max(4096, chunk.Length * 8L))];
                var written = 0;
                while (true)
                {
                    written += Fill(output.AsSpan(written));
                    if (written < output.Length) return output.AsSpan(0, written).ToArray();
                    if (written == limit) break;
                    Array.Resize(ref output, (int)Math.Min(limit, output.Length * 2L));
                }
                ExpectEnd(limit);
                return output;
            }
            finally
            {
                _feed.TakeBack();
            }
        }
    }

    private void Admit(ReadOnlySpan<byte> chunk, long limit)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (limit != 0 || chunk.IsEmpty) return;
        Reset();
        throw TooLarge(0);
    }

    /// <summary>Plní cíl, dokud je z čeho. Méně znamená, že kus došel (nebo proud skončil).</summary>
    private int Fill(Span<byte> output)
    {
        var written = 0;
        try
        {
            while (written < output.Length && _zlib.Read(output[written..]) is > 0 and var read) written += read;
        }
        catch (InvalidDataException) when (_feed.IsStarved)
        {
            // S přepínačem UseStrictValidation hlásí .NET konec vstupu uprostřed proudu jako chybu; tady je to běžný konec kusu.
        }
        catch (Exception error) when (error is InvalidDataException or IOException)
        {
            Reset();
            throw new CompressionException(CompressionFailure.Corrupt, "Poškozená komprimovaná data.", error);
        }
        return written;
    }

    /// <summary>Dočte zbytek kusu (prázdný blok ze sync flushe), aby další kus začal přesně tam, kde má.</summary>
    private void ExpectEnd(long limit)
    {
        Span<byte> extra = stackalloc byte[1];
        if (Fill(extra) == 0) return;
        Reset();
        throw TooLarge(limit);
    }

    private ZLibStream Open() => new(_feed, CompressionMode.Decompress, leaveOpen: true);

    private void Reset()
    {
        _zlib.Dispose();
        _zlib = Open();
    }

    public void Dispose()
    {
        _disposed = true;
        _zlib.Dispose();
    }

    private static CompressionException TooShort(long expected, long actual) =>
        new(CompressionFailure.TooShort, $"Komprimovaná data dala {actual} B místo {expected} B.");

    private static CompressionException TooLarge(long limit) =>
        new(CompressionFailure.TooLarge, $"Komprimovaná data se rozbalí na víc než {limit} B.");

    /// <summary>Zdroj pro <see cref="ZLibStream"/>: vydá půjčený kus a pak hlásí nulu, dokud nedostane další.</summary>
    private sealed unsafe class ChunkFeed : Stream
    {
        private byte* _next;
        private int _left;

        public bool IsStarved { get; private set; }

        /// <summary>Paměť musí držet na místě volající, a to až do <see cref="TakeBack"/>.</summary>
        public void Lend(byte* start, int length)
        {
            _next = start;
            _left = length;
            IsStarved = false;
        }

        public void TakeBack() => Lend(null, 0);

        public override int Read(Span<byte> buffer)
        {
            var count = Math.Min(buffer.Length, _left);
            IsStarved = count == 0;
            new ReadOnlySpan<byte>(_next, count).CopyTo(buffer);
            _next += count;
            _left -= count;
            return count;
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

public static class Deflate
{
    /// <summary>Proud zlib, který je vypláchnutý, ale neukončený: bez posledního bloku a bez kontrolního součtu.
    /// Takhle rámuje archivy schránky Mac a proud, který končí, odmítne.</summary>
    public static byte[] CompressSyncFlushed(ReadOnlySpan<byte> data)
    {
        // Bez dat by .NET nezapsal nic, zlib přitom zapíše hlavičku a prázdný blok.
        if (data.IsEmpty) return [0x78, 0xda, 0x00, 0x00, 0x00, 0xff, 0xff];
        var output = new MemoryStream();
        using var zlib = new ZLibStream(output, CompressionLevel.SmallestSize);
        zlib.Write(data);
        zlib.Flush();
        // Výsledek se musí vzít před uvolněním proudu, to by připsalo konec.
        return output.ToArray();
    }

    /// <summary>Jeden úplný proud zlib.</summary>
    public static byte[] Compress(ReadOnlySpan<byte> data)
    {
        // .NET 10 pro prázdná data nezapíše ani hlavičku.
        if (data.IsEmpty) return [0x78, 0xda, 0x03, 0x00, 0x00, 0x00, 0x00, 0x01];
        var output = new MemoryStream();
        using (var zlib = new ZLibStream(output, CompressionLevel.SmallestSize)) zlib.Write(data);
        return output.ToArray();
    }
}
