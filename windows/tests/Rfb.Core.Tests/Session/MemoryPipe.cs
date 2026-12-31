// Copyright © 2026 Turing Software, LLC
// SPDX-License-Identifier: Apache-2.0
// Převedeno do C# z Marionette v1.0.2 (AppleScreenSharingTests/ScriptedMac.swift), upraveno pro RemoteApps.

namespace Rfb.Core.Tests.Session;

/// <summary>Jeden směr spojení v paměti.</summary>
internal sealed class PipeHalf
{
    private readonly Lock _lock = new();
    private readonly Queue<byte> _bytes = [];
    private TaskCompletionSource _changed = New();
    private bool _isClosed;
    private bool _isStalled;
    private Exception? _fault;
    private long _delivered;

    /// <summary>Kolik nejvýš vrátí jedno čtení; ukáže čtenáři každé rozdělení proudu.</summary>
    public int ChunkLimit { get; init; } = int.MaxValue;
    /// <summary>Po tolika bajtech spojení skončí, i když protistrana psala dál.</summary>
    public long CutAfter { get; init; } = long.MaxValue;
    /// <summary>Čím skončí; null je řádné zavření.</summary>
    public Exception? CutWith { get; init; }

    /// <summary>Poškodí zápis po cestě.</summary>
    public Func<byte[], byte[]>? Tamper { get; init; }

    /// <summary>Délky jednotlivých zápisů v pořadí.</summary>
    public List<int> Writes { get; } = [];
    public long Delivered { get { lock (_lock) return _delivered; } }

    private static TaskCompletionSource New() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Volá se pod zámkem.</summary>
    private void Signal()
    {
        _changed.TrySetResult();
        _changed = New();
    }

    /// <summary>Jako cesta se zavřeným oknem: zápisy čekají.</summary>
    public void SetStalled(bool stalled) { lock (_lock) { _isStalled = stalled; Signal(); } }

    public void Close(Exception? fault = null) { lock (_lock) { _isClosed = true; _fault ??= fault; Signal(); } }

    public async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellation)
    {
        if (Tamper is { } tamper) data = tamper(data.ToArray());
        while (true)
        {
            Task changed;
            lock (_lock)
            {
                if (_isClosed) return;
                if (!_isStalled)
                {
                    Writes.Add(data.Length);
                    foreach (var value in data.Span) _bytes.Enqueue(value);
                    Signal();
                    return;
                }
                changed = _changed.Task;
            }
            await changed.WaitAsync(cancellation).ConfigureAwait(false);
        }
    }

    public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellation)
    {
        while (true)
        {
            Task changed;
            lock (_lock)
            {
                if (_delivered >= CutAfter) return CutWith is null ? 0 : throw CutWith;
                if (_bytes.Count > 0)
                {
                    var count = (int)Math.Min(Math.Min(buffer.Length, _bytes.Count), Math.Min(ChunkLimit, CutAfter - _delivered));
                    for (var index = 0; index < count; index++) buffer.Span[index] = _bytes.Dequeue();
                    _delivered += count;
                    return count;
                }
                if (_isClosed) return _fault is null ? 0 : throw _fault;
                changed = _changed.Task;
            }
            await changed.WaitAsync(cancellation).ConfigureAwait(false);
        }
    }
}

/// <summary>Jeden konec spojení v paměti. Zavření ukončí oba směry, jako u soketu.</summary>
internal sealed class PipeEnd(PipeHalf incoming, PipeHalf outgoing) : Stream
{
    public PipeHalf Incoming => incoming;
    public PipeHalf Outgoing => outgoing;
    public bool IsDisposed { get; private set; }

    public static (PipeEnd Client, PipeEnd Server) Pair(PipeHalf? toClient = null)
    {
        PipeHalf down = toClient ?? new(), up = new();
        return (new(down, up), new(up, down));
    }

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => incoming.ReadAsync(buffer, cancellationToken);
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => outgoing.WriteAsync(buffer, cancellationToken);

    protected override void Dispose(bool disposing)
    {
        IsDisposed = true;
        outgoing.Close();
        incoming.Close(new ObjectDisposedException(nameof(PipeEnd)));
    }

    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
