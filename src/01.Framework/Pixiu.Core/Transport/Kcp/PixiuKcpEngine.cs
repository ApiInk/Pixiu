using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Pixiu.Transport.Kcp;

/// <summary>
/// KCP 底层 UDP 数据报零分配输出委托（直接接收栈缓冲或切片，无需分配托管数组或 <see cref="Memory{T}"/> 包装）。
/// </summary>
/// <param name="datagram">编码完成的单个 UDP 数据报字节切片（长度不超过配置的 MTU）。</param>
public delegate void KcpDatagramOutput(ReadOnlySpan<byte> datagram);

/// <summary>
/// Pixiu 100% 自研洁净室（Clean-Room）零 GC、NativeAOT 友好的 KCP ARQ 可靠 UDP 协议状态机引擎。
/// </summary>
/// <remarks>
/// <para>
/// 在严格遵循 24 字节小端序（Little-Endian）标准 KCP 线格式规范（可与 C / C++ / Go / Rust / Unity 标准 KCP 客户端 100% 互通）的前提下，
/// 针对现代 .NET 高并发游戏网关彻底重构了内存与数据结构布局：
/// </para>
/// <list type="bullet">
///   <item><description><b>零节点对象分配</b>：彻底废除传统的 <c>class Segment</c>、<c>LinkedList&lt;T&gt;</c> 与 <c>ConcurrentBag</c>；发送在途窗口（<c>_txSlots</c>）与乱序接收重组窗口（<c>_rxSlots</c>）均采用按序列号直接寻址的值类型环形槽位表，选择性 <c>ACK</c> 确认与乱序去重插入复杂度从 <c>O(W)</c> 降至严格 <b><c>O(1)</c></b>。</description></item>
///   <item><description><b>池化载荷 + 栈上合包刷出</b>：所有待发与待读载荷向 <see cref="ArrayPool{T}.Shared"/> 按需租借并在 <c>UNA</c>/<c>ACK</c> 或应用层 <see cref="Receive"/> 完成后立即归还；<see cref="Flush(uint)"/> 使用 <c>stackalloc byte[2048]</c> 在栈上完成多帧合包并通过 <see cref="KcpDatagramOutput"/> 零拷贝直发 Socket，消除每连接常驻 4.2 KB 缓冲数组。</description></item>
///   <item><description><b>完整 ARQ 能力</b>：支持 Jacobson/Karels 平滑 RTT 估算、NoDelay 1.5x 低延迟 RTO 退避、跨越阈值快速重传（Fast Retransmit）、AIMD 拥塞窗口与游戏无拥塞直发模式、零窗口指数退避探测（<c>WASK</c>/<c>WINS</c>）、流模式尾部自动拼包与消息模式分片重组，以及死链阈值检测。</description></item>
/// </list>
/// </remarks>
public sealed class PixiuKcpEngine : IDisposable
{
    /// <summary>KCP 协议固定包头长度（24 字节小端序）。</summary>
    public const int HeaderSize = 24;

    /// <summary>数据推送帧命令字（81）。</summary>
    public const byte CmdPush = 81;

    /// <summary>选择性确认帧命令字（82）。</summary>
    public const byte CmdAck = 82;

    /// <summary>远端接收窗口探测请求命令字（83）。</summary>
    public const byte CmdWindowProbe = 83;

    /// <summary>本地可用接收窗口通告命令字（84）。</summary>
    public const byte CmdWindowTell = 84;

    private const uint ProbeAskFlag = 1u;
    private const uint ProbeTellFlag = 2u;

    private const int DefaultMtu = 1400;
    private const int MinMtu = HeaderSize + 16;
    private const uint DefaultSendWindow = 32;
    private const uint DefaultReceiveWindow = 128;
    private const uint DefaultRtoMs = 200;
    private const uint DefaultMinRtoMs = 100;
    private const uint FastModeMinRtoMs = 30;
    private const uint DefaultMaxRtoMs = 60_000;
    private const uint DefaultIntervalMs = 100;
    private const uint ProbeInitMs = 7_000;
    private const uint ProbeMaxMs = 120_000;
    private const uint DefaultFastAckLimit = 5;
    private const uint DefaultDeadLink = 20;

    private struct PacketSlot
    {
        public bool Occupied;
        public uint Sn;
        public uint Ts;
        public uint ResendTs;
        public uint Rto;
        public uint FastAck;
        public uint TransmitCount;
        public byte Frg;
        public ushort Length;
        public ushort ReadOffset;
        public byte[]? PooledPayload;

        public void ReleasePayload()
        {
            var buf = PooledPayload;
            PooledPayload = null;
            Occupied = false;
            Length = 0;
            ReadOffset = 0;
            if (buf is not null)
            {
                ArrayPool<byte>.Shared.Return(buf);
            }
        }
    }

    private readonly record struct AckRecord(uint Sn, uint Ts);

    private struct FrameRing
    {
        private PacketSlot[] _items;
        private int _head;
        private int _count;

        public readonly int Count => _count;

        public FrameRing(int initialCapacity)
        {
            var cap = (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(8, initialCapacity));
            _items = new PacketSlot[cap];
            _head = 0;
            _count = 0;
        }

        public void Enqueue(in PacketSlot item)
        {
            if (_count == _items.Length)
            {
                Grow();
            }

            var idx = (_head + _count) & (_items.Length - 1);
            _items[idx] = item;
            _count++;
        }

