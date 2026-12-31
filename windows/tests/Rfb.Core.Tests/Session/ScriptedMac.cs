// Copyright © 2026 Turing Software, LLC
// SPDX-License-Identifier: Apache-2.0
// Převedeno do C# z Marionette v1.0.2 (AppleScreenSharingTests/ScriptedMac.swift), upraveno pro RemoteApps.

using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using Rfb.Core.Crypto;
using Rfb.Core.Desktop;
using Rfb.Core.Protocol;
using Rfb.Core.Wire;
using Deflate = Rfb.Core.Pixels.Deflate;

namespace Rfb.Core.Tests.Session;

/// <summary>
/// Serverový konec protokolu v rozsahu relace Standard: verze, přihlášení SRP, rozšířená úvodní zpráva, výměna klíčů,
/// rozložení a obraz. Psaný podle popisu protokolu, ne podle klienta. Dělá i to, k čemu se skutečný Mac nedonutí.
/// Kompiluje se i do nástroje Rfb.Cli kvůli fuzzingu, proto nesmí záviset na xUnit.
/// </summary>
internal sealed class ScriptedMac
{
    public sealed record ScreenSetup(uint Id, PixelRect Pixels, double Density = 2, bool IsMain = false);

    public sealed record Setup
    {
        public string Username { get; init; } = "tester";
        public string Password { get; init; } = "s3cret";
        public string Name { get; init; } = "Zkušební Mac";
        public string Version { get; init; } = "RFB 003.889\n";
        public byte[] SecurityTypes { get; init; } = [30, 33, 35, 36];
        public string? Refusal { get; init; }
        /// <summary>Kdo se za Mac jen vydává, důkaz nesvede.</summary>
        public bool ForgesProof { get; init; }
        /// <summary>Slovo s výsledkem, které přijde za důkazem.</summary>
        public uint ResultWord { get; init; }
        public bool AnswersInPlainForm { get; init; }
        /// <summary>Někdo po cestě vyškrtl ze seznamu zprávu, kterou se zapíná šifrování.</summary>
        public bool StripsSetEncryption { get; init; }
        public bool TakesEncryptedInput { get; init; } = true;
        public ServerFlags Flags { get; init; } = ServerFlags.MayControl | ServerFlags.Extended;
        public IReadOnlyList<ScreenSetup> Screens { get; init; } = [new(77, new(0, 0, 64, 48), IsMain: true)];
        public DisplayLayoutFlags LayoutFlags { get; init; } = DisplayLayoutFlags.OnConsole;
        public bool SendsLayout { get; init; } = true;
        public bool SendsPicture { get; init; } = true;
        /// <summary>Skutečný Mac se ozve každých 2,1 s; null je Mac, který umlkl.</summary>
        public TimeSpan? Heartbeat { get; init; } = TimeSpan.FromSeconds(2);
        /// <summary>Adaptivní obraz, který nejde dekódovat.</summary>
        public bool BreaksAdaptive { get; init; }
        /// <summary>Co je ve schránce Macu.</summary>
        public IReadOnlyList<PasteboardItem> Pasteboard { get; init; } = [];
        public bool AnswersPasteboard { get; init; } = true;
    }

    public abstract record Received;
    public sealed record PixelFormatSet : Received;
    public sealed record Encodings(IReadOnlyList<int> List) : Received;
    public sealed record UpdateRequest(bool IsIncremental, int X, int Y, int Width, int Height) : Received;
    public sealed record AutoUpdate(uint Interval, int Width, int Height) : Received;
    public sealed record Key(uint Keysym, bool IsDown) : Received;
    public sealed record Pointer(byte Mask, int X, int Y) : Received;
    public sealed record Scroll(int DeltaX, int DeltaY, int X, int Y, bool IsContinuous) : Received;
    public sealed record Mode(ushort Value) : Received;
    public sealed record AutoPasteboard : Received;
    public sealed record DisplaySelected(uint? Id) : Received;
    public sealed record Encryption(ushort Command) : Received;
    public sealed record ViewerInfo(int Length) : Received;
    public sealed record PasteboardFetch(uint Token) : Received;
    public sealed record Pasteboard(PasteboardData Data) : Received;

