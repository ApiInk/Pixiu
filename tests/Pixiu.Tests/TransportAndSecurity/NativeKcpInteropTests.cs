using System.Diagnostics;
using System.Runtime.InteropServices;
using Pixiu.Transport.Kcp;
using Xunit;

namespace Pixiu.Tests.TransportAndSecurity;

/// <summary>
/// 真实跨实现 KCP 线格式与状态机互操作验证：
/// 在测试期现场使用本机 C 编译器（Windows MSVC cl.exe / Linux clang·cc）编译官方原版 MIT 开源
/// <c>skywind3000/kcp</c> v1.7 (<c>ikcp.c</c>)，通过 P/Invoke 与 Pixiu 纯 C# 自研零 GC
/// <see cref="PixiuKcpEngine"/> 进行双向真实丢包/乱序/分片/流模式/零窗口流控对抗通信。
/// </summary>
public sealed class NativeKcpInteropTests
{
    [Fact]
    public void PixiuKcpEngine_CrossImplInterop_WithOfficialCIkcp_MessageMode_25PctLossReorderDup_And24KbJumbo()
    {
        const uint conv = 0x50495855u;
        var rng = new Random(20261209);
        var inFlightCsToC = new List<(uint DeliverAtMs, byte[] Packet)>();
        var inFlightCToCs = new List<(uint DeliverAtMs, byte[] Packet)>();
        uint simClockMs = 1_000;
        var csWireDatagrams = 0;
        var cWireDatagrams = 0;

        void Enqueue(List<(uint DeliverAtMs, byte[] Packet)> link, ReadOnlySpan<byte> dgram, ref int counter)
        {
            counter++;
            if (rng.NextDouble() < 0.25)
            {
                return;
            }

            var copy = dgram.ToArray();
            var jitter = (uint)rng.Next(2, 36);
            link.Add((simClockMs + jitter, copy));

            if (rng.NextDouble() < 0.20)
            {
                link.Add((simClockMs + jitter + (uint)rng.Next(1, 20), (byte[])copy.Clone()));
            }
        }

        using var csPeer = new PixiuKcpEngine(conv, span => Enqueue(inFlightCsToC, span, ref csWireDatagrams));
        using var cPeer = new NativeIkcpPeer(conv, data => Enqueue(inFlightCToCs, data, ref cWireDatagrams));

        csPeer.SetMtu(1400);
        csPeer.SetWindowSize(128, 128);
        csPeer.ConfigureNoDelay(noDelay: true, noDelayLevel: 2, intervalMs: 10, fastResend: 2, noCongestionControl: false, streamMode: false);
        csPeer.ConfigureRto(minRtoMs: 30);

        cPeer.SetMtu(1400);
        cPeer.SetWindowSize(128, 128);
        cPeer.SetNoDelay(nodelay: 1, interval: 10, resend: 2, nc: 0);
        cPeer.SetStreamMode(false);
        cPeer.SetMinRto(30);

        var expectedAtC = new List<byte[]>();
        var expectedAtCs = new List<byte[]>();

        // 双方互发 24KB（18 分片）超大消息，验证多片重组与 frg 倒计数完全一致
        var jumboCsToC = new byte[24 * 1024];
        var jumboCToCs = new byte[24 * 1024];
        rng.NextBytes(jumboCsToC);
        rng.NextBytes(jumboCToCs);

        Assert.Equal(0, csPeer.Send(jumboCsToC));
        expectedAtC.Add(jumboCsToC);

        Assert.Equal(0, cPeer.Send(jumboCToCs));
        expectedAtCs.Add(jumboCToCs);

        // 双方再互发 40 条 16B..3200B 不等长业务消息
        for (var i = 0; i < 40; i++)
        {
            var msgFromCs = new byte[rng.Next(16, 3200)];
            rng.NextBytes(msgFromCs);
            Assert.Equal(0, csPeer.Send(msgFromCs));
            expectedAtC.Add(msgFromCs);

            var msgFromC = new byte[rng.Next(16, 3200)];
            rng.NextBytes(msgFromC);
            Assert.Equal(0, cPeer.Send(msgFromC));
            expectedAtCs.Add(msgFromC);
        }

        var receivedAtC = new List<byte[]>();
        var receivedAtCs = new List<byte[]>();
        var scratch = new byte[32 * 1024];

        for (var step = 0; step < 4000 && (receivedAtC.Count < expectedAtC.Count || receivedAtCs.Count < expectedAtCs.Count); step++)
        {
            simClockMs += 5;

            DeliverToC(inFlightCsToC, simClockMs, cPeer);
            DeliverToCs(inFlightCToCs, simClockMs, csPeer);

            csPeer.Update(simClockMs);
            cPeer.Update(simClockMs);

            while (cPeer.TryReceive(scratch, out var n))
            {
                receivedAtC.Add(scratch.AsSpan(0, n).ToArray());
            }

            while (csPeer.CanReceive())
            {
                var sz = csPeer.PeekSize();
                var n = csPeer.Receive(scratch.AsSpan(0, sz));
                Assert.Equal(sz, n);
                receivedAtCs.Add(scratch.AsSpan(0, n).ToArray());
            }
        }

        Assert.True(csWireDatagrams > 50, "Expected real wire datagrams from C# PixiuKcpEngine.");
        Assert.True(cWireDatagrams > 50, "Expected real wire datagrams from official C ikcp.");
        Assert.Equal(expectedAtC.Count, receivedAtC.Count);
        Assert.Equal(expectedAtCs.Count, receivedAtCs.Count);

        for (var i = 0; i < expectedAtC.Count; i++)
        {
            Assert.Equal(expectedAtC[i], receivedAtC[i]);
        }

        for (var i = 0; i < expectedAtCs.Count; i++)
        {
            Assert.Equal(expectedAtCs[i], receivedAtCs[i]);
        }
    }