        public PacketSlot Dequeue()
        {
            var idx = _head;
            var item = _items[idx];
            _items[idx] = default;
            _head = (_head + 1) & (_items.Length - 1);
            _count--;
            return item;
        }

        public readonly ref PacketSlot PeekHeadRef() => ref _items[_head];

        public readonly ref PacketSlot PeekTailRef()
        {
            var idx = (_head + _count - 1) & (_items.Length - 1);
            return ref _items[idx];
        }

        public readonly ref PacketSlot ElementAtRef(int offset)
        {
            var idx = (_head + offset) & (_items.Length - 1);
            return ref _items[idx];
        }

        public void ReleaseAllPayloads()
        {
            for (var i = 0; i < _count; i++)
            {
                var idx = (_head + i) & (_items.Length - 1);
                _items[idx].ReleasePayload();
            }
            _head = 0;
            _count = 0;
        }

        private void Grow()
        {
            var next = new PacketSlot[_items.Length * 2];
            var mask = _items.Length - 1;
            for (var i = 0; i < _count; i++)
            {
                next[i] = _items[(_head + i) & mask];
            }
            _items = next;
            _head = 0;
        }
    }

    private readonly uint _conv;
    private readonly KcpDatagramOutput _output;

    private int _mtu = DefaultMtu;
    private int _mss = DefaultMtu - HeaderSize;

    private uint _sndUna;
    private uint _sndNxt;
    private uint _rcvNxt;

    private uint _sndWnd = DefaultSendWindow;
    private uint _rcvWnd = DefaultReceiveWindow;
    private uint _rmtWnd = DefaultReceiveWindow;
    private uint _cwnd = 1;
    private uint _ssthresh = 2;
    private uint _incr;

    private int _srtt;
    private int _rttVar;
    private uint _rxRto = DefaultRtoMs;
    private uint _rxMinRto = DefaultMinRtoMs;
    private uint _rxMaxRto = DefaultMaxRtoMs;

    private uint _intervalMs = DefaultIntervalMs;
    private uint _currentMs;
    private uint _nextFlushMs = DefaultIntervalMs;
    private bool _hasUpdated;

    private bool _noDelay;
    private int _noDelayLevel;
    private uint _fastResendTrigger;
    private uint _fastResendLimit = DefaultFastAckLimit;
    private bool _noCongestionControl;
    private bool _streamMode;
    private uint _deadLinkThreshold = DefaultDeadLink;
    private bool _isDeadLink;

    private uint _probeFlags;
    private uint _probeWaitMs;
    private uint _nextProbeTs;

    private PacketSlot[] _txSlots;
    private int _txMask;
    private int _inFlightCount;

    private PacketSlot[] _rxSlots;
    private int _rxMask;

    private FrameRing _txQueue;
    private FrameRing _rxQueue;

    private AckRecord[] _ackList = new AckRecord[16];
    private int _ackCount;
    private long _pendingSendBytes;
    private bool _disposed;

    /// <summary>获取当前会话的 32 位 KCP 会话标识（Conversation ID）。</summary>
    public uint Conv => _conv;

    /// <summary>获取当前配置的最大传输单元（MTU，字节）。</summary>
    public int Mtu => _mtu;

    /// <summary>获取单个 KCP 分段可承载的最大有效载荷字节数（<c>MTU - 24</c>）。</summary>
    public int Mss => _mss;

    /// <summary>获取当前连接是否因单段连续重传达到 <see cref="DeadLinkThreshold"/> 而被判定为死链。</summary>
    public bool IsDeadLink => _isDeadLink;

    /// <summary>获取或设置死链判定重传次数阈值（默认 20，网关快速模式常设为 40）。</summary>
    public uint DeadLinkThreshold
    {
        get => _deadLinkThreshold;
        set => _deadLinkThreshold = Math.Max(1u, value);
    }

    /// <summary>获取当前尚未确认（发送队列 + 在途窗口）的总分段数。</summary>
    public int UnacknowledgedPacketCount => _txQueue.Count + _inFlightCount;

    /// <summary>获取当前尚未确认（发送队列 + 在途窗口）的应用层载荷总字节数（不含 24 字节包头）。</summary>
    public long PendingSendBytes => _pendingSendBytes;

    /// <summary>获取当前平滑估算的往返时延 SRTT（毫秒）。</summary>
    public int SmoothedRttMs => _srtt;

    /// <summary>获取当前动态计算的重传超时时间 RTO（毫秒）。</summary>
    public uint CurrentRtoMs => _rxRto;

    /// <summary>
    /// 初始化洁净室零 GC KCP 协议引擎实例。
    /// </summary>
    /// <param name="conv">双方约定的 32 位会话编号。</param>
    /// <param name="output">编码完成的底层 UDP 数据报刷出回调。</param>
    public PixiuKcpEngine(uint conv, KcpDatagramOutput output)
    {
        ArgumentNullException.ThrowIfNull(output);
        _conv = conv;
        _output = output;

        var txCap = ComputeSlotCapacity(_sndWnd);
        _txSlots = new PacketSlot[txCap];
        _txMask = txCap - 1;

        var rxCap = ComputeSlotCapacity(_rcvWnd);
        _rxSlots = new PacketSlot[rxCap];
        _rxMask = rxCap - 1;

        _txQueue = new FrameRing(32);
        _rxQueue = new FrameRing(32);
    }