    /// <summary>Klávesa nebo myš, jak přišla v šifrovaném bloku.</summary>
    public sealed record SealedInput(Received Event, byte Flags, byte[] Block)
    {
        public uint ElapsedMicroseconds => BinaryPrimitives.ReadUInt32BigEndian(Block.AsSpan(6));
    }

    private sealed class ViewerHungUp : Exception;

    private readonly PipeEnd _stream;
    private readonly Setup _setup;
    private readonly Lock _lock = new();
    private readonly List<Received> _messages = [];
    private readonly List<SealedInput> _sealed = [];
    private readonly List<Received> _prelude = [];
    private readonly Channel<Func<byte[]>> _outbox = Channel.CreateUnbounded<Func<byte[]>>();
    private readonly MemoryStream _deflated = new();
    private readonly ZLibStream _deflater;
    private IReadOnlyList<ScreenSetup> _screens;
    private uint? _selection;
    private bool _isAdaptive;
    private bool _hasLayout;

    public ScriptedMac(PipeEnd stream, Setup setup)
    {
        _stream = stream;
        _setup = setup;
        _screens = setup.Screens;
        _deflater = new(_deflated, CompressionLevel.Fastest, leaveOpen: true);
        Serving = Task.Run(ServeAsync);
    }

    /// <summary>Skončí, když klient odejde; výjimku má, jen když klient porušil protokol.</summary>
    public Task Serving { get; }
    public PipeEnd Stream => _stream;
    public string? LoginName { get; private set; }
    public bool? IsProofAccepted { get; private set; }
    public bool IsEncrypted { get; private set; }

    public IReadOnlyList<Received> Messages { get { lock (_lock) return [.. _messages]; } }
    public IReadOnlyList<Received> Prelude { get { lock (_lock) return [.. _prelude]; } }
    public IReadOnlyList<SealedInput> Sealed { get { lock (_lock) return [.. _sealed]; } }
    /// <summary>Klávesy a myš v pořadí, ať přišly šifrované, nebo ne.</summary>
    public IReadOnlyList<Received> Input => [.. Messages.Where(message => message is Key or Pointer or Scroll)];

    public static byte[] Pixel(int x, int y, int generation = 0) => [(byte)(x * 3 + generation * 40), (byte)(y * 5 + 1), (byte)(x ^ y), 0xff];

    private PixelRect Desktop => _screens.Aggregate(default(PixelRect), (all, screen) => all.Union(screen.Pixels));
    private PixelRect Shown => _selection is { } id ? _screens.First(screen => screen.Id == id).Pixels : Desktop;

    // Co může test po Macu chtít

    /// <summary>Pošle zprávu relace zabalenou do záznamů.</summary>
    public void Send(byte[] message) => _outbox.Writer.TryWrite(() => message);

    public void SendStatus(ushort status) => Send([0x14, 0, 0, 4, 0, 1, (byte)(status >> 8), (byte)status]);

    public void SendRectangle(RfbEncoding encoding, byte[] body, int x = 0, int y = 0, int width = 0, int height = 0) =>
        Send(Update(encoding, body, x, y, width, height));

    /// <summary>Překreslí část právě posílaného obrazu dalším vzorkem.</summary>
    public void Repaint(PixelRect area, int generation = 1)
    {
        var origin = Shown;
        _outbox.Writer.TryWrite(() =>
        {
            var start = (int)_deflated.Length;
            for (var y = area.Y; y < area.MaxY; y++)
                for (var x = area.X; x < area.MaxX; x++) _deflater.Write(Pixel(origin.X + x, origin.Y + y, generation));
            _deflater.Flush();
            return Update(RfbEncoding.Zlib, Counted32(_deflated.ToArray()[start..]), area.X, area.Y, area.Width, area.Height);
        });
    }