    [Fact]
    public void PixiuKcpEngine_CrossImplInterop_WithOfficialCIkcp_StreamMode_BidirectionalLoss()
    {
        const uint conv = 0x1310_2026u;
        var rng = new Random(13102026);
        var inFlightCsToC = new List<(uint DeliverAtMs, byte[] Packet)>();
        var inFlightCToCs = new List<(uint DeliverAtMs, byte[] Packet)>();
        uint simClockMs = 5_000;

        void Enqueue(List<(uint DeliverAtMs, byte[] Packet)> link, ReadOnlySpan<byte> dgram)
        {
            if (rng.NextDouble() < 0.20)
            {
                return;
            }

            var copy = dgram.ToArray();
            link.Add((simClockMs + (uint)rng.Next(2, 28), copy));
        }

        using var csPeer = new PixiuKcpEngine(conv, span => Enqueue(inFlightCsToC, span));
        using var cPeer = new NativeIkcpPeer(conv, data => Enqueue(inFlightCToCs, data));

        csPeer.SetMtu(1200);
        csPeer.SetWindowSize(64, 64);
        csPeer.ConfigureNoDelay(noDelay: true, noDelayLevel: 2, intervalMs: 10, fastResend: 2, noCongestionControl: true, streamMode: true);
        csPeer.ConfigureRto(minRtoMs: 25);

        cPeer.SetMtu(1200);
        cPeer.SetWindowSize(64, 64);
        cPeer.SetNoDelay(nodelay: 1, interval: 10, resend: 2, nc: 1);
        cPeer.SetStreamMode(true);
        cPeer.SetMinRto(25);

        const int totalBytes = 32 * 1024;
        var streamCsToC = new byte[totalBytes];
        var streamCToCs = new byte[totalBytes];
        rng.NextBytes(streamCsToC);
        rng.NextBytes(streamCToCs);

        var sentCs = 0;
        var sentC = 0;
        using var recvAtC = new MemoryStream(totalBytes);
        using var recvAtCs = new MemoryStream(totalBytes);
        var readBuf = new byte[4096];

        for (var step = 0; step < 5000 && (recvAtC.Length < totalBytes || recvAtCs.Length < totalBytes); step++)
        {
            // 按随机碎块（7B..1800B）持续喂入流模式，触发段合并与跨段切片
            if (sentCs < totalBytes && csPeer.UnacknowledgedPacketCount < 32)
            {
                var chunk = Math.Min(rng.Next(7, 1800), totalBytes - sentCs);
                Assert.Equal(0, csPeer.Send(streamCsToC.AsSpan(sentCs, chunk)));
                sentCs += chunk;
            }

            if (sentC < totalBytes && cPeer.WaitSendCount < 32)
            {
                var chunk = Math.Min(rng.Next(7, 1800), totalBytes - sentC);
                Assert.Equal(0, cPeer.Send(streamCToCs.AsSpan(sentC, chunk)));
                sentC += chunk;
            }

            simClockMs += 5;
            DeliverToC(inFlightCsToC, simClockMs, cPeer);
            DeliverToCs(inFlightCToCs, simClockMs, csPeer);

            csPeer.Update(simClockMs);
            cPeer.Update(simClockMs);

            while (cPeer.TryReceive(readBuf, out var n))
            {
                recvAtC.Write(readBuf, 0, n);
            }

            while (true)
            {
                var n = csPeer.Receive(readBuf);
                if (n <= 0) break;
                recvAtCs.Write(readBuf, 0, n);
            }

            // v1.3.2：未确认发送载荷字节账本在流模式尾段合并、丢包重传与 UNA/选择性 ACK 释放下始终非负且不超过已入队总量
            Assert.InRange(csPeer.PendingSendBytes, 0L, sentCs);
        }

        Assert.Equal(streamCsToC, recvAtC.ToArray());
        Assert.Equal(streamCToCs, recvAtCs.ToArray());

        // 继续驱动直至尾部 ACK 全部回到 C# 端，未确认分段与未确认字节账本必须同时精确归零
        for (var step = 0; step < 2000 && csPeer.UnacknowledgedPacketCount > 0; step++)
        {
            simClockMs += 5;
            DeliverToC(inFlightCsToC, simClockMs, cPeer);
            DeliverToCs(inFlightCToCs, simClockMs, csPeer);
            csPeer.Update(simClockMs);
            cPeer.Update(simClockMs);
            while (cPeer.TryReceive(readBuf, out _))
            {
            }
        }

        Assert.Equal(0, csPeer.UnacknowledgedPacketCount);
        Assert.Equal(0L, csPeer.PendingSendBytes);
    }

