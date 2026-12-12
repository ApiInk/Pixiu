using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Pixiu.Protocol;

namespace Pixiu.Gateway.Core;

/// <summary>
/// 零堆分配的单调时钟令牌桶限流器，基于 <see cref="Stopwatch"/> 高精度单调时间戳实现。
/// </summary>
/// <remarks>
/// 内部采用 .NET 轻量级 <see cref="Lock"/> 保证多线程竞争下的严格线程安全，同时在单会话无竞争热路径上维持极低纳秒级开销。
/// </remarks>
public sealed class TokenBucket
{
    private readonly double _capacity;
    private readonly double _refillPerTick;
    private double _tokens;
    private long _lastTimestamp;
    private readonly Lock _lock = new();

    /// <summary>
    /// 初始化令牌桶限流器实例，初始状态为满桶。
    /// </summary>
    /// <param name="capacity">令牌桶最大突发容量（最小钳制为 1.0）。</param>
    /// <param name="refillPerSecond">每秒持续补充的令牌速率（最小钳制为 0.1）。</param>
    public TokenBucket(double capacity, double refillPerSecond)
    {
        _capacity = Math.Max(1.0, capacity);
        _refillPerTick = Math.Max(0.1, refillPerSecond) / Stopwatch.Frequency;
        _tokens = _capacity;
        _lastTimestamp = Stopwatch.GetTimestamp();
    }

    /// <summary>
    /// 按单调时钟增量补充令牌并尝试扣减指定消耗量。
    /// </summary>
    /// <param name="cost">本次请求消耗的令牌数量（默认 1.0）。</param>
    /// <returns>若剩余令牌充足并成功扣减，返回 <see langword="true"/>；否则触发限流返回 <see langword="false"/>。</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryConsume(double cost = 1.0)
    {
        lock (_lock)
        {
            var now = Stopwatch.GetTimestamp();
            var elapsed = now - _lastTimestamp;
            if (elapsed > 0)
            {
                _tokens = Math.Min(_capacity, _tokens + elapsed * _refillPerTick);
                _lastTimestamp = now;
            }

            if (_tokens < cost)
            {
                return false;
            }

            _tokens -= cost;
            return true;
        }
    }

    /// <summary>
    /// 将令牌桶重置为满容量状态并刷新时间戳，常用于池化会话对象复用时的状态复位。
    /// </summary>
    public void Reset()
    {
        lock (_lock)
        {
            _tokens = _capacity;
            _lastTimestamp = Stopwatch.GetTimestamp();
        }
    }
}

/// <summary>
/// 有界内存的按来源 IP 令牌桶限流器，用于保护网关鉴权与建连边缘入口免受洪水攻击（Flood）与撞库爆破。
/// </summary>
/// <remarks>
/// 当追踪的 IP 条目数超过 <c>maxTrackedIps</c> 时，自动触发限频过期清理（清除超过 120 秒未活跃的 IP 桶），防止恶意伪造源 IP 引发内存泄漏。
/// </remarks>
public sealed class IpRateLimiter
{
    private sealed class Entry(double capacity, double refillPerSec)
    {
        public readonly TokenBucket Bucket = new(capacity, refillPerSec);
        public long LastSeenTs = Stopwatch.GetTimestamp();
    }

    private readonly ConcurrentDictionary<IPAddress, Entry> _buckets = new();
    private readonly double _capacity;
    private readonly double _refillPerSec;
    private readonly int _maxTrackedIps;
    private long _lastSweepTs = Stopwatch.GetTimestamp();

    /// <summary>
    /// 初始化按 IP 维度的令牌桶限流器。
    /// </summary>
    /// <param name="burstCapacity">单个 IP 允许的突发请求容量。</param>
    /// <param name="refillPerSecond">单个 IP 每秒持续放行的请求速率。</param>
    /// <param name="maxTrackedIps">内存中允许追踪的最大 IP 条目上限（默认 100,000，最小 1,024）。</param>
    public IpRateLimiter(double burstCapacity, double refillPerSecond, int maxTrackedIps = 100_000)
    {
        _capacity = Math.Max(1.0, burstCapacity);
        _refillPerSec = Math.Max(1.0, refillPerSecond);
        _maxTrackedIps = Math.Max(1024, maxTrackedIps);
    }

