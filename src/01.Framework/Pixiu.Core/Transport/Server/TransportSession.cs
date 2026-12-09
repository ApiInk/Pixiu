using System.Net;

namespace Pixiu.Transport;

/// <summary>
/// 轻量级、NativeAOT 友好的传输会话基类，封装并绑定底层 <see cref="ITransportConnection"/>（TCP / UDP / KCP）。
/// </summary>
/// <remarks>
/// 业务层可派生此类以挂载玩家账号、角色 ID、路由上下文等状态字段；若结合对象池复用会话实例，
/// 派生类必须重写 <see cref="Reset"/> 以彻底清理全部可变业务字段。
/// </remarks>
public class TransportSession
{
    private ITransportConnection? _connection;

    /// <summary>
    /// 获取当前会话唯一标识（对应底层连接 ID；未绑定连接时返回 0）。
    /// </summary>
    public long SessionId => _connection?.ConnectionId ?? 0;

    /// <summary>
    /// 获取当前绑定的底层传输连接。
    /// </summary>
    /// <exception cref="InvalidOperationException">当会话尚未绑定到连接或已被重置时抛出。</exception>
    public ITransportConnection Connection => _connection ?? throw new InvalidOperationException("Session is not attached to a connection.");

    /// <summary>
    /// 获取底层连接使用的传输协议；未绑定时默认为 <see cref="TransportProtocol.Tcp"/>。
    /// </summary>
    public TransportProtocol Protocol => _connection?.Protocol ?? TransportProtocol.Tcp;

    /// <summary>
    /// 获取对端远端网络终结点；未绑定时返回 <see langword="null"/>。
    /// </summary>
    public EndPoint? RemoteEndPoint => _connection?.RemoteEndPoint;

    /// <summary>
    /// 获取一个值，指示当前会话是否已绑定连接且连接处于活跃未关闭状态。
    /// </summary>
    public bool IsConnected => _connection is { IsClosed: false };

    /// <summary>
    /// 获取底层连接最后一次收发活动的高精度时间戳（基于 <see cref="System.Diagnostics.Stopwatch.GetTimestamp"/>）。
    /// </summary>
    public long LastActiveTimestamp => _connection?.LastActiveTimestamp ?? 0;

    /// <summary>
    /// 获取底层连接的关闭原因；未绑定或未关闭时返回 <see cref="CloseReason.Unknown"/>。
    /// </summary>
    public CloseReason CloseReason => _connection?.CloseReason ?? CloseReason.Unknown;

    internal void Attach(ITransportConnection connection)
    {
        _connection = connection;
    }

    internal void MarkRequireExplicitMigrationCommit()
    {
        if (_connection is Connections.PipeConnectionBase pipe)
        {
            pipe.RequireExplicitMigrationCommit = true;
        }
    }

    internal void ConfirmNatMigration()
    {
        if (_connection is Connections.PipeConnectionBase pipe)
        {
            pipe.CommitEndpointMigration();
        }
    }

    /// <summary>
    /// 通过绑定的底层连接异步发送原始字节数据；若会话尚未绑定连接则直接返回已完成任务。
    /// </summary>
    /// <param name="data">要发送的只读字节内存片段。</param>
    /// <param name="cancellationToken">可选的取消令牌。</param>
    /// <returns>表示异步发送操作完成的 <see cref="ValueTask"/>。</returns>
    public ValueTask SendAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
    {
        var conn = _connection;
        return conn is null ? ValueTask.CompletedTask : conn.SendAsync(data, cancellationToken);
    }

    /// <summary>
    /// 以指定原因异步关闭当前会话对应的底层连接；若未绑定连接则直接返回已完成任务。
    /// </summary>
    /// <param name="reason">连接关闭原因，默认为 <see cref="CloseReason.LocalClosing"/>。</param>
    /// <returns>表示异步关闭操作完成的 <see cref="ValueTask"/>。</returns>
    public ValueTask CloseAsync(CloseReason reason = CloseReason.LocalClosing)
    {
        var conn = _connection;
        return conn is null ? ValueTask.CompletedTask : conn.CloseAsync(reason);
    }

    /// <summary>
    /// 在会话销毁或归还对象池之前清空所有可变状态。
    /// </summary>
    /// <remarks>
    /// 派生类必须重写此方法并重置每一个自定义业务字段（并调用 <c>base.Reset()</c>），以防止复用期间发生跨玩家会话数据泄漏。
    /// </remarks>
    public virtual void Reset()
    {
        _connection = null;
    }
}
