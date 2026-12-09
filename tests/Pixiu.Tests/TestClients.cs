using System.Buffers;
using System.Buffers.Binary;
using System.IO.Hashing;
using System.Net;
using System.Net.Sockets;
using Pixiu.Protocol;
using Pixiu.Transport.Kcp;

namespace Pixiu.Gateway.Tests;

internal sealed class RawTestPacket(ushort protoId, uint messageId, byte[] payload)
{
    public ushort ProtoId { get; } = protoId;
    public uint MessageId { get; } = messageId;
    public byte[] Payload { get; } = payload;
}

internal static class TestWireHelper
{
    public static byte[] EncodePacket(
        ushort protoId,
        uint messageId,
        ReadOnlySpan<byte> payload,
        uint seed,
        ProtocolOptions options)
    {
        var buf = new byte[ProtocolOptions.HeaderSize + payload.Length];
        GamePacketEncoder.EncodeToSpan(buf, protoId, messageId, payload, seed, options);
        return buf;
    }

    public static RawTestPacket DecodePacket(ReadOnlySpan<byte> frame, uint seed, ProtocolOptions options)
    {
        var totalLen = BinaryPrimitives.ReadInt32BigEndian(frame[0..4]);
        var protoId = BinaryPrimitives.ReadUInt16BigEndian(frame[4..6]);
        var msgId = BinaryPrimitives.ReadUInt32BigEndian(frame[6..10]);
        var expectedCrc = BinaryPrimitives.ReadUInt32BigEndian(frame[10..14]);
        var bodyLen = totalLen - ProtocolOptions.HeaderSize;

        var body = bodyLen > 0 ? frame.Slice(ProtocolOptions.HeaderSize, bodyLen).ToArray() : [];
        if (bodyLen > 0)
        {
            if (options.ValidateCrc32)
            {
                var actual = Crc32.HashToUInt32(body);
                if (actual != expectedCrc)
                {
                    throw new InvalidOperationException($"Client CRC mismatch: expected 0x{expectedCrc:X8}, actual 0x{actual:X8}");
                }
            }

            if (seed != 0)
            {
                options.Cipher.Transform(body, seed, msgId);
            }
        }

        return new RawTestPacket(protoId, msgId, body);
    }
}

internal sealed class TcpTestClient : IAsyncDisposable
{
    private readonly Socket _socket = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
    private readonly ProtocolOptions _options;
    public uint Seed { get; set; }

    public TcpTestClient(ProtocolOptions options) => _options = options;

    public async Task ConnectAsync(IPEndPoint ep) => await _socket.ConnectAsync(ep);

    public async Task SendRawAsync(ReadOnlyMemory<byte> raw)
    {
        var offset = 0;
        while (offset < raw.Length)
        {
            var sent = await _socket.SendAsync(raw.Slice(offset), SocketFlags.None);
            offset += sent;
        }
    }

    public Task SendAsync(ushort protoId, uint msgId, ReadOnlySpan<byte> payload)
    {
        var frame = TestWireHelper.EncodePacket(protoId, msgId, payload, Seed, _options);
        return SendRawAsync(frame);
    }

    public async Task<RawTestPacket> ReceiveAsync(CancellationToken ct = default)
    {
        var header = new byte[ProtocolOptions.HeaderSize];
        await ReadExactAsync(header, ct);
        var totalLen = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(0, 4));
        var full = new byte[totalLen];
        header.CopyTo(full, 0);
        if (totalLen > ProtocolOptions.HeaderSize)
        {
            await ReadExactAsync(full.AsMemory(ProtocolOptions.HeaderSize), ct);
        }