    /// <summary>
    /// 配置最大传输单元 MTU（字节，有效范围 <c>[40..65507]</c>）。
    /// </summary>
    public void SetMtu(int mtu)
    {
        if (mtu < MinMtu || mtu > 65507)
        {
            throw new ArgumentOutOfRangeException(nameof(mtu), $"MTU must be between {MinMtu} and 65507.");
        }

        _mtu = mtu;
        _mss = mtu - HeaderSize;
    }

    /// <summary>
    /// 配置发送窗口与接收窗口大小（单位：分段数），自动无损扩容内部 O(1) 环形序列槽位表。
    /// </summary>
    public void SetWindowSize(int sendWindow, int receiveWindow)
    {
        if (sendWindow > 0)
        {
            var nextSnd = (uint)Math.Clamp(sendWindow, 2, 32768);
            var requiredTxCap = ComputeSlotCapacity(nextSnd);
            if (requiredTxCap > _txSlots.Length)
            {
                var resized = new PacketSlot[requiredTxCap];
                var newMask = requiredTxCap - 1;
                for (var s = _sndUna; TimeDiff(_sndNxt, s) > 0; s++)
                {
                    ref var oldSlot = ref _txSlots[(int)(s & (uint)_txMask)];
                    if (oldSlot.Occupied)
                    {
                        resized[(int)(s & (uint)newMask)] = oldSlot;
                    }
                }
                _txSlots = resized;
                _txMask = newMask;
            }
            _sndWnd = nextSnd;
        }

        if (receiveWindow > 0)
        {
            // 接收窗口至少大于最大分片深度以保障消息模式大包顺利重组
            var nextRcv = (uint)Math.Clamp(Math.Max(receiveWindow, 128), 16, 32768);
            var requiredRxCap = ComputeSlotCapacity(nextRcv);
            if (requiredRxCap > _rxSlots.Length)
            {
                var resized = new PacketSlot[requiredRxCap];
                var newMask = requiredRxCap - 1;
                for (var i = 0; i < _rxSlots.Length; i++)
                {
                    if (_rxSlots[i].Occupied)
                    {
                        var sn = _rxSlots[i].Sn;
                        resized[(int)(sn & (uint)newMask)] = _rxSlots[i];
                    }
                }
                _rxSlots = resized;
                _rxMask = newMask;
            }
            _rcvWnd = nextRcv;
        }
    }

    /// <summary>
    /// 配置低延迟快速重传、刷新周期、拥塞控制开关与流/消息模式。
    /// </summary>
    public void ConfigureNoDelay(
        bool noDelay,
        int noDelayLevel = 1,
        int intervalMs = 10,
        int fastResend = 2,
        bool noCongestionControl = true,
        bool streamMode = true)
    {
        _noDelay = noDelay && noDelayLevel > 0;
        _noDelayLevel = _noDelay ? noDelayLevel : 0;
        _rxMinRto = _noDelay ? FastModeMinRtoMs : DefaultMinRtoMs;
        _intervalMs = (uint)Math.Clamp(intervalMs, 5, 5_000);
        _fastResendTrigger = fastResend > 0 ? (uint)fastResend : 0u;
        _noCongestionControl = noCongestionControl;
        _streamMode = streamMode;
    }

    /// <summary>
    /// 微调最小/初始/最大重传超时 RTO 参数（毫秒）。
    /// </summary>
    public void ConfigureRto(int? initialRtoMs = null, int? minRtoMs = null, int? maxRtoMs = null)
    {
        if (minRtoMs is > 0)
        {
            _rxMinRto = (uint)Math.Clamp(minRtoMs.Value, 10, 10_000);
        }
        if (maxRtoMs is > 0)
        {
            _rxMaxRto = (uint)Math.Max((int)_rxMinRto, maxRtoMs.Value);
        }
        if (initialRtoMs is > 0)
        {
            _rxRto = Math.Clamp((uint)initialRtoMs.Value, _rxMinRto, _rxMaxRto);
        }
        else if (_rxRto < _rxMinRto)
        {
            _rxRto = _rxMinRto;
        }
    }