    [Fact]
    public void PixiuKcpEngine_CrossImplInterop_WithOfficialCIkcp_ZeroWindow_WaskWins_Recovery()
    {
        // 方向 1：C# PixiuKcpEngine 发送 -> 官方 C ikcp 接收窗口满载 (rmt_wnd=0) -> WASK/WINS 探测恢复
        VerifyZeroWindowDirection(csharpIsSender: true);

        // 方向 2：官方 C ikcp 发送 -> C# PixiuKcpEngine 接收窗口满载 (rmt_wnd=0) -> WASK/WINS 探测恢复
        VerifyZeroWindowDirection(csharpIsSender: false);
    }

    private static void VerifyZeroWindowDirection(bool csharpIsSender)
    {
        const uint conv = 0x7788_9900u;
        var waskCount = 0;
        var winsCount = 0;
        var qCsToC = new Queue<byte[]>();
        var qCToCs = new Queue<byte[]>();

        void InspectAndEnqueue(Queue<byte[]> queue, ReadOnlySpan<byte> dgram)
        {
            // 扫描复合 UDP 报文中的每个 KCP 段头部，统计真实的 WASK(83) 与 WINS(84) 控制段
            var offset = 0;
            while (offset + PixiuKcpEngine.HeaderSize <= dgram.Length)
            {
                var cmd = dgram[offset + 4];
                var segLen = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(dgram.Slice(offset + 20, 4));
                if (cmd == PixiuKcpEngine.CmdWindowProbe) waskCount++;
                else if (cmd == PixiuKcpEngine.CmdWindowTell) winsCount++;
                offset += PixiuKcpEngine.HeaderSize + (int)segLen;
            }

            queue.Enqueue(dgram.ToArray());
        }

        using var csPeer = new PixiuKcpEngine(conv, span => InspectAndEnqueue(qCsToC, span));
        using var cPeer = new NativeIkcpPeer(conv, data => InspectAndEnqueue(qCToCs, data));

        csPeer.SetMtu(512);
        csPeer.SetWindowSize(64, 128);
        csPeer.ConfigureNoDelay(noDelay: true, noDelayLevel: 2, intervalMs: 10, fastResend: 2, noCongestionControl: true, streamMode: false);

        cPeer.SetMtu(512);
        cPeer.SetWindowSize(64, 128);
        cPeer.SetNoDelay(nodelay: 1, interval: 10, resend: 2, nc: 1);
        cPeer.SetStreamMode(false);

        const int totalMessages = 148;
        var expected = new List<byte[]>(totalMessages);
        for (var i = 0; i < totalMessages; i++)
        {
            var payload = new byte[128];
            Array.Fill(payload, (byte)(i + 1));
            expected.Add(payload);
            if (csharpIsSender) Assert.Equal(0, csPeer.Send(payload));
            else Assert.Equal(0, cPeer.Send(payload));
        }

        uint clock = 10_000;

        // 阶段 1（暂停接收端消费 15 秒模拟时钟）：填满 128 槽接收窗口迫使对端 rmt_wnd 降为 0 并触发 WASK/WINS 探测
        for (var i = 0; i < 150; i++)
        {
            clock += 100;
            while (qCsToC.Count > 0) cPeer.Input(qCsToC.Dequeue());
            while (qCToCs.Count > 0) csPeer.Input(qCToCs.Dequeue());
            csPeer.Update(clock);
            cPeer.Update(clock);
        }

        Assert.True(waskCount >= 1, $"Expected >= 1 WASK(83) probe during zero-window stall (csharpIsSender={csharpIsSender}), got {waskCount}.");
        Assert.True(winsCount >= 1, $"Expected >= 1 WINS(84) reply during zero-window stall (csharpIsSender={csharpIsSender}), got {winsCount}.");

        // 阶段 2（恢复接收端消费）：WINS 恢复通知打开窗口后，剩余 16 条阻塞消息全部无损送达
        var received = new List<byte[]>(totalMessages);
        var scratch = new byte[1024];

        for (var i = 0; i < 600 && received.Count < totalMessages; i++)
        {
            clock += 20;
            while (qCsToC.Count > 0) cPeer.Input(qCsToC.Dequeue());
            while (qCToCs.Count > 0) csPeer.Input(qCToCs.Dequeue());
            csPeer.Update(clock);
            cPeer.Update(clock);

            if (csharpIsSender)
            {
                while (cPeer.TryReceive(scratch, out var n))
                {
                    received.Add(scratch.AsSpan(0, n).ToArray());
                }
            }
            else
            {
                while (csPeer.CanReceive())
                {
                    var sz = csPeer.PeekSize();
                    var n = csPeer.Receive(scratch.AsSpan(0, sz));
                    Assert.Equal(sz, n);
                    received.Add(scratch.AsSpan(0, n).ToArray());
                }
            }
        }

        Assert.Equal(expected.Count, received.Count);
        for (var i = 0; i < expected.Count; i++)
        {
            Assert.Equal(expected[i], received[i]);
        }
    }

