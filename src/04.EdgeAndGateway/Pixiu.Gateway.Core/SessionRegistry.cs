using System.Collections.Concurrent;

namespace Pixiu.Gateway.Core;

/// <summary>
/// 面向高并发的无锁会话注册表，提供基于 <c>SessionId</c> 与已鉴权 <c>RoleId</c> 的 O(1) 并发索引查找。
/// </summary>
public sealed class SessionRegistry
{
    private readonly ConcurrentDictionary<long, GatewaySession> _bySessionId = new();
    private readonly ConcurrentDictionary<long, GatewaySession> _byRoleId = new();

    /// <summary>当前已建立连接的全部网关会话总数（含未鉴权会话与 UDP 副通道）。</summary>
    public int SessionCount => _bySessionId.Count;

    /// <summary>当前已完成鉴权并绑定角色的在线角色总数。</summary>
    public int AuthenticatedRoleCount => _byRoleId.Count;

    /// <summary>
    /// 在传输层建连回调中登记新创建的网关会话。
    /// </summary>
    /// <param name="session">新接入的网关会话实例。</param>
    public void Register(GatewaySession session)
    {
        _bySessionId[session.SessionId] = session;
    }

    /// <summary>
    /// 将已鉴权的角色 ID 原子绑定到当前会话，并返回此前绑定同一角色的旧会话以便调用方执行顶号踢线。
    /// </summary>
    /// <param name="roleId">已鉴权的角色全局唯一标识。</param>
    /// <param name="session">待绑定的新主通道会话。</param>
    /// <returns>若该角色此前已有其他在线会话，则返回被替换的旧会话实例；否则返回 <see langword="null"/>。</returns>
    public GatewaySession? BindRole(long roleId, GatewaySession session)
    {
        GatewaySession? previous = null;
        _byRoleId.AddOrUpdate(
            roleId,
            session,
            (_, existing) =>
            {
                if (!ReferenceEquals(existing, session))
                {
                    previous = existing;
                }
                return session;
            });
        return previous;
    }

    /// <summary>
    /// 按传输层分配的会话 ID 查找网关会话。
    /// </summary>
    /// <param name="sessionId">会话唯一标识。</param>
    /// <param name="session">若找到则输出对应会话实例，否则为 <see langword="null"/>。</param>
    /// <returns>是否成功命中。</returns>
    public bool TryGetBySessionId(long sessionId, out GatewaySession? session) =>
        _bySessionId.TryGetValue(sessionId, out session);

    /// <summary>
    /// 按已鉴权的角色 ID 查找对应的主通道网关会话。
    /// </summary>
    /// <param name="roleId">角色全局唯一标识。</param>
    /// <param name="session">若角色在线则输出其主通道会话，否则为 <see langword="null"/>。</param>
    /// <returns>是否成功命中。</returns>
    public bool TryGetByRoleId(long roleId, out GatewaySession? session) =>
        _byRoleId.TryGetValue(roleId, out session);

    /// <summary>
    /// 抓取当前全部已鉴权主通道会话的瞬时快照列表（用于优雅停服排空广播或全服维护通知）。
    /// </summary>
    public List<GatewaySession> SnapshotAuthenticatedSessions()
    {
        var list = new List<GatewaySession>(_byRoleId.Count);
        foreach (var kv in _byRoleId)
        {
            list.Add(kv.Value);
        }
        return list;
    }

    /// <summary>
    /// 仅当角色主键当前仍指向 <paramref name="session"/> 时原子解绑角色索引（不移除底层会话连接登记）。
    /// </summary>
    internal bool TryUnbindRole(long roleId, GatewaySession session) =>
        roleId != 0 && _byRoleId.TryRemove(new KeyValuePair<long, GatewaySession>(roleId, session));

    /// <summary>
    /// 注销已断开的网关会话，并仅当角色映射仍指向该实例时才原子移除角色索引（防止误删顶号后的新会话）。
    /// </summary>
    /// <param name="session">待注销的网关会话实例。</param>
    public void Unregister(GatewaySession session) => _ = UnregisterAndCheckRoleOwner(session);

    /// <summary>
    /// 注销已断开的网关会话，并仅当角色映射仍指向该实例时才原子移除角色索引（防止误删顶号后的新会话）。
    /// </summary>
    /// <param name="session">待注销的网关会话实例。</param>
    /// <returns>若该会话在注销瞬间仍是当前角色主键的活跃所有者则返回 <see langword="true"/>。</returns>
    internal bool UnregisterAndCheckRoleOwner(GatewaySession session)
    {
        _bySessionId.TryRemove(session.SessionId, out _);
        var roleId = session.RoleId;
        if (roleId != 0 && _byRoleId.TryGetValue(roleId, out var current) && ReferenceEquals(current, session))
        {
            return _byRoleId.TryRemove(new KeyValuePair<long, GatewaySession>(roleId, session));
        }

        return false;
    }
}
