using System.Runtime.CompilerServices;

namespace Pixiu.Scheduling;

/// <summary>
/// 统一游戏逻辑时钟抽象，显式携带游戏服业务时区偏移（如东八区 <c>UTC+8</c>），
/// 避免 Linux 容器/云主机默认 UTC 时区导致活动开启与每日重置错位。
/// </summary>
public interface IGameClock
{
    /// <summary>游戏服业务时区偏移量（默认 <c>+08:00</c>，不依赖操作系统 tzdata/ICU，100% 兼容 InvariantGlobalization 与 NativeAOT）。</summary>
    TimeSpan ZoneOffset { get; }

    /// <summary>当前逻辑 UTC Unix 毫秒时间戳。</summary>
    long UtcNowMs { get; }

    /// <summary>当前逻辑 UTC 时间。</summary>
    DateTimeOffset UtcNow { get; }

    /// <summary>当前游戏服业务本地时间（已应用 <see cref="ZoneOffset"/>）。</summary>
    DateTimeOffset LocalNow { get; }
}

/// <summary>
/// 线程安全、支持 GM 时间偏移穿越与测试冻结的高性能游戏时钟实现。
/// </summary>
/// <remarks>
/// <list type="bullet">
///   <item>生产环境默认偏移为 0，直接基于系统 UTC 毫秒与固定 <see cref="ZoneOffset"/> 计算业务时间，零堆分配。</item>
///   <item>测试/策划验收环境可通过 <see cref="AdvanceBy"/> 或 <see cref="TravelToLocal"/> 一键将游戏逻辑时间拨到“周六 19:59”或“凌晨 04:59”，
///   无需修改操作系统时间即可验证限时大型活动、赛季结算与跨天重置。</item>
/// </list>
/// </remarks>
public sealed class AdjustableGameClock : IGameClock
{
    /// <summary>默认东八区（北京时间 <c>UTC+8</c>）偏移常量。</summary>
    public static readonly TimeSpan DefaultUtcPlus8 = TimeSpan.FromHours(8);

    private long _offsetMs;
    private long _frozenUtcMs; // 0 表示未冻结（跟随真实时钟 + 偏移），非 0 表示冻结在指定 UTC 毫秒

    /// <inheritdoc />
    public TimeSpan ZoneOffset { get; }

    /// <summary>当前已生效的时间偏移量。</summary>
    public TimeSpan CurrentOffset => TimeSpan.FromMilliseconds(Interlocked.Read(ref _offsetMs));

    /// <summary>指示当前时钟是否处于冻结模式（常用于确定性单元测试）。</summary>
    public bool IsFrozen => Interlocked.Read(ref _frozenUtcMs) != 0;

    /// <summary>
    /// 初始化可调游戏逻辑时钟。
    /// </summary>
    /// <param name="zoneOffset">游戏服业务时区偏移；为空时默认使用东八区 <c>UTC+8</c>。</param>
    public AdjustableGameClock(TimeSpan? zoneOffset = null)
    {
        var z = zoneOffset ?? DefaultUtcPlus8;
        if (z < TimeSpan.FromHours(-14) || z > TimeSpan.FromHours(14))
        {
            throw new ArgumentOutOfRangeException(nameof(zoneOffset), "ZoneOffset must be within [-14h, +14h].");
        }
        ZoneOffset = z;
    }

    /// <inheritdoc />
    public long UtcNowMs
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            var frozen = Interlocked.Read(ref _frozenUtcMs);
            if (frozen != 0) return frozen;
            return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + Interlocked.Read(ref _offsetMs);
        }
    }

    /// <inheritdoc />
    public DateTimeOffset UtcNow => DateTimeOffset.FromUnixTimeMilliseconds(UtcNowMs);

    /// <inheritdoc />
    public DateTimeOffset LocalNow => DateTimeOffset.FromUnixTimeMilliseconds(UtcNowMs).ToOffset(ZoneOffset);

    /// <summary>设置相对真实系统时钟的绝对偏移量（支持正向快进或负向回退）。</summary>
    public void SetOffset(TimeSpan offset)
    {
        Interlocked.Exchange(ref _frozenUtcMs, 0);
        Interlocked.Exchange(ref _offsetMs, (long)offset.TotalMilliseconds);
    }

    /// <summary>在当前逻辑时间基础上向前推进（或负向回退）指定时长；若处于冻结模式则直接推进冻结时刻。</summary>
    public void AdvanceBy(TimeSpan delta)
    {
        var deltaMs = (long)delta.TotalMilliseconds;
        var frozen = Interlocked.Read(ref _frozenUtcMs);
        if (frozen != 0)
        {
            Interlocked.Add(ref _frozenUtcMs, deltaMs);
        }
        else
        {
            Interlocked.Add(ref _offsetMs, deltaMs);
        }
    }

    /// <summary>
    /// GM 时间穿越：自动计算偏移量使当前逻辑时间立即对齐到指定的业务本地时刻（之后继续按正常流速走时）。
    /// </summary>
    public void TravelToLocal(DateTime targetLocalDateTime)
    {
        var target = new DateTimeOffset(DateTime.SpecifyKind(targetLocalDateTime, DateTimeKind.Unspecified), ZoneOffset);
        var realUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        Interlocked.Exchange(ref _frozenUtcMs, 0);
        Interlocked.Exchange(ref _offsetMs, target.ToUnixTimeMilliseconds() - realUtcMs);
    }

    /// <summary>清除所有时间偏移与冻结状态，恢复为真实系统时间。</summary>
    public void ResetToRealTime()
    {
        Interlocked.Exchange(ref _frozenUtcMs, 0);
        Interlocked.Exchange(ref _offsetMs, 0);
    }

    /// <summary>将时钟冻结在指定 UTC 毫秒时间戳（便于确定性单元测试）。</summary>
    public void FreezeAtUtcMs(long utcMs) => Interlocked.Exchange(ref _frozenUtcMs, utcMs);

    /// <summary>将时钟冻结在指定业务本地时刻（自动按 <see cref="ZoneOffset"/> 换算为 UTC 毫秒）。</summary>
    public void FreezeAtLocal(DateTime localDateTime)
    {
        var dto = new DateTimeOffset(DateTime.SpecifyKind(localDateTime, DateTimeKind.Unspecified), ZoneOffset);
        Interlocked.Exchange(ref _frozenUtcMs, dto.ToUnixTimeMilliseconds());
    }

    /// <summary>解除冻结模式。</summary>
    public void Unfreeze() => Interlocked.Exchange(ref _frozenUtcMs, 0);
}