    /// <summary>
    /// 将应用层字节切片排入发送队列（流模式自动合并尾部分段，消息模式自动按 MSS 切分并编码 <c>Frg</c> 倒序标记）。
    /// </summary>
    /// <returns>成功入队返回 <c>0</c>；消息分片数超限返回 <c>-2</c>；连接已标记死链或已释放返回 <c>-1</c>。</returns>
    public int Send(ReadOnlySpan<byte> payload)
    {
        if (_disposed || _isDeadLink)
        {
            return -1;
        }

        if (payload.IsEmpty)
        {
            if (_streamMode)
            {
                return 0;
            }

            // 消息模式允许发送 0 字节空消息帧
            var emptySlot = new PacketSlot
            {
                Occupied = true,
                Frg = 0,
                Length = 0,
                PooledPayload = null,
            };
            _txQueue.Enqueue(in emptySlot);
            return 0;
        }

        var offset = 0;

        // 1. 流模式尾包自动合并：若发送队列尾部分段尚未填满 MSS，直接追加至其池化缓冲区（零额外租借）
        if (_streamMode && _txQueue.Count > 0)
        {
            ref var tail = ref _txQueue.PeekTailRef();
            var freeInTail = _mss - tail.Length;
            if (freeInTail > 0)
            {
                if (tail.PooledPayload is null)
                {
                    tail.PooledPayload = ArrayPool<byte>.Shared.Rent(_mss);
                }
                else if (tail.PooledPayload.Length < _mss)
                {
                    var larger = ArrayPool<byte>.Shared.Rent(_mss);
                    tail.PooledPayload.AsSpan(0, tail.Length).CopyTo(larger);
                    ArrayPool<byte>.Shared.Return(tail.PooledPayload);
                    tail.PooledPayload = larger;
                }

                var appendLen = Math.Min(payload.Length, freeInTail);
                payload.Slice(0, appendLen).CopyTo(tail.PooledPayload.AsSpan(tail.Length, appendLen));
                tail.Length = (ushort)(tail.Length + appendLen);
                tail.Frg = 0;
                offset += appendLen;
            }

            if (offset >= payload.Length)
            {
                _pendingSendBytes += payload.Length;
                return 0;
            }
        }

        var remaining = payload.Length - offset;
        var segmentCount = remaining <= _mss ? 1 : (remaining + _mss - 1) / _mss;

        // 消息模式下单条消息分片数不得超过单字节 Frg 上限 (255) 且必须小于对端接收窗口以防重组死锁
        if (!_streamMode && (segmentCount > 255 || (uint)segmentCount >= _rcvWnd))
        {
            return -2;
        }

        for (var i = 0; i < segmentCount; i++)
        {
            var chunkLen = Math.Min(_mss, payload.Length - offset);
            byte[]? buf = null;
            if (chunkLen > 0)
            {
                buf = ArrayPool<byte>.Shared.Rent(_mss);
                payload.Slice(offset, chunkLen).CopyTo(buf.AsSpan(0, chunkLen));
            }

            var slot = new PacketSlot
            {
                Occupied = true,
                Frg = _streamMode ? (byte)0 : (byte)(segmentCount - 1 - i),
                Length = (ushort)chunkLen,
                ReadOffset = 0,
                PooledPayload = buf,
            };
            _txQueue.Enqueue(in slot);
            offset += chunkLen;
        }

        _pendingSendBytes += payload.Length;
        return 0;
    }

    /// <summary>
    /// 检查接收队列当前是否已有完整可读的应用层字节流或消息。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool CanReceive() => PeekSize() >= 0;

    /// <summary>
    /// 探测下一条可读消息（消息模式）或当前连续可读总字节数（流模式）；尚无完整可读数据时返回 <c>-1</c>。
    /// </summary>
    public int PeekSize()
    {
        if (_rxQueue.Count == 0)
        {
            return -1;
        }

        ref var head = ref _rxQueue.PeekHeadRef();
        if (_streamMode)
        {
            var totalStreamBytes = 0;
            for (var i = 0; i < _rxQueue.Count; i++)
            {
                ref var seg = ref _rxQueue.ElementAtRef(i);
                totalStreamBytes += seg.Length - seg.ReadOffset;
            }
            return totalStreamBytes;
        }

        if (head.Frg == 0)
        {
            return head.Length;
        }

        if (_rxQueue.Count < head.Frg + 1)
        {
            return -1;
        }

        var totalMsgBytes = 0;
        for (var i = 0; i < _rxQueue.Count; i++)
        {
            ref var seg = ref _rxQueue.ElementAtRef(i);
            totalMsgBytes += seg.Length;
            if (seg.Frg == 0)
            {
                return totalMsgBytes;
            }
        }

        return -1;
    }

    /// <summary>
    /// 从已重组就绪的接收队列读取数据到 <paramref name="destination"/>，并立即将消费完的缓冲区归还 <see cref="ArrayPool{T}.Shared"/>。
    /// </summary>
    /// <returns>实际读取的字节数（消息模式下空消息为 <c>0</c>）；尚无可读数据返回 <c>-1</c>；消息模式下目标切片过小返回 <c>-3</c>。</returns>
    public int Receive(Span<byte> destination)
    {
        if (_rxQueue.Count == 0)
        {
            return -1;
        }

        var peekSize = PeekSize();
        if (peekSize < 0)
        {
            return -1;
        }

        if (!_streamMode && destination.Length < peekSize)
        {
            return -3;
        }

        var wasWindowFull = (uint)_rxQueue.Count >= _rcvWnd;
        var copied = 0;

        if (_streamMode)
        {
            while (_rxQueue.Count > 0)
            {
                ref var head = ref _rxQueue.PeekHeadRef();
                var avail = head.Length - head.ReadOffset;
                if (avail <= 0)
                {
                    var emptyDone = _rxQueue.Dequeue();
                    emptyDone.ReleasePayload();
                    continue;
                }

                if (copied >= destination.Length)
                {
                    break;
                }

                var take = Math.Min(avail, destination.Length - copied);
                if (take > 0 && head.PooledPayload is not null)
                {
                    head.PooledPayload.AsSpan(head.ReadOffset, take).CopyTo(destination.Slice(copied, take));
                    head.ReadOffset = (ushort)(head.ReadOffset + take);
                    copied += take;
                }

                if (head.ReadOffset >= head.Length)
                {
                    var done = _rxQueue.Dequeue();
                    done.ReleasePayload();
                }
                else
                {
                    break;
                }
            }
        }
        else
        {
            while (_rxQueue.Count > 0)
            {
                var seg = _rxQueue.Dequeue();
                var isLastFrag = seg.Frg == 0;
                if (seg.Length > 0 && seg.PooledPayload is not null)
                {
                    seg.PooledPayload.AsSpan(0, seg.Length).CopyTo(destination.Slice(copied, seg.Length));
                    copied += seg.Length;
                }
                seg.ReleasePayload();
                if (isLastFrag)
                {
                    break;
                }
            }
        }

        // 将已按序排好但在乱序窗口中等待接收队列腾出槽位的连续包推进 _rxQueue
        PromoteContiguousRxSlotsToQueue();

        // 若此前本地接收队列曾满载通告了 0 窗口，一旦腾出空间立即排入 WINS 通告唤醒对端发送
        if (wasWindowFull && (uint)_rxQueue.Count < _rcvWnd)
        {
            _probeFlags |= ProbeTellFlag;
        }

        return copied;
    }