    /// <summary>
    /// 尝试为指定远端端点对应的 IP 申请令牌配额。
    /// </summary>
    /// <param name="remoteEndPoint">客户端远端网络端点；若非 <see cref="IPEndPoint"/> 则直接放行。</param>
    /// <param name="cost">本次请求消耗的令牌数量（默认 1.0）。</param>
    /// <returns>若允许通过则返回 <see langword="true"/>；若触发 IP 限流则返回 <see langword="false"/>。</returns>
    public bool TryAcquire(EndPoint? remoteEndPoint, double cost = 1.0)
    {
        if (remoteEndPoint is not IPEndPoint ipEp)
        {
            return true;
        }

        var ip = ipEp.Address;
        var entry = _buckets.GetOrAdd(ip, _ => new Entry(_capacity, _refillPerSec));
        Volatile.Write(ref entry.LastSeenTs, Stopwatch.GetTimestamp());

        if (_buckets.Count > _maxTrackedIps)
        {
            SweepStaleEntries();
        }

        return entry.Bucket.TryConsume(cost);
    }

    private void SweepStaleEntries()
    {
        var now = Stopwatch.GetTimestamp();
        var prev = Volatile.Read(ref _lastSweepTs);
        if ((now - prev) / (double)Stopwatch.Frequency < 30.0) return;
        if (Interlocked.CompareExchange(ref _lastSweepTs, now, prev) != prev) return;

        var staleThreshold = Stopwatch.Frequency * 120;
        foreach (var kv in _buckets)
        {
            if (now - Volatile.Read(ref kv.Value.LastSeenTs) > staleThreshold)
            {
                _buckets.TryRemove(kv.Key, out _);
            }
        }
    }
}

/// <summary>
/// 已鉴权会话意外断线后，在断线重连宽限期内暂存的会话状态快照。
/// </summary>
public sealed class HeldSessionRecord
{
    /// <summary>断线角色的全局唯一标识。</summary>
    public required long RoleId { get; init; }

    /// <summary>断线账号或玩家的全局唯一标识。</summary>
    public required long PlayerId { get; init; }

    /// <summary>断线前生效的会话加密随机种子。</summary>
    public required uint CryptoSeed { get; init; }

    /// <summary>断线前生效的会话级 AEAD 密钥字节副本。</summary>
    public required byte[] SessionKey { get; init; }

    /// <summary>鉴权阶段下发的 128 位（16 字节）高熵断线续传令牌。</summary>
    public required byte[] ReconnectToken { get; init; }

    /// <summary>断线前角色所在的战斗场景实例数值 ID。</summary>
    public required long CurrentSceneId { get; init; }

    /// <summary>断线前角色所在的战斗场景逻辑键。</summary>
    public required string CurrentSceneKey { get; init; }

    /// <summary>断线前角色绑定的目标战斗服节点标识。</summary>
    public required string BattleNodeId { get; init; }

    /// <summary>断线前的路由纪元版本号，重连成功时将单调递增。</summary>
    public required int RouteVersion { get; init; }

    /// <summary>宽限期截止的单调时钟时间戳（基于 <see cref="Stopwatch.GetTimestamp"/>）。</summary>
    public required long ExpireAtTimestamp { get; init; }

    /// <summary>断线时刻的 64 位防重放滑动窗口快照，重连恢复时还原以防止断线前请求被重放。</summary>
    public ReplayWindow64 ReplayWindow { get; init; }

    /// <summary>断线时刻的服务端下行消息序号游标，重连恢复后继续单调递增以避免 AES-GCM Nonce 重用。</summary>
    public uint OutboundSequence { get; init; }