    private static void DeliverToC(List<(uint DeliverAtMs, byte[] Packet)> link, uint nowMs, NativeIkcpPeer receiver)
    {
        for (var i = link.Count - 1; i >= 0; i--)
        {
            if ((int)(nowMs - link[i].DeliverAtMs) >= 0)
            {
                var pkt = link[i].Packet;
                link.RemoveAt(i);
                receiver.Input(pkt);
            }
        }
    }

    private static void DeliverToCs(List<(uint DeliverAtMs, byte[] Packet)> link, uint nowMs, PixiuKcpEngine receiver)
    {
        for (var i = link.Count - 1; i >= 0; i--)
        {
            if ((int)(nowMs - link[i].DeliverAtMs) >= 0)
            {
                var pkt = link[i].Packet;
                link.RemoveAt(i);
                receiver.Input(pkt);
            }
        }
    }

    /// <summary>
    /// 封装官方原版 C <c>ikcp.c</c> 实例的测试期 P/Invoke 代理（无 unsafe 代码，安全固定回调委托）。
    /// </summary>
    private sealed class NativeIkcpPeer : IDisposable
    {
        private readonly NativeIkcpLibrary _lib;
        private readonly Action<byte[]> _output;
        private readonly NativeIkcpLibrary.OutputCallback _nativeCallback;
        private IntPtr _handle;

