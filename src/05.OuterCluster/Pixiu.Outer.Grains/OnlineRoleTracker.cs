using System.Collections.Concurrent;
using Pixiu.Outer.Abstractions;

namespace Pixiu.Outer.Grains;

/// <summary>
/// 外围 Silo 进程内零 Grain 激活内存在线玩家追踪器默认实现（基于 <see cref="ConcurrentDictionary{TKey, TValue}"/>，读写均为无阻塞 O(1) 操作）。
/// </summary>
/// <remarks>
/// 依托网关节点 ID 比较级原子移除（<c>TryRemove(KeyValuePair)</c>）防御异地顶号重连与旧网关迟到下线报文之间的乱序竞态，
/// 并支持在整台网关节点异常断开时快速清理该节点所挂载的全部在线角色登记。
/// </remarks>
public sealed class InMemoryOnlineRoleTracker : IOnlineRoleTracker
{
    private readonly ConcurrentDictionary<long, string> _onlineRoles = new();

    /// <inheritdoc />
    public int OnlineCount => _onlineRoles.Count;

    /// <inheritdoc />
    public void MarkOnline(long roleId, string? gatewayNodeId = null)
    {
        if (roleId <= 0) return;
        _onlineRoles[roleId] = gatewayNodeId ?? string.Empty;
    }

    /// <inheritdoc />
    public void MarkOffline(long roleId, string? gatewayNodeId = null)
    {
        if (roleId <= 0) return;

        if (string.IsNullOrEmpty(gatewayNodeId))
        {
            _onlineRoles.TryRemove(roleId, out _);
            return;
        }

        // 仅当在线表记录的网关与当前上报下线的网关一致时原子移除，避免顶号后旧网关迟到退登误伤新会话
        _onlineRoles.TryRemove(new KeyValuePair<long, string>(roleId, gatewayNodeId));
    }

    /// <inheritdoc />
    public int MarkGatewayOffline(string gatewayNodeId)
    {
        if (string.IsNullOrEmpty(gatewayNodeId)) return 0;

        var removed = 0;
        foreach (var kv in _onlineRoles)
        {
            if (string.Equals(kv.Value, gatewayNodeId, StringComparison.Ordinal) &&
                _onlineRoles.TryRemove(kv))
            {
                removed++;
            }
        }
        return removed;
    }

    /// <inheritdoc />
    public bool IsOnline(long roleId) => roleId > 0 && _onlineRoles.ContainsKey(roleId);

    /// <inheritdoc />
    public bool TryGetGatewayNodeId(long roleId, out string? gatewayNodeId)
    {
        if (roleId > 0 && _onlineRoles.TryGetValue(roleId, out var gw))
        {
            gatewayNodeId = gw;
            return true;
        }

        gatewayNodeId = null;
        return false;
    }
}