    /// <summary>断线时刻的会话密钥代际号（Rekey 轮换递增），重连恢复后继续单调递增。</summary>
    public uint KeyEpoch { get; init; } = 1;

    /// <summary>产生本暂存快照的原始网关会话 ID，用于精确消除竞态误删。</summary>
    internal long SourceSessionId { get; init; }
}

/// <summary>
/// 网关会话断线续传生命周期观察者，用于响应宽限期内的无缝恢复（如触发战斗场景状态重同步 SceneResync）
/// 以及宽限期超时后的彻底下线清理（如通知战斗服销毁实体）。
/// </summary>
public interface ISessionLifecycleObserver
{
    /// <summary>
    /// 当客户端在断线宽限期内通过有效重连令牌无缝恢复会话时触发。
    /// </summary>
    /// <param name="resumedSession">已恢复身份、加密上下文与路由信息的新网关会话。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>表示异步回调完成的任务。</returns>
    ValueTask OnSessionResumedAsync(GatewaySession resumedSession, CancellationToken ct);

    /// <summary>
    /// 当暂存的断线会话超出宽限期且未被重连认领时触发，供上层执行真正的登出与场景退场逻辑。
    /// </summary>
    /// <param name="expiredRecord">已过期的暂存会话快照。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>表示异步清理完成的任务。</returns>
    ValueTask OnHeldSessionExpiredAsync(HeldSessionRecord expiredRecord, CancellationToken ct);
}

/// <summary>
/// 线程安全的断线宽限期会话暂存与无缝重连管理器，采用常量时间比较校验 128 位高熵续传令牌。
/// </summary>
/// <remarks>
/// 当移动网络切换（Wi-Fi/5G 抖动）或闪断发生时，网关暂存玩家会话快照并在宽限期内受理 <c>ReconnectReq</c>，
/// 无需重新走完整账号鉴权与角色加载流程；令牌校验使用 <c>CryptographicOperations.FixedTimeEquals</c> 抵御时序侧信道攻击。
/// </remarks>
public sealed class SessionHoldManager
{
    /// <summary>断线重连令牌固定字节长度（16 字节 = 128 位）。</summary>
    public const int TokenLength = 16;

    private readonly ConcurrentDictionary<long, HeldSessionRecord> _held = new();
    private readonly long _graceTicks;

    /// <summary>当前正处于断线宽限期等待重连的暂存会话数量。</summary>
    public int ActiveHeldCount => _held.Count;

    /// <summary>
    /// 初始化会话暂存管理器。
    /// </summary>
    /// <param name="graceSeconds">断线状态保留的宽限期时长（秒，最小钳制为 0.1 秒）。</param>
    public SessionHoldManager(double graceSeconds)
    {
        _graceTicks = (long)(Math.Max(0.1, graceSeconds) * Stopwatch.Frequency);
    }

    /// <summary>
    /// 使用密码学安全随机数生成器签发一个新的 128 位断线重连令牌。
    /// </summary>
    /// <returns>长度为 <see cref="TokenLength"/> 的随机字节数组。</returns>
    public static byte[] GenerateToken()
    {
        var token = new byte[TokenLength];
        RandomNumberGenerator.Fill(token);
        return token;
    }

    /// <summary>
    /// 为已鉴权且持有有效续传令牌的断线会话创建状态快照并放入宽限期暂存池。
    /// </summary>
    /// <param name="session">刚刚意外断开的主通道网关会话。</param>
    public void Hold(GatewaySession session)
    {
        if (!session.IsAuthenticated || session.RoleId == 0 || session.ReconnectToken.Length != TokenLength)
        {
            return;
        }

        var record = new HeldSessionRecord
        {
            RoleId = session.RoleId,
            PlayerId = session.PlayerId,
            CryptoSeed = session.CryptoSeed,
            SessionKey = session.SessionKeyBytes.Length > 0 ? session.SessionKeyBytes.ToArray() : [],
            ReconnectToken = session.ReconnectToken.ToArray(),
            CurrentSceneId = session.CurrentSceneId,
            CurrentSceneKey = session.CurrentSceneKey,
            BattleNodeId = session.BattleNodeId,
            RouteVersion = session.RouteVersion,
            ExpireAtTimestamp = Stopwatch.GetTimestamp() + _graceTicks,
            ReplayWindow = session.SnapshotReplayWindow(),
            OutboundSequence = session.OutboundSequence,
            KeyEpoch = session.KeyEpoch,
            SourceSessionId = session.SessionId,
        };

        _held[session.RoleId] = record;
    }