    /// <summary>
    /// 将收到的单个底层 UDP 数据报（可能合并了多个 24B 头的 KCP 子帧）注入协议状态机。
    /// </summary>
    /// <returns>全部子帧解析合法返回 <c>0</c>；头部截断、<c>Conv</c> 不匹配或未知命令字返回负数错误码。</returns>
    public int Input(ReadOnlySpan<byte> datagram)
    {
        if (_disposed || datagram.Length < HeaderSize)
        {
            return -1;
        }

        var prevUna = _sndUna;
        var hasAck = false;
        uint maxAckSn = 0;
        uint latestAckTs = 0;
        var pos = 0;

        while (datagram.Length - pos >= HeaderSize)
        {
            var header = datagram.Slice(pos, HeaderSize);
            var conv = BinaryPrimitives.ReadUInt32LittleEndian(header[0..4]);
            if (conv != _conv)
            {
                return -1;
            }

            var cmd = header[4];
            var frg = header[5];
            var wnd = BinaryPrimitives.ReadUInt16LittleEndian(header[6..8]);
            var ts = BinaryPrimitives.ReadUInt32LittleEndian(header[8..12]);
            var sn = BinaryPrimitives.ReadUInt32LittleEndian(header[12..16]);
            var una = BinaryPrimitives.ReadUInt32LittleEndian(header[16..20]);
            var len = BinaryPrimitives.ReadUInt32LittleEndian(header[20..24]);
            pos += HeaderSize;

            if (len > (uint)(datagram.Length - pos))
            {
                return -2;
            }

            if (cmd is not (CmdPush or CmdAck or CmdWindowProbe or CmdWindowTell))
            {
                return -3;
            }

            var payloadSlice = datagram.Slice(pos, (int)len);
            pos += (int)len;

            _rmtWnd = wnd;
            ProcessIncomingUna(una);

            switch (cmd)
            {
                case CmdAck:
                {
                    if (_hasUpdated && TimeDiff(_currentMs, ts) >= 0)
                    {
                        UpdateRttSample(TimeDiff(_currentMs, ts));
                    }

                    ProcessSelectiveAck(sn);
                    if (!hasAck || TimeDiff(sn, maxAckSn) > 0)
                    {
                        hasAck = true;
                        maxAckSn = sn;
                        latestAckTs = ts;
                    }
                    break;
                }

                case CmdPush:
                {
                    // 仅当序号未超出接收窗口右边界 [_rcvNxt + _rcvWnd) 时才接收并回发 ACK（否则由对端重传流控）
                    if (TimeDiff(_rcvNxt + _rcvWnd, sn) > 0)
                    {
                        EnqueueAck(sn, ts);
                        if (TimeDiff(sn, _rcvNxt) >= 0)
                        {
                            AcceptIncomingPushSegment(sn, ts, frg, payloadSlice);
                        }
                    }
                    break;
                }

                case CmdWindowProbe:
                    _probeFlags |= ProbeTellFlag;
                    break;

                case CmdWindowTell:
                    // _rmtWnd 已在上方统一刷新
                    break;
            }
        }

        if (hasAck)
        {
            IncrementFastAckBefore(maxAckSn, latestAckTs);
        }

        // 若发送左边界 _sndUna 向前推进且启用了拥塞控制，按慢启动 / 拥塞避免递增 cwnd
        if (TimeDiff(_sndUna, prevUna) > 0 && !_noCongestionControl)
        {
            if (_cwnd < _rmtWnd)
            {
                var mss = (uint)_mss;
                if (_cwnd < _ssthresh)
                {
                    _cwnd++;
                    _incr += mss;
                }
                else
                {
                    if (_incr < mss) _incr = mss;
                    _incr += (mss * mss) / _incr + (mss / 16u);
                    if ((_cwnd + 1u) * mss <= _incr)
                    {
                        _cwnd = (_incr + mss - 1u) / mss;
                    }
                }

                if (_cwnd > _rmtWnd)
                {
                    _cwnd = _rmtWnd;
                    _incr = _rmtWnd * mss;
                }
            }
        }

        return 0;
    }

    /// <summary>
    /// 按指定毫秒时间戳驱动 KCP 定时周期（内部判断到达下次刷新点时自动执行 <see cref="Flush(uint)"/>）。
    /// </summary>
    public void Update(uint currentMs)
    {
        if (_disposed)
        {
            return;
        }

        _currentMs = currentMs;
        if (!_hasUpdated)
        {
            _hasUpdated = true;
            _nextFlushMs = currentMs;
        }

        var slap = TimeDiff(currentMs, _nextFlushMs);
        if (slap >= 10_000 || slap < -10_000)
        {
            _nextFlushMs = currentMs;
            slap = 0;
        }

        if (slap >= 0)
        {
            _nextFlushMs += _intervalMs;
            if (TimeDiff(currentMs, _nextFlushMs) >= 0)
            {
                _nextFlushMs = currentMs + _intervalMs;
            }
            Flush(currentMs);
        }
    }