        public NativeIkcpPeer(uint conv, Action<byte[]> output)
        {
            _lib = NativeIkcpLibrary.Instance;
            _output = output;
            _nativeCallback = OnNativeOutput;
            _handle = _lib.Create(conv, IntPtr.Zero, _nativeCallback);
            if (_handle == IntPtr.Zero)
            {
                throw new InvalidOperationException("pixiu_ikcp_create returned null.");
            }
        }

        private int OnNativeOutput(IntPtr buf, int len, IntPtr user)
        {
            if (buf == IntPtr.Zero || len <= 0)
            {
                return 0;
            }

            var managed = new byte[len];
            Marshal.Copy(buf, managed, 0, len);
            _output(managed);
            return 0;
        }

        public void SetNoDelay(int nodelay, int interval, int resend, int nc) =>
            Assert.Equal(0, _lib.NoDelay(_handle, nodelay, interval, resend, nc));

        public void SetStreamMode(bool stream) =>
            _lib.SetStream(_handle, stream ? 1 : 0);

        public void SetWindowSize(int sndwnd, int rcvwnd) =>
            Assert.Equal(0, _lib.WndSize(_handle, sndwnd, rcvwnd));

        public void SetMtu(int mtu) =>
            Assert.Equal(0, _lib.SetMtu(_handle, mtu));

        public void SetMinRto(int minrto) =>
            _lib.SetMinRto(_handle, minrto);

        public int WaitSendCount => _lib.WaitSnd(_handle);

        public int Send(ReadOnlySpan<byte> data)
        {
            var copy = data.ToArray();
            var pin = GCHandle.Alloc(copy, GCHandleType.Pinned);
            try
            {
                return _lib.Send(_handle, pin.AddrOfPinnedObject(), copy.Length);
            }
            finally
            {
                pin.Free();
            }
        }

        public int Input(byte[] datagram)
        {
            var pin = GCHandle.Alloc(datagram, GCHandleType.Pinned);
            try
            {
                return _lib.Input(_handle, pin.AddrOfPinnedObject(), datagram.Length);
            }
            finally
            {
                pin.Free();
            }
        }

        public void Update(uint currentMs) => _lib.Update(_handle, currentMs);

        public bool TryReceive(byte[] buffer, out int receivedBytes)
        {
            var pin = GCHandle.Alloc(buffer, GCHandleType.Pinned);
            try
            {
                var n = _lib.Recv(_handle, pin.AddrOfPinnedObject(), buffer.Length);
                if (n > 0)
                {
                    receivedBytes = n;
                    return true;
                }

                receivedBytes = 0;
                return false;
            }
            finally
            {
                pin.Free();
            }
        }

        public void Dispose()
        {
            var h = Interlocked.Exchange(ref _handle, IntPtr.Zero);
            if (h != IntPtr.Zero)
            {
                _lib.Release(h);
            }
        }
    }

    private sealed class NativeIkcpLibrary
    {
        private static readonly Lazy<NativeIkcpLibrary> s_instance = new(CompileAndLoad, LazyThreadSafetyMode.ExecutionAndPublication);
        public static NativeIkcpLibrary Instance => s_instance.Value;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int OutputCallback(IntPtr buf, int len, IntPtr user);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate IntPtr CreateDelegate(uint conv, IntPtr user, OutputCallback cb);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void ReleaseDelegate(IntPtr handle);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int NoDelayDelegate(IntPtr handle, int nodelay, int interval, int resend, int nc);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void SetStreamDelegate(IntPtr handle, int stream);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int WndSizeDelegate(IntPtr handle, int sndwnd, int rcvwnd);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int SetMtuDelegate(IntPtr handle, int mtu);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void SetMinRtoDelegate(IntPtr handle, int minrto);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int SendDelegate(IntPtr handle, IntPtr buf, int len);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int RecvDelegate(IntPtr handle, IntPtr buf, int len);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int InputDelegate(IntPtr handle, IntPtr data, int size);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void UpdateDelegate(IntPtr handle, uint current);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int WaitSndDelegate(IntPtr handle);

