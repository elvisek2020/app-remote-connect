using Rfb.Core.Wire;

namespace Rfb.Core.Tests;

public class WireTests
{
    [Fact]
    public void PartialMessageIsNotConsumedAndNotRetriedTooEarly()
    {
        var buffer = new InboundBuffer();
        var attempts = 0;
        WireParser<byte[]> parse = (ref WireReader reader) => { attempts++; return reader.Take(reader.U16()); };
        buffer.Append([0, 4, 1]);
        Assert.False(buffer.TryParse(parse, out _));
        buffer.Append([2, 3]);
        Assert.False(buffer.TryParse(parse, out _));
        Assert.Equal(1, attempts);
        buffer.Append([4, 9]);
        Assert.True(buffer.TryParse(parse, out var value));
        Assert.Equal([1, 2, 3, 4], value);
        Assert.Equal(1, buffer.Count);
    }

    [Fact]
    public void ReadingPastAFramedFieldIsAnErrorNotAWait()
    {
        Assert.Throws<MalformedException>(() =>
        {
            var reader = new WireReader([1, 2, 3, 4]);
            var field = reader.Sub(2);
            field.U32();
        });
    }

    [Fact]
    public void HugeLengthNeitherOverflowsNorAllocates()
    {
        var buffer = new InboundBuffer();
        buffer.Append([0x7f, 0xff, 0xff, 0xff]);
        Assert.False(buffer.TryParse((ref WireReader reader) => reader.Take((int)reader.U32()), out _));
        Assert.Throws<MalformedException>(() => { var reader = new WireReader([0xff, 0xff, 0xff, 0xff]); reader.Length32(1 << 20, "x"); });
    }

    [Fact]
    public void BufferKeepsBytesAcrossCompaction()
    {
        var buffer = new InboundBuffer();
        var random = new Random(1);
        byte next = 0, expected = 0;
        for (var round = 0; round < 2000; round++)
        {
            var chunk = new byte[random.Next(1, 300)];
            for (var i = 0; i < chunk.Length; i++) chunk[i] = next++;
            buffer.Append(chunk);
            while (buffer.TryParse((ref WireReader reader) => reader.Take(97), out var piece))
                foreach (var value in piece) Assert.Equal(expected++, value);
        }
    }
}