    public void SendKeyboard(string source, bool isSecure = false)
    {
        var name = Encoding.UTF8.GetBytes(source);
        SendRectangle(RfbEncoding.AppleKeyboardSource, Counted16(new WireWriter().U16(1).U32(isSecure ? 1u : 0).U16((ushort)name.Length).Bytes(name).ToArray()));
    }

    public void SendCursor(uint id, int width, int height, int hotspotX, int hotspotY)
    {
        var pixels = new byte[width * height * 5];
        Array.Fill(pixels, (byte)255);
        SendRectangle(RfbEncoding.AppleCursorImage,
            new WireWriter().U32(id).Bytes(Counted32(Deflate.Compress(pixels))).ToArray(), hotspotX, hotspotY, width, height);
    }

    public void SendCursorPosition(int x, int y) => SendRectangle(RfbEncoding.AppleCursorPosition, [], x, y);

    public void ChangeScreens(IReadOnlyList<ScreenSetup> screens, DisplayLayoutFlags? flags = null)
    {
        lock (_lock)
        {
            _screens = screens;
            if (_selection is { } id && screens.All(screen => screen.Id != id)) _selection = null;
        }
        SendLayout(flags ?? _setup.LayoutFlags);
    }

    public void SendLayout(DisplayLayoutFlags flags)
    {
        var (desktop, shown) = (Desktop, Shown);
        var writer = new WireWriter().U16(5).U16((ushort)(desktop.Width / 2)).U16((ushort)(desktop.Height / 2))
            .U16((ushort)shown.Width).U16((ushort)shown.Height).U32(_selection ?? uint.MaxValue).U32((uint)flags).U16((ushort)_screens.Count);
        foreach (var screen in _screens)
        {
            writer.F64(screen.Density).F64(1).U32(screen.Id);
            foreach (var divisor in new[] { screen.Density, 1 })
                foreach (var edge in new[] { screen.Pixels.Y, screen.Pixels.X, screen.Pixels.MaxY, screen.Pixels.MaxX }) writer.I16((short)Math.Ceiling(edge / divisor));
            writer.U32(screen.IsMain ? 1u : 0).Zeros(16);
        }
        SendRectangle(RfbEncoding.AppleDisplayLayout, Counted16(writer.ToArray()));
    }

    /// <summary>Přestane číst, co klient posílá, nebo zase začne.</summary>
    public void StallViewer(bool stalled) => _stream.Incoming.SetStalled(stalled);

    /// <summary>Zavře spojení, nebo ho přeruší danou chybou.</summary>
    public void HangUp(Exception? fault = null) => _stream.Outgoing.Close(fault);

    private static byte[] Counted32(byte[] body) => new WireWriter(4 + body.Length).U32((uint)body.Length).Bytes(body).ToArray();
    private static byte[] Counted16(byte[] body) => new WireWriter(2 + body.Length).U16((ushort)body.Length).Bytes(body).ToArray();

    public static byte[] Update(RfbEncoding encoding, byte[] body, int x = 0, int y = 0, int width = 0, int height = 0) =>
        new WireWriter(16 + body.Length).U16(0).U16(1).U16((ushort)x).U16((ushort)y).U16((ushort)width).U16((ushort)height).I32((int)encoding).Bytes(body).ToArray();

    // Obsluha jednoho klienta

    private async Task ServeAsync()
    {
        try
        {
            await Write(Encoding.ASCII.GetBytes(_setup.Version));
            if (!(await Exactly(12)).AsSpan().SequenceEqual("RFB 003.889\n"u8)) throw new InvalidOperationException("klient odpověděl jinou verzí");
            if (_setup.Refusal is { } refusal)
            {
                await Write([0, .. Counted32(Encoding.UTF8.GetBytes(refusal))]);
                _stream.Dispose();
                return;
            }
            await Write([(byte)_setup.SecurityTypes.Length, .. _setup.SecurityTypes]);
            var type = (await Exactly(1))[0];
            if (type != 36) throw new InvalidOperationException($"klient zvolil přihlášení {type}");
            if (await ServeSrpAsync() is { } wrapKey) await ServeSessionAsync(wrapKey);
            _stream.Dispose();
        }
        catch (ViewerHungUp) { }
        catch (ObjectDisposedException) { }
        finally
        {
            _outbox.Writer.TryComplete();
        }
    }