        public CreateDelegate Create { get; }
        public ReleaseDelegate Release { get; }
        public NoDelayDelegate NoDelay { get; }
        public SetStreamDelegate SetStream { get; }
        public WndSizeDelegate WndSize { get; }
        public SetMtuDelegate SetMtu { get; }
        public SetMinRtoDelegate SetMinRto { get; }
        public SendDelegate Send { get; }
        public RecvDelegate Recv { get; }
        public InputDelegate Input { get; }
        public UpdateDelegate Update { get; }
        public WaitSndDelegate WaitSnd { get; }

        private NativeIkcpLibrary(IntPtr libHandle)
        {
            Create = GetExport<CreateDelegate>(libHandle, "pixiu_ikcp_create");
            Release = GetExport<ReleaseDelegate>(libHandle, "pixiu_ikcp_release");
            NoDelay = GetExport<NoDelayDelegate>(libHandle, "pixiu_ikcp_nodelay");
            SetStream = GetExport<SetStreamDelegate>(libHandle, "pixiu_ikcp_set_stream");
            WndSize = GetExport<WndSizeDelegate>(libHandle, "pixiu_ikcp_wndsize");
            SetMtu = GetExport<SetMtuDelegate>(libHandle, "pixiu_ikcp_setmtu");
            SetMinRto = GetExport<SetMinRtoDelegate>(libHandle, "pixiu_ikcp_set_minrto");
            Send = GetExport<SendDelegate>(libHandle, "pixiu_ikcp_send");
            Recv = GetExport<RecvDelegate>(libHandle, "pixiu_ikcp_recv");
            Input = GetExport<InputDelegate>(libHandle, "pixiu_ikcp_input");
            Update = GetExport<UpdateDelegate>(libHandle, "pixiu_ikcp_update");
            WaitSnd = GetExport<WaitSndDelegate>(libHandle, "pixiu_ikcp_waitsnd");
        }

        private static T GetExport<T>(IntPtr libHandle, string name) where T : Delegate =>
            Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(libHandle, name));

        private static NativeIkcpLibrary CompileAndLoad()
        {
            var refDir = Path.Combine(AppContext.BaseDirectory, "TransportAndSecurity", "NativeKcpRef");
            var ikcpC = Path.Combine(refDir, "ikcp.c");
            var bridgeC = Path.Combine(refDir, "ikcp_bridge.c");
            if (!File.Exists(ikcpC) || !File.Exists(bridgeC))
            {
                throw new FileNotFoundException($"Missing official C reference files in {refDir}");
            }

            var buildDir = Path.Combine(Path.GetTempPath(), $"pixiu-ikcp-ref-{Environment.ProcessId}-{Guid.NewGuid():N}");
            Directory.CreateDirectory(buildDir);

            // 复制至纯 ASCII 临时目录，彻底规避部分原生编译器/链接器对中文路径的编码兼容问题
            File.Copy(Path.Combine(refDir, "ikcp.h"), Path.Combine(buildDir, "ikcp.h"), overwrite: true);
            File.Copy(ikcpC, Path.Combine(buildDir, "ikcp.c"), overwrite: true);
            File.Copy(bridgeC, Path.Combine(buildDir, "ikcp_bridge.c"), overwrite: true);

            string outputLib;
            if (OperatingSystem.IsWindows())
            {
                outputLib = Path.Combine(buildDir, "ikcp_ref.dll");
                CompileOnWindows(buildDir, outputLib);
            }
            else if (OperatingSystem.IsMacOS())
            {
                outputLib = Path.Combine(buildDir, "libikcp_ref.dylib");
                CompileWithPosixCc(buildDir, outputLib, isMac: true);
            }
            else
            {
                outputLib = Path.Combine(buildDir, "libikcp_ref.so");
                CompileWithPosixCc(buildDir, outputLib, isMac: false);
            }

            var handle = NativeLibrary.Load(outputLib);
            return new NativeIkcpLibrary(handle);
        }