    /// <summary>
    /// 使用最近一次 <see cref="Update"/> 记录的当前时间戳立即刷出待发控制帧与数据段。
    /// </summary>
    public void Flush() => Flush(_currentMs);

    /// <summary>
    /// 立即将当前待发的 <c>ACK</c>、窗口探测/通告帧、新入窗数据段及到期/快速重传分段合并打包并通过 <see cref="KcpDatagramOutput"/> 刷出。
    /// </summary>
    public void Flush(uint currentMs)
    {
        if (_disposed)
        {
            return;
        }

        _currentMs = currentMs;
        if (!_hasUpdated)
        {
            _hasUpdated = true;
            _nextFlushMs = currentMs + _intervalMs;
        }

        byte[]? rentedScratch = null;
        var scratch = _mtu <= 2048
            ? stackalloc byte[2048].Slice(0, _mtu)
            : (rentedScratch = ArrayPool<byte>.Shared.Rent(_mtu)).AsSpan(0, _mtu);

        try
        {
            var writePos = 0;
            var advertisedWnd = ComputeAdvertisedReceiveWindow();

            // 1. 刷出所有待回发的确认帧 (CmdAck)
            for (var i = 0; i < _ackCount; i++)
            {
                if (writePos + HeaderSize > _mtu)
                {
                    _output(scratch[..writePos]);
                    writePos = 0;
                }

                var ack = _ackList[i];
                WriteHeader(scratch.Slice(writePos, HeaderSize), CmdAck, 0, advertisedWnd, ack.Ts, ack.Sn, _rcvNxt, 0);
                writePos += HeaderSize;
            }
            _ackCount = 0;

            // 2. 远端零窗口指数退避探测调度
            if (_rmtWnd == 0)
            {
                if (_probeWaitMs == 0)
                {
                    _probeWaitMs = ProbeInitMs;
                    _nextProbeTs = currentMs + _probeWaitMs;
                }
                else if (TimeDiff(currentMs, _nextProbeTs) >= 0)
                {
                    if (_probeWaitMs < ProbeInitMs) _probeWaitMs = ProbeInitMs;
                    _probeWaitMs += _probeWaitMs / 2;
                    if (_probeWaitMs > ProbeMaxMs) _probeWaitMs = ProbeMaxMs;
                    _nextProbeTs = currentMs + _probeWaitMs;
                    _probeFlags |= ProbeAskFlag;
                }
            }
            else
            {
                _nextProbeTs = 0;
                _probeWaitMs = 0;
            }

            // 3. 刷出窗口探测请求 (WASK) 与本地窗口通告 (WINS)
            if ((_probeFlags & ProbeAskFlag) != 0)
            {
                if (writePos + HeaderSize > _mtu)
                {
                    _output(scratch[..writePos]);
                    writePos = 0;
                }
                WriteHeader(scratch.Slice(writePos, HeaderSize), CmdWindowProbe, 0, advertisedWnd, currentMs, 0, _rcvNxt, 0);
                writePos += HeaderSize;
            }

            if ((_probeFlags & ProbeTellFlag) != 0)
            {
                if (writePos + HeaderSize > _mtu)
                {
                    _output(scratch[..writePos]);
                    writePos = 0;
                }
                WriteHeader(scratch.Slice(writePos, HeaderSize), CmdWindowTell, 0, advertisedWnd, currentMs, 0, _rcvNxt, 0);
                writePos += HeaderSize;
            }
            _probeFlags = 0;

            // 4. 计算有效发送窗口上限并将 _txQueue 中的待发分段迁入 _txSlots 在途滑动窗口
            var effectiveWindow = Math.Min(_sndWnd, _rmtWnd);
            if (!_noCongestionControl && _cwnd < effectiveWindow)
            {
                effectiveWindow = _cwnd;
            }

            while (_txQueue.Count > 0 && TimeDiff(_sndNxt, _sndUna + effectiveWindow) < 0)
            {
                var queued = _txQueue.Dequeue();
                var sn = _sndNxt++;
                queued.Occupied = true;
                queued.Sn = sn;
                queued.Ts = currentMs;
                queued.Rto = _rxRto;
                queued.ResendTs = currentMs;
                queued.FastAck = 0;
                queued.TransmitCount = 0;

                _txSlots[(int)(sn & (uint)_txMask)] = queued;
                _inFlightCount++;
            }

            // 5. 遍历在途窗口 [_sndUna .. _sndNxt)，发送首次入窗段、超时重传段与快速重传段
            var hadFastRetransmit = false;
            var hadTimeoutLoss = false;
            var resendThreshold = _fastResendTrigger > 0 ? _fastResendTrigger : uint.MaxValue;
            var initialRtoDelay = !_noDelay ? (_rxRto >> 3) : 0u;

            for (var s = _sndUna; TimeDiff(_sndNxt, s) > 0; s++)
            {
                ref var slot = ref _txSlots[(int)(s & (uint)_txMask)];
                if (!slot.Occupied)
                {
                    continue;
                }

                var shouldSend = false;
                if (slot.TransmitCount == 0)
                {
                    // 首次发送
                    shouldSend = true;
                    slot.TransmitCount = 1;
                    slot.Rto = _rxRto;
                    slot.ResendTs = currentMs + slot.Rto + initialRtoDelay;
                }
                else if (TimeDiff(currentMs, slot.ResendTs) >= 0)
                {
                    // RTO 超时重传
                    shouldSend = true;
                    slot.TransmitCount++;
                    hadTimeoutLoss = true;

                    if (!_noDelay)
                    {
                        slot.Rto += Math.Max(slot.Rto, _rxRto);
                    }
                    else
                    {
                        var step = _noDelayLevel < 2 ? (int)slot.Rto : (int)_rxRto;
                        slot.Rto += (uint)(step / 2);
                    }

                    if (slot.Rto > _rxMaxRto) slot.Rto = _rxMaxRto;
                    slot.ResendTs = currentMs + slot.Rto;
                }
                else if (slot.FastAck >= resendThreshold &&
                         (_fastResendLimit == 0 || slot.TransmitCount <= _fastResendLimit))
                {
                    // 跨越 ACK 触发快速重传（无需等待 RTO 到期）
                    shouldSend = true;
                    slot.TransmitCount++;
                    slot.FastAck = 0;
                    slot.ResendTs = currentMs + slot.Rto;
                    hadFastRetransmit = true;
                }

                if (!shouldSend)
                {
                    continue;
                }

                slot.Ts = currentMs;
                var frameWireBytes = HeaderSize + slot.Length;
                if (writePos + frameWireBytes > _mtu && writePos > 0)
                {
                    _output(scratch[..writePos]);
                    writePos = 0;
                }

                WriteHeader(
                    scratch.Slice(writePos, HeaderSize),
                    CmdPush,
                    slot.Frg,
                    advertisedWnd,
                    slot.Ts,
                    slot.Sn,
                    _rcvNxt,
                    slot.Length);
                writePos += HeaderSize;

                if (slot.Length > 0 && slot.PooledPayload is not null)
                {
                    slot.PooledPayload.AsSpan(0, slot.Length).CopyTo(scratch.Slice(writePos, slot.Length));
                    writePos += slot.Length;
                }

                if (slot.TransmitCount >= _deadLinkThreshold)
                {
                    _isDeadLink = true;
                }
            }

            if (writePos > 0)
            {
                _output(scratch[..writePos]);
            }

            // 6. 拥塞控制窗口调整（快速恢复 vs 超时慢启动重置）
            if (!_noCongestionControl)
            {
                if (hadFastRetransmit)
                {
                    var inflight = _sndNxt - _sndUna;
                    _ssthresh = Math.Max(2u, inflight / 2u);
                    _cwnd = _ssthresh + resendThreshold;
                    _incr = _cwnd * (uint)_mss;
                }

                if (hadTimeoutLoss)
                {
                    _ssthresh = Math.Max(2u, _cwnd / 2u);
                    _cwnd = 1;
                    _incr = (uint)_mss;
                }

                if (_cwnd < 1)
                {
                    _cwnd = 1;
                    _incr = (uint)_mss;
                }
            }
        }
        finally
        {
            if (rentedScratch is not null)
            {
                ArrayPool<byte>.Shared.Return(rentedScratch);
            }
        }
    }