        return TestWireHelper.DecodePacket(full, Seed, _options);
    }

    private async Task ReadExactAsync(Memory<byte> target, CancellationToken ct)
    {
        var offset = 0;
        while (offset < target.Length)
        {
            var n = await _socket.ReceiveAsync(target.Slice(offset), SocketFlags.None, ct);
            if (n <= 0)
            {
                throw new EndOfStreamException("TCP connection closed by peer.");
            }

            offset += n;
        }
    }

    public async Task<(bool Ok, long RoleId, uint Seed)> AuthenticateAsync(long roleId, uint msgId = 1)
    {
        var req = new byte[8];
        BinaryPrimitives.WriteInt64BigEndian(req, roleId);
        await SendAsync(GatewayProtoIds.AuthReq, msgId, req);
        var res = await ReceiveAsync();
        var ok = res.Payload[0] == 1;
        var assignedRole = BinaryPrimitives.ReadInt64BigEndian(res.Payload.AsSpan(1, 8));
        var seed = BinaryPrimitives.ReadUInt32BigEndian(res.Payload.AsSpan(9, 4));
        if (ok)
        {
            Seed = seed;
        }

        return (ok, assignedRole, seed);
    }

    public ValueTask DisposeAsync()
    {
        _socket.Dispose();
        return ValueTask.CompletedTask;
    }
}

internal sealed class UdpTestClient : IAsyncDisposable
{
    private readonly Socket _socket = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
    private readonly IPEndPoint _serverEp;
    private readonly ProtocolOptions _options;
    public uint Seed { get; set; }

    public UdpTestClient(IPEndPoint serverEp, ProtocolOptions options)
    {
        _serverEp = serverEp;
        _options = options;
        _socket.Connect(serverEp);
    }

    public Task SendAsync(ushort protoId, uint msgId, ReadOnlySpan<byte> payload)
    {
        var frame = TestWireHelper.EncodePacket(protoId, msgId, payload, Seed, _options);
        return _socket.SendAsync(frame, SocketFlags.None);
    }

    public async Task<RawTestPacket> ReceiveAsync(CancellationToken ct = default)
    {
        var buf = new byte[65507];
        var n = await _socket.ReceiveAsync(buf, SocketFlags.None, ct);
        return TestWireHelper.DecodePacket(buf.AsSpan(0, n), Seed, _options);
    }

    public async Task<(bool Ok, long RoleId, uint Seed)> AuthenticateAsync(long roleId, uint msgId = 1)
    {
        var req = new byte[8];
        BinaryPrimitives.WriteInt64BigEndian(req, roleId);
        await SendAsync(GatewayProtoIds.AuthReq, msgId, req);
        var res = await ReceiveAsync();
        var ok = res.Payload[0] == 1;
        var assignedRole = BinaryPrimitives.ReadInt64BigEndian(res.Payload.AsSpan(1, 8));
        var seed = BinaryPrimitives.ReadUInt32BigEndian(res.Payload.AsSpan(9, 4));
        if (ok)
        {
            Seed = seed;
        }

        return (ok, assignedRole, seed);
    }