    /// <summary>
    /// 校验角色 ID 与重连令牌，并在未过期的情况下以原子操作认领并移出暂存快照。
    /// </summary>
    /// <param name="roleId">请求恢复的角色 ID。</param>
    /// <param name="token">客户端提交的 16 字节重连令牌。</param>
    /// <param name="record">认领成功时输出原始会话快照，否则为 <see langword="null"/>。</param>
    /// <returns>若校验通过且成功原子认领则返回 <see langword="true"/>；令牌错误、不存在或已过期则返回 <see langword="false"/>。</returns>
    public bool TryClaim(long roleId, ReadOnlySpan<byte> token, out HeldSessionRecord? record)
    {
        record = null;
        if (token.Length != TokenLength || !_held.TryGetValue(roleId, out var candidate))
        {
            return false;
        }

        if (Stopwatch.GetTimestamp() > candidate.ExpireAtTimestamp)
        {
            _held.TryRemove(new KeyValuePair<long, HeldSessionRecord>(roleId, candidate));
            return false;
        }

        // 采用常量时间字节比对，彻底防止针对重连令牌的时序侧信道攻击
        if (!CryptographicOperations.FixedTimeEquals(candidate.ReconnectToken, token))
        {
            return false;
        }

        if (_held.TryRemove(new KeyValuePair<long, HeldSessionRecord>(roleId, candidate)))
        {
            record = candidate;
            return true;
        }

        return false;
    }

    /// <summary>
    /// 主动移除指定角色的暂存会话（例如该角色已完成重新完整鉴权登录）。
    /// </summary>
    /// <param name="roleId">目标角色 ID。</param>
    public void Remove(long roleId) => _held.TryRemove(roleId, out _);

    /// <summary>
    /// 当 <c>ReconnectReq</c> 在摘除暂存记录后回包发送失败（客户端仍未鉴权绑定）时，将原快照以非覆盖方式放回宽限期池，
    /// 避免该角色变成既无法重连也永远不会触发 <see cref="ISessionLifecycleObserver.OnHeldSessionExpiredAsync"/> 的永久幽灵角色。
    /// </summary>
    internal bool TryRestoreHeld(HeldSessionRecord record) => _held.TryAdd(record.RoleId, record);

    /// <summary>
    /// 仅当暂存快照来源于指定 <paramref name="sourceSessionId"/> 时才将其移除，避免误删后来新连接留下的新快照。
    /// </summary>
    internal bool RemoveIfSession(long roleId, long sourceSessionId)
    {
        if (_held.TryGetValue(roleId, out var candidate) && candidate.SourceSessionId == sourceSessionId)
        {
            return _held.TryRemove(new KeyValuePair<long, HeldSessionRecord>(roleId, candidate));
        }

        return false;
    }

    /// <summary>
    /// 扫描并原子摘除所有已超过宽限期的暂存会话快照，供定时任务触发彻底离线清理。
    /// </summary>
    /// <returns>本次扫描中确认过期的暂存会话记录列表。</returns>
    public List<HeldSessionRecord> DrainExpired()
    {
        var expired = new List<HeldSessionRecord>();
        var now = Stopwatch.GetTimestamp();
        foreach (var kv in _held)
        {
            if (now > kv.Value.ExpireAtTimestamp &&
                _held.TryRemove(new KeyValuePair<long, HeldSessionRecord>(kv.Key, kv.Value)))
            {
                expired.Add(kv.Value);
            }
        }

        return expired;
    }
}