    private async Task Write(byte[] data) => await _stream.WriteAsync(data);

    private async Task<byte[]> Exactly(int count)
    {
        var data = new byte[count];
        for (var offset = 0; offset < count;)
        {
            var read = await _stream.ReadAsync(data.AsMemory(offset));
            offset += read > 0 ? read : throw new ViewerHungUp();
        }
        return data;
    }

    private static readonly byte[] Salt = [.. Enumerable.Range(1, 16).Select(value => (byte)value)];
    private const ulong Iterations = 1000;

    private static BigInteger Number(ReadOnlySpan<byte> bytes) => new(bytes, isUnsigned: true, isBigEndian: true);
    private static ulong[] Limbs(ReadOnlySpan<byte> bytes) => ModularPower.Limbs(bytes, SrpLogin.Length / 8);
    private static byte[] Sha512(params byte[][] parts) => SHA512.HashData([.. parts.SelectMany(part => part)]);

    /// <summary>Vrací klíč, pod kterým se zabalí klíče relace, nebo null po odmítnutí.</summary>
    private async Task<byte[]?> ServeSrpAsync()
    {
        async Task<WireReaderBox> ReadMessage()
        {
            var body = await Exactly(BinaryPrimitives.ReadInt32BigEndian(await Exactly(4)));
            if (BinaryPrimitives.ReadInt32BigEndian(body) != body.Length - 4) throw new InvalidOperationException("délky zprávy SRP nesedí");
            return new(body[4..]);
        }

        var first = await ReadMessage();
        LoginName = first.Read((ref WireReader reader) => Encoding.UTF8.GetString(reader.Span(reader.U16())));
        var N = SrpLogin.Arithmetic;
        var g = SrpLogin.LeftPadded([5], SrpLogin.Length);
        var verifier = N.Power(SrpLogin.Generator, SrpLogin.PasswordKey(Encoding.UTF8.GetBytes(_setup.Password), Salt, Iterations));
        var b = RandomNumberGenerator.GetBytes(32);
        var product = N.Multiply(Limbs(Sha512(SrpLogin.Modulus, g)), verifier);
        var sum = (Number(ModularPower.Bytes(product)) + Number(ModularPower.Bytes(N.Power(SrpLogin.Generator, b)))) % Number(SrpLogin.Modulus);
        var B = SrpLogin.LeftPadded(sum.ToByteArray(isUnsigned: true, isBigEndian: true), SrpLogin.Length);
        var options = "mda=SHA-512,replay_detection,conf+int=ChaCha20-Poly1305,kdf=SALTED-SHA512-PBKDF2"u8.ToArray();
        await Write(SrpLogin.Framed(new WireWriter().U8(0)
            .U16(SrpLogin.Length).Bytes(SrpLogin.Modulus).U16(1).U8(5).U8((byte)Salt.Length).Bytes(Salt)
            .U16(SrpLogin.Length).Bytes(B).U64(Iterations).U16((ushort)options.Length).Bytes(options).ToArray()));

        var answer = await ReadMessage();
        var (A, proof) = answer.Read((ref WireReader reader) => (reader.Take(reader.U16()), reader.Take(reader.U8())));
        var S = ModularPower.Bytes(N.Power(N.Multiply(Limbs(A), N.Power(verifier, Sha512(A, B))), b));
        var K = Sha512(S);
        byte[] mixed = [.. Sha512(SrpLogin.Modulus).Zip(Sha512(g), (left, right) => (byte)(left ^ right))];
        IsProofAccepted = LoginName == _setup.Username && proof.AsSpan().SequenceEqual(Sha512(mixed, Sha512(), Salt, A, B, K));
        if (IsProofAccepted == false)
        {
            await Write([0, 0, 0, 1]);
            return null;
        }
        var serverProof = Sha512(A, proof, K);
        if (_setup.ForgesProof) serverProof[0] ^= 0xff;
        var verdict = SrpLogin.Framed(new WireWriter().U8(64).Bytes(serverProof).U8(16).Zeros(16).U16(0).U32(0).ToArray());
        await Write([.. verdict, .. new WireWriter().U32(_setup.ResultWord).ToArray()]);
        return _setup.ResultWord == 0 ? SHA256.HashData(K)[..16] : null;
    }