    /// <summary>
    /// 计算下次需要调用 <see cref="Update"/> 的最早目标毫秒时间戳（供集中式分片调度器跳过空闲连接）。
    /// </summary>
    public uint CheckNextWakeup(uint currentMs)
    {
        if (!_hasUpdated)
        {
            return currentMs;
        }

        var nextFlush = _nextFlushMs;
        if (TimeDiff(currentMs, nextFlush) >= 10_000 || TimeDiff(currentMs, nextFlush) < -10_000)
        {
            nextFlush = currentMs;
        }

        if (TimeDiff(currentMs, nextFlush) >= 0 || _ackCount > 0 || _probeFlags != 0)
        {
            return currentMs;
        }

        var minDelta = TimeDiff(nextFlush, currentMs);
        if (minDelta > (int)_intervalMs)
        {
            minDelta = (int)_intervalMs;
        }

        for (var s = _sndUna; TimeDiff(_sndNxt, s) > 0; s++)
        {
            ref var slot = ref _txSlots[(int)(s & (uint)_txMask)];
            if (!slot.Occupied) continue;

            var resendDelta = TimeDiff(slot.ResendTs, currentMs);
            if (resendDelta <= 0)
            {
                return currentMs;
            }
            if (resendDelta < minDelta)
            {
                minDelta = resendDelta;
            }
        }

        return currentMs + (uint)minDelta;
    }

    /// <summary>
    /// 立即释放发送/接收队列与滑动窗口中持有的全部 <see cref="ArrayPool{T}.Shared"/> 载荷块。
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;

        _txQueue.ReleaseAllPayloads();
        _rxQueue.ReleaseAllPayloads();

        for (var i = 0; i < _txSlots.Length; i++)
        {
            if (_txSlots[i].Occupied)
            {
                _txSlots[i].ReleasePayload();
            }
        }

        for (var i = 0; i < _rxSlots.Length; i++)
        {
            if (_rxSlots[i].Occupied)
            {
                _rxSlots[i].ReleasePayload();
            }
        }

        _inFlightCount = 0;
        _ackCount = 0;
        _pendingSendBytes = 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int TimeDiff(uint later, uint earlier) => unchecked((int)(later - earlier));

