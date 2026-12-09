using System.IO.Compression;

namespace Pixiu.Protocol;

/// <summary>
/// 可插拔的零反射数据包载荷压缩器契约（100% NativeAOT，支持内置 Brotli/Deflate 或业务接入 LZ4/Zstd）。
/// </summary>
/// <remarks>
/// 配合 <see cref="ProtocolOptions.Compressor"/> 与 <see cref="ProtocolOptions.CompressionThresholdBytes"/> 使用时，
/// 仅当单帧明文负载大于阈值且压缩后体积严格缩小时才自动启用压缩（帧头长度字最高位 <c>0x8000_0000</c> 置 1），
/// 高频小包（如移动/攻击）自动跳过压缩，兼顾 CPU 与 30M 级公网出口带宽。
/// </remarks>
public interface IPacketCompressor
{
    /// <summary>算法标识编号（0=无，1=Deflate，2=Brotli，100+ 保留给业务自定义算法如 LZ4）。</summary>
    byte AlgorithmId { get; }

    /// <summary>
    /// 尝试将输入明文切片压缩写入目标切片；若目标空间不足或压缩失败返回 <see langword="false"/>。
    /// </summary>
    bool TryCompress(ReadOnlySpan<byte> input, Span<byte> destination, out int bytesWritten);

    /// <summary>
    /// 尝试将压缩数据解压至目标切片（目标切片长度由帧头声明的原始长度并经 Zip-Bomb 上限校验后提供）。
    /// </summary>
    bool TryDecompress(ReadOnlySpan<byte> compressed, Span<byte> destination, out int bytesWritten);
}

/// <summary>
/// 空操作压缩器（永不触发压缩，便于配置开关或基准测试对照）。
/// </summary>
public sealed class NoOpPacketCompressor : IPacketCompressor
{
    /// <summary>全局共享单例。</summary>
    public static NoOpPacketCompressor Instance { get; } = new();

    /// <inheritdoc />
    public byte AlgorithmId => 0;

    /// <inheritdoc />
    public bool TryCompress(ReadOnlySpan<byte> input, Span<byte> destination, out int bytesWritten)
    {
        bytesWritten = 0;
        return false;
    }

    /// <inheritdoc />
    public bool TryDecompress(ReadOnlySpan<byte> compressed, Span<byte> destination, out int bytesWritten)
    {
        if (compressed.Length > destination.Length)
        {
            bytesWritten = 0;
            return false;
        }
        compressed.CopyTo(destination);
        bytesWritten = compressed.Length;
        return true;
    }
}

/// <summary>
/// 基于 .NET BCL 原生 <see cref="BrotliEncoder"/> / <see cref="BrotliDecoder"/> 的零流分配 Span 压缩器（100% NativeAOT、零外部依赖）。
/// </summary>
/// <remarks>
/// 默认质量档位为 <c>quality = 1</c>（极速档，吞吐极高且对 JSON/Protobuf/重复实体快照通常可达 65%~80% 压缩率），
/// 适合 30M 带宽物理机对大背包、进图全量快照、排行榜等大包透明瘦身。
/// </remarks>
public sealed class BrotliPacketCompressor : IPacketCompressor
{
    private readonly int _quality;
    private readonly int _window;

    /// <summary>极速档全局共享单例（quality=1, window=22，推荐游戏实时服默认使用）。</summary>
    public static BrotliPacketCompressor Fastest { get; } = new(quality: 1, window: 22);

    /// <summary>均衡档全局共享单例（quality=4, window=22，更高压缩率）。</summary>
    public static BrotliPacketCompressor Balanced { get; } = new(quality: 4, window: 22);

    /// <summary>
    /// 使用指定压缩质量（0..11）与窗口大小（10..24）构造 Brotli 压缩器。
    /// </summary>
    public BrotliPacketCompressor(int quality = 1, int window = 22)
    {
        _quality = Math.Clamp(quality, 0, 11);
        _window = Math.Clamp(window, 10, 24);
    }

    /// <inheritdoc />
    public byte AlgorithmId => 2;

    /// <inheritdoc />
    public bool TryCompress(ReadOnlySpan<byte> input, Span<byte> destination, out int bytesWritten) =>
        BrotliEncoder.TryCompress(input, destination, out bytesWritten, _quality, _window);

    /// <inheritdoc />
    public bool TryDecompress(ReadOnlySpan<byte> compressed, Span<byte> destination, out int bytesWritten) =>
        BrotliDecoder.TryDecompress(compressed, destination, out bytesWritten);
}

/// <summary>
/// 基于标准 RFC 1951 <see cref="DeflateStream"/> 的跨语言兼容压缩器（Unity / JS pako / 微信小游戏全端原生互通）。
/// </summary>
public sealed class DeflatePacketCompressor : IPacketCompressor
{
    private readonly CompressionLevel _level;

    /// <summary>极速档全局共享单例（<see cref="CompressionLevel.Fastest"/>）。</summary>
    public static DeflatePacketCompressor Fastest { get; } = new(CompressionLevel.Fastest);

    /// <summary>
    /// 构造指定压缩级别的 Deflate 压缩器。
    /// </summary>
    public DeflatePacketCompressor(CompressionLevel level = CompressionLevel.Fastest) => _level = level;

    /// <inheritdoc />
    public byte AlgorithmId => 1;

    /// <inheritdoc />
    public bool TryCompress(ReadOnlySpan<byte> input, Span<byte> destination, out int bytesWritten)
    {
        using var ms = new MemoryStream(Math.Min(input.Length, destination.Length));
        using (var deflate = new DeflateStream(ms, _level, leaveOpen: true))
        {
            deflate.Write(input);
        }

        var len = (int)ms.Length;
        if (len <= 0 || len > destination.Length)
        {
            bytesWritten = 0;
            return false;
        }

        ms.GetBuffer().AsSpan(0, len).CopyTo(destination);
        bytesWritten = len;
        return true;
    }

    /// <inheritdoc />
    public bool TryDecompress(ReadOnlySpan<byte> compressed, Span<byte> destination, out int bytesWritten)
    {
        using var inputMs = new MemoryStream(compressed.ToArray(), writable: false);
        using var deflate = new DeflateStream(inputMs, CompressionMode.Decompress);

        var total = 0;
        while (total < destination.Length)
        {
            var n = deflate.Read(destination.Slice(total));
            if (n == 0) break;
            total += n;
        }

        // 检测是否仍有未读完的溢出字节（防御畸形或 Zip-Bomb 压缩包）
        Span<byte> probe = stackalloc byte[1];
        if (deflate.Read(probe) > 0)
        {
            bytesWritten = 0;
            return false;
        }

        bytesWritten = total;
        return true;
    }
}