    /// <summary>Čtečka je ref struct a přes await nepřežije.</summary>
    private sealed class WireReaderBox(byte[] data)
    {
        public T Read<T>(WireParser<T> parse)
        {
            var reader = new WireReader(data);
            return parse(ref reader);
        }
    }

    private async Task ServeSessionAsync(byte[] wrapKey)
    {
        if ((await Exactly(1))[0] != 0x81) throw new InvalidOperationException("nečekaný ClientInit");
        var name = Encoding.UTF8.GetBytes(_setup.Name);
        var field = new WireWriter();
        if (!_setup.AnswersInPlainForm)
        {
            byte third = 0x67;
            if (_setup.TakesEncryptedInput) third |= 0x80;
            if (_setup.StripsSetEncryption) third = (byte)(third & ~0x20);
            field.U16(0).U32((uint)_setup.Flags).Bytes([0xbf, 0xf6, third, 0x2f, 0xec]).Zeros(11);
        }
        field.Bytes(name);
        var desktop = Desktop;
        var init = new WireWriter().U16((ushort)desktop.Width).U16((ushort)desktop.Height);
        PixelFormat.Bgrx.Write(init);
        await Write(init.U32((uint)field.Count).Bytes(field.ToArray()).ToArray());

        var clear = new InboundBuffer();
        while (!_prelude.Contains(new Encryption(2)))
        {
            await Fill(clear);
            while (clear.TryParse(ParseMessage, out var message)) lock (_lock) _prelude.Add(message);
        }
        if (!clear.IsEmpty) throw new InvalidOperationException("klient po žádosti o šifrování pokračoval nešifrovaně");

        var keys = new RecordKeys(RandomNumberGenerator.GetBytes(16), RandomNumberGenerator.GetBytes(16));
        using var aes = Aes.Create();
        aes.SetKey(wrapKey);
        await Write(Update(RfbEncoding.AppleRekey, [0, 0, 0, 1, .. aes.EncryptEcb(keys.Key, PaddingMode.None), .. aes.EncryptEcb(keys.IV, PaddingMode.None)]));
        IsEncrypted = true;

        using var stop = new CancellationTokenSource();
        var writer = WriteOutboxAsync(new(keys));
        var heartbeat = BeatAsync(stop.Token);
        try { await ReadSessionAsync(keys); }
        finally
        {
            stop.Cancel();
            _outbox.Writer.TryComplete();
        }
        await Task.WhenAll(writer, heartbeat);
    }