    private static int ComputeSlotCapacity(uint windowSize) =>
        (int)BitOperations.RoundUpToPowerOf2(Math.Max(64u, windowSize * 2u));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ushort ComputeAdvertisedReceiveWindow()
    {
        var free = (int)_rcvWnd - _rxQueue.Count;
        return free <= 0 ? (ushort)0 : (ushort)Math.Min(free, ushort.MaxValue);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void WriteHeader(
        Span<byte> dst,
        byte cmd,
        byte frg,
        ushort wnd,
        uint ts,
        uint sn,
        uint una,
        uint len)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(dst[0..4], _conv);
        dst[4] = cmd;
        dst[5] = frg;
        BinaryPrimitives.WriteUInt16LittleEndian(dst[6..8], wnd);
        BinaryPrimitives.WriteUInt32LittleEndian(dst[8..12], ts);
        BinaryPrimitives.WriteUInt32LittleEndian(dst[12..16], sn);
        BinaryPrimitives.WriteUInt32LittleEndian(dst[16..20], una);
        BinaryPrimitives.WriteUInt32LittleEndian(dst[20..24], len);
    }

    private void EnqueueAck(uint sn, uint ts)
    {
        if (_ackCount == _ackList.Length)
        {
            Array.Resize(ref _ackList, _ackList.Length * 2);
        }
        _ackList[_ackCount++] = new AckRecord(sn, ts);
    }

    private void ProcessIncomingUna(uint una)
    {
        while (TimeDiff(_sndNxt, _sndUna) > 0 && TimeDiff(una, _sndUna) > 0)
        {
            ref var slot = ref _txSlots[(int)(_sndUna & (uint)_txMask)];
            if (slot.Occupied)
            {
                _pendingSendBytes -= slot.Length;
                slot.ReleasePayload();
                _inFlightCount--;
            }
            _sndUna++;
        }

        AdvanceSendUnaPastAckedHoles();
    }

    private void ProcessSelectiveAck(uint sn)
    {
        if (TimeDiff(sn, _sndUna) < 0 || TimeDiff(sn, _sndNxt) >= 0)
        {
            return;
        }

        ref var slot = ref _txSlots[(int)(sn & (uint)_txMask)];
        if (slot.Occupied)
        {
            _pendingSendBytes -= slot.Length;
            slot.ReleasePayload();
            _inFlightCount--;
            if (sn == _sndUna)
            {
                AdvanceSendUnaPastAckedHoles();
            }
        }
    }

    private void AdvanceSendUnaPastAckedHoles()
    {
        while (TimeDiff(_sndNxt, _sndUna) > 0 && !_txSlots[(int)(_sndUna & (uint)_txMask)].Occupied)
        {
            _sndUna++;
        }
    }

    private void IncrementFastAckBefore(uint maxAckSn, uint latestAckTs)
    {
        if (TimeDiff(maxAckSn, _sndUna) < 0 || TimeDiff(maxAckSn, _sndNxt) >= 0)
        {
            return;
        }

        for (var s = _sndUna; TimeDiff(maxAckSn, s) > 0 && TimeDiff(_sndNxt, s) > 0; s++)
        {
            ref var slot = ref _txSlots[(int)(s & (uint)_txMask)];
            if (!slot.Occupied) continue;
            if (TimeDiff(latestAckTs, slot.Ts) >= 0)
            {
                slot.FastAck++;
            }
        }
    }

    private void AcceptIncomingPushSegment(uint sn, uint ts, byte frg, ReadOnlySpan<byte> payload)
    {
        var idx = (int)(sn & (uint)_rxMask);
        if (_rxSlots[idx].Occupied)
        {
            // O(1) 重复数据包去重：该序号已在乱序接收槽位中，直接忽略
            return;
        }

        byte[]? pooled = null;
        if (!payload.IsEmpty)
        {
            pooled = ArrayPool<byte>.Shared.Rent(Math.Max(_mss, payload.Length));
            payload.CopyTo(pooled.AsSpan(0, payload.Length));
        }

        _rxSlots[idx] = new PacketSlot
        {
            Occupied = true,
            Sn = sn,
            Ts = ts,
            Frg = frg,
            Length = (ushort)payload.Length,
            ReadOffset = 0,
            PooledPayload = pooled,
        };

        PromoteContiguousRxSlotsToQueue();
    }

    private void PromoteContiguousRxSlotsToQueue()
    {
        while ((uint)_rxQueue.Count < _rcvWnd)
        {
            var idx = (int)(_rcvNxt & (uint)_rxMask);
            ref var slot = ref _rxSlots[idx];
            if (!slot.Occupied || slot.Sn != _rcvNxt)
            {
                break;
            }

            var ready = slot;
            slot = default;
            _rxQueue.Enqueue(in ready);
            _rcvNxt++;
        }
    }

    private void UpdateRttSample(int rttMs)
    {
        if (rttMs < 0) return;

        if (_srtt == 0)
        {
            _srtt = rttMs;
            _rttVar = rttMs / 2;
        }
        else
        {
            var delta = Math.Abs(rttMs - _srtt);
            _rttVar = (3 * _rttVar + delta) / 4;
            _srtt = Math.Max(1, (7 * _srtt + rttMs) / 8);
        }

        var rto = (uint)_srtt + Math.Max(_intervalMs, (uint)(4 * _rttVar));
        _rxRto = Math.Clamp(rto, _rxMinRto, _rxMaxRto);
    }
}
