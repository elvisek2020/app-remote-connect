// Copyright © 2026 Turing Software, LLC
// SPDX-License-Identifier: Apache-2.0
// Převedeno do C# z Marionette v1.0.2 (AppleScreenSharing/ARDOutbound.swift), upraveno pro RemoteApps.

using System.Threading.Channels;
using Rfb.Core.Crypto;

namespace Rfb.Core.Session;

/// <summary>
/// Jediná cesta pro všechno, co posíláme. <see cref="Send"/> neblokuje a jde volat odkudkoli. Zabalení do záznamu a zařazení
/// do fronty je jedna kritická sekce, takže záznamy odcházejí v pořadí, v jakém vznikly; jinak by je Mac nerozšifroval.
/// </summary>
internal sealed class Outbound
{
    /// <summary>Dvě největší schránky a dlouhý text k tomu. Kdo si tolik neodebere, s tím nemá spojení smysl.</summary>
    public const long MaximumQueuedBytes = 64 << 20;

    private readonly Stream _stream;
    private readonly Channel<byte[]> _queue = Channel.CreateUnbounded<byte[]>(new() { SingleReader = true });
    private readonly Lock _lock = new();
    private readonly Task _writer;
    private RecordSealer? _sealer;
    private long _queuedBytes;
    private bool _isFinished;
    private volatile Exception? _failure;
    private volatile Action? _written;

    public Outbound(Stream stream)
    {
        _stream = stream;
        _writer = WriteAsync();
    }

    /// <summary>Zavolá se po každém zápisu mimo zámky, z vlákna zápisu.</summary>
    public Action? Written { set => _written = value; }

    /// <summary>Proč už nejde posílat. Chybu sítě ohlásí o chvíli později i čtení, proto ji tu nikdo neřeší.</summary>
    public Exception? Failure => _failure;

    /// <summary>Kolik bajtů čeká na odeslání.</summary>
    public long QueuedBytes { get { lock (_lock) return _queuedBytes; } }

    /// <summary>Zařadí jednu celou zprávu. Po chybě nebo ukončení ji zahodí.</summary>
    public void Send(ReadOnlySpan<byte> message)
    {
        lock (_lock)
        {
            if (_isFinished || _failure is not null) return;
            if (_queuedBytes + message.Length > MaximumQueuedBytes)
            {
                _failure = new QueueOverflowException();
                // Uvolní čtení, a to relaci ukončí.
                _stream.Dispose();
                return;
            }
            var chunk = _sealer?.Seal(message) ?? message.ToArray();
            _queuedBytes += chunk.Length;
            _queue.Writer.TryWrite(chunk);
        }
    }

    /// <summary>Od teď se každá zpráva balí do záznamů.</summary>
    public void StartSealing(RecordKeys keys) { lock (_lock) _sealer = new(keys); }

    private async Task WriteAsync()
    {
        try
        {
            await foreach (var chunk in _queue.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                await _stream.WriteAsync(chunk).ConfigureAwait(false);
                lock (_lock) _queuedBytes -= chunk.Length;
                _written?.Invoke();
            }
        }
        catch (Exception error)
        {
            lock (_lock) _failure ??= error;
        }
    }

    /// <summary>Další zprávy zahazuje, zařazené nechá do <paramref name="limit"/> odejít a zavře proud. Na mrtvé cestě by
    /// se fronta nevyprázdnila nikdy; zápis, který čeká, ukončí právě zavření.</summary>
    public async Task CloseAsync(TimeSpan limit, TimeProvider time)
    {
        lock (_lock)
        {
            if (!_isFinished) _sealer?.Dispose();
            _isFinished = true;
        }
        _queue.Writer.TryComplete();
        using var stop = new CancellationTokenSource();
        if (limit > TimeSpan.Zero) await Task.WhenAny(_writer, Task.Delay(limit, time, stop.Token)).ConfigureAwait(false);
        await stop.CancelAsync().ConfigureAwait(false);
        try { await _stream.DisposeAsync().ConfigureAwait(false); }
        catch (Exception) { /* Zavřít už rozbité spojení se nemusí povést. */ }
    }
}