    public ValueTask DisposeAsync()
    {
        _socket.Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// Real KCP test client speaking ikcp over UDP, with optional simulated packet drop rate for weak-network testing.
/// </summary>
internal sealed class KcpTestClient : IAsyncDisposable
{
    private readonly Socket _socket = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
    private readonly PixiuKcpEngine _kcp;
    private readonly Lock _lock = new();
    private readonly ProtocolOptions _options;
    private readonly double _dropProbability;
    private readonly Random _rng = new(42);
    private readonly MemoryStream _streamBuffer = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _recvTask;
    private readonly Task _tickTask;
    private readonly SemaphoreSlim _dataSignal = new(0);

    public uint Seed { get; set; }
    public int SimulatedDrops { get; private set; }

    public KcpTestClient(IPEndPoint serverEp, uint conv, ProtocolOptions options, double dropProbability = 0.0)
    {
        _options = options;
        _dropProbability = dropProbability;
        _socket.Connect(serverEp);

        _kcp = new PixiuKcpEngine(conv, OnOutput)
        {
            DeadLinkThreshold = 40,
        };
        _kcp.SetMtu(1400);
        _kcp.SetWindowSize(256, 256);
        _kcp.ConfigureNoDelay(true, 1, 10, 2, true, true);
        _kcp.ConfigureRto(null, 30, null);
        _kcp.Update(unchecked((uint)Environment.TickCount64));

        _recvTask = ReceiveUdpLoopAsync(_cts.Token);
        _tickTask = TickLoopAsync(_cts.Token);
    }

    private void OnOutput(ReadOnlySpan<byte> data)
    {
        if (_dropProbability > 0 && _rng.NextDouble() < _dropProbability)
        {
            SimulatedDrops++;
            return;
        }

        try
        {
            _socket.Send(data, SocketFlags.None);
        }
        catch { }
    }

    private async Task ReceiveUdpLoopAsync(CancellationToken ct)
    {
        var buf = new byte[4096];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var n = await _socket.ReceiveAsync(buf, SocketFlags.None, ct).ConfigureAwait(false);
                if (n < PixiuKcpEngine.HeaderSize)
                {
                    continue;
                }

                var gotPayload = false;
                lock (_lock)
                {
                    _kcp.Input(buf.AsSpan(0, n));
                    while (_kcp.CanReceive())
                    {
                        var size = _kcp.PeekSize();
                        if (size <= 0) break;
                        var tmp = ArrayPool<byte>.Shared.Rent(size);
                        try
                        {
                            var r = _kcp.Receive(tmp.AsSpan(0, size));
                            if (r > 0)
                            {
                                _streamBuffer.Position = _streamBuffer.Length;
                                _streamBuffer.Write(tmp, 0, r);
                                gotPayload = true;
                            }
                        }
                        finally
                        {
                            ArrayPool<byte>.Shared.Return(tmp);
                        }
                    }

                    _kcp.Flush(unchecked((uint)Environment.TickCount64));
                }

                if (gotPayload)
                {
                    _dataSignal.Release();
                }
            }
        }
        catch { }
    }

    private async Task TickLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(10));
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                lock (_lock)
                {
                    _kcp.Update(unchecked((uint)Environment.TickCount64));
                }
            }
        }
        catch { }
    }

    public Task SendAsync(ushort protoId, uint msgId, ReadOnlySpan<byte> payload)
    {
        var frame = TestWireHelper.EncodePacket(protoId, msgId, payload, Seed, _options);
        lock (_lock)
        {
            _kcp.Send(frame);
            _kcp.Flush(unchecked((uint)Environment.TickCount64));
        }

        return Task.CompletedTask;
    }

    public async Task<RawTestPacket> ReceiveAsync(CancellationToken ct = default)
    {
        while (true)
        {
            lock (_lock)
            {
                if (_streamBuffer.Length >= ProtocolOptions.HeaderSize)
                {
                    var bytes = _streamBuffer.GetBuffer();
                    var totalLen = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(0, 4));
                    if (_streamBuffer.Length >= totalLen)
                    {
                        var pkt = TestWireHelper.DecodePacket(bytes.AsSpan(0, totalLen), Seed, _options);
                        var remaining = (int)_streamBuffer.Length - totalLen;
                        if (remaining > 0)
                        {
                            Buffer.BlockCopy(bytes, totalLen, bytes, 0, remaining);
                        }

                        _streamBuffer.SetLength(remaining);
                        return pkt;
                    }
                }
            }

            await _dataSignal.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    public async Task<(bool Ok, long RoleId, uint Seed)> AuthenticateAsync(long roleId, uint msgId = 1, CancellationToken ct = default)
    {
        var req = new byte[8];
        BinaryPrimitives.WriteInt64BigEndian(req, roleId);
        await SendAsync(GatewayProtoIds.AuthReq, msgId, req);
        var res = await ReceiveAsync(ct);
        var ok = res.Payload[0] == 1;
        var assignedRole = BinaryPrimitives.ReadInt64BigEndian(res.Payload.AsSpan(1, 8));
        var seed = BinaryPrimitives.ReadUInt32BigEndian(res.Payload.AsSpan(9, 4));
        if (ok)
        {
            Seed = seed;
        }

        return (ok, assignedRole, seed);
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _socket.Dispose();
        try { await Task.WhenAll(_recvTask, _tickTask); } catch { }
        _cts.Dispose();
        _dataSignal.Dispose();
        _streamBuffer.Dispose();
    }
}
