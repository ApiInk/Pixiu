using System.Net;
using System.Security.Cryptography.X509Certificates;
using Pixiu.Config;
using Pixiu.Protocol;
using Pixiu.Transport;

namespace Pixiu.Gateway.Core;

/// <summary>
/// <see cref="PixiuGatewayNodeConfig"/> 到 <see cref="GatewayOptions"/> 的零反射一键转换扩展。
/// </summary>
public static class GatewayNodeConfigExtensions
{
    /// <summary>
    /// 将强类型网关部署配置 <see cref="PixiuGatewayNodeConfig"/> 一键转换为可直接启动 <see cref="GatewayServer"/> 的 <see cref="GatewayOptions"/>。
    /// </summary>
    /// <param name="config">已完成加载的网关节点配置（内部自动调用 <c>EnsureValid()</c> 校验）。</param>
    /// <param name="cipher">可选的协议加密器（为空时默认使用 <see cref="LcgXorPacketCipher.Instance"/>）。</param>
    /// <param name="queuePriorityResolver">可选的排队优先级钩子（返回值越大排位越前）。</param>
    /// <param name="maintenanceWhitelistResolver">可选的自定义维护模式白名单判定钩子（会与配置中的 <c>MaintenanceWhitelistIps</c> 取并集）。</param>
    /// <param name="frameCodec">可选的自定义外层线协议帧编解码器（为空时默认使用 14 字节大端帧头 <see cref="DefaultGamePacketFrameCodec.Instance"/>）。</param>
    /// <param name="aeadCipher">可选的 AEAD 认证加密器（为空时按 <c>config.UseAesGcmAead</c> 自动决定是否启用 <see cref="AesGcmPacketCipher.Instance"/>）。</param>
    public static GatewayOptions ToGatewayOptions(
        this PixiuGatewayNodeConfig config,
        IPacketCipher? cipher = null,
        Func<GatewaySession, ReadOnlyMemory<byte>, int>? queuePriorityResolver = null,
        Func<GatewaySession, ReadOnlyMemory<byte>, bool>? maintenanceWhitelistResolver = null,
        IPacketFrameCodec? frameCodec = null,
        IAeadPacketCipher? aeadCipher = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        ((IPixiuNodeConfig)config).EnsureValid();

        IPacketCompressor compressor = config.CompressionAlgorithm.ToLowerInvariant() switch
        {
            "brotli" => BrotliPacketCompressor.Fastest,
            "deflate" => DeflatePacketCompressor.Fastest,
            _ => NoOpPacketCompressor.Instance,
        };

        HashSet<string>? initialWhitelistIps = config.MaintenanceWhitelistIps.Count > 0
            ? new HashSet<string>(config.MaintenanceWhitelistIps, StringComparer.OrdinalIgnoreCase)
            : null;

        Func<GatewaySession, ReadOnlyMemory<byte>, bool>? combinedWhitelist = null;
        if (initialWhitelistIps is not null || maintenanceWhitelistResolver is not null)
        {
            combinedWhitelist = (session, payload) =>
            {
                if (initialWhitelistIps is not null && session.RemoteEndPoint is IPEndPoint ipEp)
                {
                    var ipStr = ipEp.Address.IsIPv4MappedToIPv6
                        ? ipEp.Address.MapToIPv4().ToString()
                        : ipEp.Address.ToString();
                    if (initialWhitelistIps.Contains(ipStr))
                    {
                        return true;
                    }
                }

                return maintenanceWhitelistResolver?.Invoke(session, payload) ?? false;
            };
        }

        // "*" / 空白 / "Any" 等通配写法统一归一化为 "0.0.0.0"（传输层监听器与监控端点解析器均可识别），与节点配置 ValidateIp 白名单保持一致
        var bindIp = NormalizeListenIp(config.BindIp);

        var options = new GatewayOptions
        {
            GatewayId = config.NodeId,
            MonitoringHttpIp = NormalizeListenIp(config.MonitoringHttpIp),
            MonitoringHttpPort = config.MonitoringHttpPort,
            AdminBearerToken = config.MonitoringHttpBearerToken,
            MetricsSampleIntervalMs = config.MetricsSampleIntervalMs,
            MetricsHistorySeconds = config.MetricsHistorySeconds,
            OutboundShardCount = config.OutboundShardCount,
            OutboundShardByteBudget = config.OutboundShardByteBudget,
            OutboundShardFrameLimit = config.OutboundShardFrameLimit,
            OutboundMaxCoalesceBatch = config.OutboundMaxCoalesceBatch,
            OutboundEnableAdaptiveCoalescing = config.OutboundEnableAdaptiveCoalescing,
            OutboundTargetTickHz = config.OutboundTargetTickHz,
            AllowInsecureDevAuth = config.AllowInsecureDevAuth,
            EnableAntiReplay = config.EnableAntiReplay,
            MaxPacketsPerSecPerSession = config.MaxPacketsPerSecPerSession,
            MaxAuthPerSecPerIp = config.MaxAuthPerSecPerIp,
            ReconnectGraceSeconds = config.ReconnectGraceSeconds,
            MaxOnlineRoles = config.MaxOnlineRoles,
            MaxAdmissionsPerSecond = config.MaxAdmissionsPerSecond,
            AdmissionBurst = config.AdmissionBurst,
            MaxLoginQueueSize = config.MaxLoginQueueSize,
            QueueStatusPushIntervalMs = config.QueueStatusPushIntervalMs,
            QueuePriorityResolver = queuePriorityResolver,
            InitialServiceState = config.InitialMaintenance ? GatewayServiceState.Maintenance : GatewayServiceState.Open,
            MaintenanceReason = config.MaintenanceReason,
            MaintenanceWhitelistResolver = combinedWhitelist,
            Transport = new TransportServerOptions
            {
                MaxConnections = config.MaxConnections,
                IdleTimeoutSeconds = config.IdleTimeoutSeconds,
                SendTimeoutMs = config.SendTimeoutMs,
            },
            Protocol = new ProtocolOptions
            {
                ValidateCrc32 = config.ValidateCrc32,
                Cipher = cipher ?? (config.UseAesGcmAead || aeadCipher is not null ? NoOpPacketCipher.Instance : LcgXorPacketCipher.Instance),
                AeadCipher = aeadCipher ?? (config.UseAesGcmAead ? AesGcmPacketCipher.Instance : null),
                Compressor = compressor,
                CompressionThresholdBytes = config.CompressionThresholdBytes,
                FrameCodec = frameCodec ?? DefaultGamePacketFrameCodec.Instance,
            },
        };

        if (config.TcpPort > 0)
        {
            options.Transport.Listeners.Add(new ListenEndpointOptions
            {
                Ip = bindIp,
                Port = config.TcpPort,
                Protocol = TransportProtocol.Tcp,
                Backlog = config.TcpBacklog,
            });
        }

        if (config.UdpPort > 0)
        {
            options.Transport.Listeners.Add(new ListenEndpointOptions
            {
                Ip = bindIp,
                Port = config.UdpPort,
                Protocol = TransportProtocol.Udp,
            });
        }

        if (config.KcpPort > 0)
        {
            options.Transport.Listeners.Add(new ListenEndpointOptions
            {
                Ip = bindIp,
                Port = config.KcpPort,
                Protocol = TransportProtocol.Kcp,
            });
        }

        if (config.WebSocketPort > 0)
        {
            X509Certificate2? cert = null;
            if (!string.IsNullOrWhiteSpace(config.WebSocketTlsCertPath))
            {
                cert = X509CertificateLoader.LoadPkcs12FromFile(
                    config.WebSocketTlsCertPath,
                    string.IsNullOrEmpty(config.WebSocketTlsCertPassword) ? null : config.WebSocketTlsCertPassword);
            }

            options.Transport.Listeners.Add(new ListenEndpointOptions
            {
                Ip = bindIp,
                Port = config.WebSocketPort,
                Protocol = TransportProtocol.WebSocket,
                Backlog = config.TcpBacklog,
                WebSocket = new WebSocketTransportOptions
                {
                    Path = string.IsNullOrWhiteSpace(config.WebSocketPath) ? "/ws" : config.WebSocketPath,
                    Certificate = cert,
                },
            });
        }

        return options;
    }

    /// <summary>
    /// 将监听 IP 配置中的通配写法（空白、<c>"*"</c>、<c>"Any"</c>）归一化为 <c>"0.0.0.0"</c>，其余值去除首尾空白后原样返回。
    /// </summary>
    internal static string NormalizeListenIp(string? ip)
    {
        if (string.IsNullOrWhiteSpace(ip))
        {
            return "0.0.0.0";
        }

        var trimmed = ip.Trim();
        return trimmed == "*" || string.Equals(trimmed, "Any", StringComparison.OrdinalIgnoreCase)
            ? "0.0.0.0"
            : trimmed;
    }
}