        private static void CompileOnWindows(string buildDir, string outputDll)
        {
            var vswhere = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                "Microsoft Visual Studio", "Installer", "vswhere.exe");

            if (File.Exists(vswhere))
            {
                var (code, stdout, _) = RunProcess(
                    vswhere,
                    "-latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath",
                    buildDir);
                var vsRoot = code == 0 ? stdout.Trim() : string.Empty;
                var vcvars = string.IsNullOrEmpty(vsRoot)
                    ? string.Empty
                    : Path.Combine(vsRoot, "VC", "Auxiliary", "Build", "vcvars64.bat");

                if (File.Exists(vcvars))
                {
                    var bat = Path.Combine(buildDir, "build_ikcp.bat");
                    File.WriteAllText(
                        bat,
                        $"@echo off\r\ncall \"{vcvars}\" >nul\r\nif errorlevel 1 exit /b 1\r\ncl /nologo /LD /O2 /I\"{buildDir}\" \"{Path.Combine(buildDir, "ikcp.c")}\" \"{Path.Combine(buildDir, "ikcp_bridge.c")}\" /Fe:\"{outputDll}\"\r\n");

                    var (clCode, clOut, clErr) = RunProcess("cmd.exe", $"/c \"{bat}\"", buildDir);
                    if (clCode == 0 && File.Exists(outputDll))
                    {
                        return;
                    }

                    throw new InvalidOperationException($"MSVC failed to compile ikcp_ref.dll (exit={clCode}): {clOut}\n{clErr}");
                }
            }

            // 回退尝试 clang / gcc
            foreach (var cc in new[] { "clang", "gcc" })
            {
                var (code, _, _) = RunProcess(
                    cc,
                    $"-shared -O2 -I\"{buildDir}\" \"{Path.Combine(buildDir, "ikcp.c")}\" \"{Path.Combine(buildDir, "ikcp_bridge.c")}\" -o \"{outputDll}\"",
                    buildDir);
                if (code == 0 && File.Exists(outputDll))
                {
                    return;
                }
            }

            throw new InvalidOperationException("No C compiler (MSVC cl.exe, clang, or gcc) available to compile official skywind3000/ikcp.c.");
        }

        private static void CompileWithPosixCc(string buildDir, string outputLib, bool isMac)
        {
            var sharedFlag = isMac ? "-dynamiclib" : "-shared";
            var errors = new List<string>();
            foreach (var cc in new[] { "clang", "cc", "gcc" })
            {
                var (code, stdout, stderr) = RunProcess(
                    cc,
                    $"{sharedFlag} -fPIC -O2 -I\"{buildDir}\" \"{Path.Combine(buildDir, "ikcp.c")}\" \"{Path.Combine(buildDir, "ikcp_bridge.c")}\" -o \"{outputLib}\"",
                    buildDir);
                if (code == 0 && File.Exists(outputLib))
                {
                    return;
                }

                errors.Add($"{cc}: exit={code} {stdout} {stderr}");
            }

            throw new InvalidOperationException($"Failed to compile official skywind3000/ikcp.c:\n{string.Join('\n', errors)}");
        }

        private static (int ExitCode, string StdOut, string StdErr) RunProcess(string fileName, string arguments, string workingDir)
        {
            try
            {
                using var proc = new Process
                {
                    StartInfo = new ProcessStartInfo
                    {
                        FileName = fileName,
                        Arguments = arguments,
                        WorkingDirectory = workingDir,
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        CreateNoWindow = true,
                    },
                };
                proc.Start();
                var stdout = proc.StandardOutput.ReadToEnd();
                var stderr = proc.StandardError.ReadToEnd();
                proc.WaitForExit(60_000);
                return (proc.ExitCode, stdout, stderr);
            }
            catch (Exception ex)
            {
                return (-1, string.Empty, ex.Message);
            }
        }
    }
}