    private async Task BeatAsync(CancellationToken stop)
    {
        try
        {
            while (_setup.Heartbeat is { } interval)
            {
                await Task.Delay(interval, stop);
                SendStatus((ushort)MiscStatus.Heartbeat);
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task WriteOutboxAsync(RecordSealer sealer)
    {
        await foreach (var message in _outbox.Reader.ReadAllAsync()) await _stream.WriteAsync(sealer.Seal(message()));
    }

    private async Task Fill(InboundBuffer buffer)
    {
        var chunk = new byte[65536];
        var count = await _stream.ReadAsync(chunk);
        if (count == 0) throw new ViewerHungUp();
        buffer.Append(chunk.AsSpan(0, count));
    }

    private async Task ReadSessionAsync(RecordKeys keys)
    {
        var opener = new RecordOpener(keys);
        using var aes = Aes.Create();
        aes.SetKey(keys.Key);
        InboundBuffer wire = new(), plain = new();
        while (true)
        {
            await Fill(wire);
            opener.Open(wire, plain);
            while (true)
            {
                SealedInput? input = null;
                var isWhole = plain.TryParse((ref WireReader reader) =>
                {
                    var ahead = reader;
                    if (!_setup.TakesEncryptedInput || ahead.U8() != ClientMessageType.EncryptedInputEvent) return ParseMessage(ref reader);
                    reader.Skip(1);
                    var flags = reader.U8();
                    var block = aes.DecryptEcb(reader.Span(16), PaddingMode.None);
                    Received parsed = EncryptedInput.Parse(block) switch
                    {
                        EncryptedInput.KeyEvent key => new Key(key.Keysym, key.IsDown),
                        EncryptedInput.PointerEvent pointer => new Pointer(pointer.ButtonMask, pointer.X, pointer.Y),
                        _ => throw new InvalidOperationException("blok není klávesa ani myš"),
                    };
                    input = new(parsed, flags, block);
                    return parsed;
                }, out var message);
                if (!isWhole) break;
                lock (_lock)
                {
                    _messages.Add(message);
                    if (input is not null) _sealed.Add(input);
                }
                Respond(message);
            }
        }
    }

    private void Respond(Received message)
    {
        switch (message)
        {
            case Encodings(var list):
                // Mac kóduje prvním obrazovým kodekem v seznamu.
                _isAdaptive = list.First(encoding => encoding is (int)RfbEncoding.Zlib or (int)RfbEncoding.AppleAdaptive) == (int)RfbEncoding.AppleAdaptive;
                if (!_hasLayout && _setup.SendsLayout) SendLayout(_setup.LayoutFlags);
                _hasLayout = true;
                break;
            case UpdateRequest { IsIncremental: false } when _setup.SendsPicture:
                if (_isAdaptive) SendWhite();
                else Repaint(new(Shown.Size), generation: 0);
                break;
            case DisplaySelected(var id) when id != _selection:
                lock (_lock) _selection = id;
                SendLayout(_setup.LayoutFlags);
                break;
            case PasteboardFetch(var token) when _setup.AnswersPasteboard:
                Send(new PasteboardReply(_setup.Pasteboard, token).Message);
                break;
        }
    }

    private sealed record PasteboardReply(IReadOnlyList<PasteboardItem> Items, uint Token)
    {
        public byte[] Message
        {
            get
            {
                var archive = Items.Count == 0 ? [] : Archive();
                var compressed = Deflate.CompressSyncFlushed(archive);
                return new WireWriter().U8(ServerMessageType.PasteboardData).Zeros(3).U32(Token).U32((uint)archive.Length).Bytes(Counted32(compressed)).ToArray();
            }
        }

        /// <summary>Na rozdíl od <see cref="PasteboardArchive.Encode"/> posílá i prázdné značky, jako správci hesel.</summary>
        private byte[] Archive()
        {
            var writer = new WireWriter();
            foreach (var item in Items)
            {
                writer.U32((uint)item.Representations.Count);
                foreach (var (name, data) in item.Representations) writer.Bytes(Counted32(Encoding.UTF8.GetBytes(name))).U64(0).Bytes(Counted32(data));
            }
            return writer.ToArray();
        }
    }

    /// <summary>Tabulky a jedna úplná změna, která vybílí všechny dlaždice: nejmenší možný obraz Adaptive.</summary>
    private void SendWhite()
    {
        var size = Shown.Size;
        SendRectangle(RfbEncoding.AppleAdaptive, Counted32([2, .. Enumerable.Repeat((byte)16, 128)]));
        var body = _setup.BreaksAdaptive ? [0, 3, 5, 0, 0, 6, 0, 0] : WhiteTiles((size.Width + 7) / 8 * ((size.Height + 7) / 8));
        SendRectangle(RfbEncoding.AppleAdaptive, Counted32(body), 0, 0, size.Width, size.Height);
    }

    public static byte[] WhiteTiles(int count)
    {
        if (count < 17) throw new ArgumentOutOfRangeException(nameof(count));
        // Jeden přeskočený bit, příkaz 0 (bílá) a opakování: pět jedniček a počet bez 17 po sedmi bitech od nejnižších.
        var bits = new StringBuilder("0000" + "11111");
        for (var rest = count - 17; ;)
        {
            var group = rest & 0x7f;
            rest >>= 7;
            bits.Append(Convert.ToString(rest > 0 ? group | 0x80 : group, 2).PadLeft(8, '0'));
            if (rest == 0) break;
        }
        bits.Append(Convert.ToString(0x6d, 2).PadLeft(8, '0'));
        while (bits.Length % 8 != 0) bits.Append('0');
        byte[] commands = [.. bits.ToString().Chunk(8).Select(octet => Convert.ToByte(new string(octet), 2))];
        var offset = 6 + commands.Length;
        return [0, 3, 5, (byte)(offset >> 16), (byte)(offset >> 8), (byte)offset, .. commands, 0x6d];
    }

    private static Received ParseMessage(ref WireReader reader)
    {
        var type = reader.U8();
        switch (type)
        {
            case ClientMessageType.SetPixelFormat:
                reader.Skip(19);
                return new PixelFormatSet();
            case ClientMessageType.SetEncodings:
                reader.Skip(1);
                var list = new int[reader.U16()];
                for (var index = 0; index < list.Length; index++) list[index] = reader.I32();
                return new Encodings(list);
            case ClientMessageType.FramebufferUpdateRequest:
                return new UpdateRequest(reader.U8() != 0, reader.U16(), reader.U16(), reader.U16(), reader.U16());
            case ClientMessageType.KeyEvent:
                var isDown = reader.U8() != 0;
                reader.Skip(2);
                return new Key(reader.U32(), isDown);
            case ClientMessageType.PointerEvent:
                return new Pointer(reader.U8(), reader.U16(), reader.U16());
            case ClientMessageType.AutoFramebufferUpdate:
                reader.Skip(3);
                var interval = reader.U32();
                reader.Skip(4);
                return new AutoUpdate(interval, reader.U16(), reader.U16());
            case ClientMessageType.SetMode:
                reader.Skip(1);
                return new Mode(reader.U16());
            case ClientMessageType.PasteboardFetch:
                reader.Skip(3);
                return new PasteboardFetch(reader.U32());
            case ClientMessageType.PasteboardData:
                reader.Skip(3);
                return new Pasteboard(new(false, reader.U32(), reader.I32(), reader.Take(reader.I32())));
            case ClientMessageType.SetDisplay:
                var isAll = reader.U8() != 0;
                reader.Skip(2);
                var id = reader.U32();
                return new DisplaySelected(isAll ? null : id);
            case ClientMessageType.SetEncryption:
                reader.Skip(1);
                var command = reader.U16();
                reader.Skip(command == 1 ? 8 : 4);
                return new Encryption(command);
            case ClientMessageType.AutoPasteboard:
                reader.Skip(7);
                return new AutoPasteboard();
            case ClientMessageType.ViewerInfo:
                reader.Skip(1);
                int length = reader.U16();
                reader.Skip(length);
                return new ViewerInfo(length);
            case ClientMessageType.Event2:
                reader.Skip(1);
                var body = reader.Sub(reader.U16());
                body.Skip(4 + 6 + 12);
                int deltaX = body.I32(), deltaY = body.I32();
                body.Skip(4 + 12);
                var isContinuous = body.U32() != 0;
                return new Scroll(deltaX, deltaY, body.U16(), body.U16(), isContinuous);
            default:
                throw new MalformedException($"zpráva klienta {type}");
        }
    }
}
