using System.Globalization;
using System.Text;
using System.Text.Json;
using Pixiu.Observability;
using Pixiu.Transport;

namespace Pixiu.Gateway.Core;

/// <summary>
/// 网关内置零反射安全运维控制面处理器（挂载在 <c>/admin/*</c>，默认关闭，开启后强校验 Bearer Token）。
/// </summary>
/// <remarks>
/// 开箱即用运维指令：
/// <list type="bullet">
///   <item><c>POST /admin/maintenance?enabled=true|false&amp;reason=...</c>：在线切入维护模式（/health 变 503 摘流量）或恢复对外开放。</item>
///   <item><c>POST /admin/queue-limits?maxOnline=1200&amp;admitRate=80&amp;burst=10&amp;maxQueue=5000</c>：不重启网关热调开服排队上限与放行速率。</item>
///   <item><c>POST /admin/kick?roleId=1001</c>：按角色 ID 优雅踢下线。</item>
///   <item><c>GET /admin/session?roleId=1001</c>：查询指定角色当前在线状态、协议、场景与战斗节点路由。</item>
///   <item><c>POST /admin/drain?graceSec=15&amp;reason=...</c>：异步触发优雅停服排空流程（立即返回 202 Accepted）。</item>
/// </list>
/// 命中未内置的路径时自动转交可选的业务扩展 <see cref="GatewayOptions.CustomAdminHandler"/>。
/// </remarks>
internal sealed class GatewayAdminHandler(GatewayServer gateway, IAdminHttpHandler? customFallback = null) : IAdminHttpHandler
{
    public async ValueTask<AdminHttpResponse> HandleAsync(AdminHttpRequest request, CancellationToken ct)
    {
        switch (request.Path)
        {
            case "/admin/maintenance":
            {
                if (!request.QueryParams.TryGetValue("enabled", out var enabledStr) ||
                    !bool.TryParse(enabledStr, out var enabled))
                {
                    return AdminHttpResponse.BadRequest("missing_or_invalid_enabled_param");
                }

                request.QueryParams.TryGetValue("reason", out var reason);
                if (enabled)
                {
                    gateway.EnterMaintenance(reason);
                }
                else
                {
                    gateway.ResumeOpen();
                }

                return AdminHttpResponse.Ok(BuildJson(w =>
                {
                    w.WriteBoolean("ok", true);
                    w.WriteString("state", gateway.ServiceState.ToString());
                    w.WriteString("reason", gateway.MaintenanceReason);
                }));
            }

            case "/admin/queue-limits":
            {
                var maxOnline = ParseInt(request.QueryParams, "maxOnline", gateway.LoginAdmission?.MaxOnlineRoles ?? 0);
                var admitRate = ParseDouble(request.QueryParams, "admitRate", gateway.LoginAdmission?.MaxAdmissionsPerSecond ?? 0);
                var burst = ParseDouble(request.QueryParams, "burst", 10);
                var maxQueue = ParseInt(request.QueryParams, "maxQueue", gateway.LoginAdmission?.MaxQueueSize ?? 5000);

                gateway.UpdateLoginAdmissionLimits(maxOnline, admitRate, burst, maxQueue);

                return AdminHttpResponse.Ok(BuildJson(w =>
                {
                    w.WriteBoolean("ok", true);
                    w.WriteNumber("maxOnline", gateway.LoginAdmission?.MaxOnlineRoles ?? 0);
                    w.WriteNumber("admitRate", gateway.LoginAdmission?.MaxAdmissionsPerSecond ?? 0);
                    w.WriteNumber("maxQueue", gateway.LoginAdmission?.MaxQueueSize ?? 0);
                    w.WriteNumber("queuedCount", gateway.LoginAdmission?.QueuedCount ?? 0);
                }));
            }

            case "/admin/kick":
            {
                if (!request.QueryParams.TryGetValue("roleId", out var roleStr) ||
                    !long.TryParse(roleStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var roleId))
                {
                    return AdminHttpResponse.BadRequest("missing_or_invalid_roleId");
                }

                var kicked = false;
                if (gateway.Sessions.TryGetByRoleId(roleId, out var session) && session is { IsConnected: true })
                {
                    await session.CloseAsync(CloseReason.LocalClosing).ConfigureAwait(false);
                    kicked = true;
                }

                return AdminHttpResponse.Ok(BuildJson(w =>
                {
                    w.WriteBoolean("ok", true);
                    w.WriteNumber("roleId", roleId);
                    w.WriteBoolean("kicked", kicked);
                }));
            }

            case "/admin/session":
            {
                if (!request.QueryParams.TryGetValue("roleId", out var roleStr) ||
                    !long.TryParse(roleStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var roleId))
                {
                    return AdminHttpResponse.BadRequest("missing_or_invalid_roleId");
                }

                var found = gateway.Sessions.TryGetByRoleId(roleId, out var session) && session is not null;
                return AdminHttpResponse.Ok(BuildJson(w =>
                {
                    w.WriteBoolean("online", found && session!.IsConnected);
                    w.WriteNumber("roleId", roleId);
                    if (found && session is not null)
                    {
                        w.WriteNumber("sessionId", session.SessionId);
                        w.WriteString("protocol", session.Protocol.ToString());
                        w.WriteString("remoteIp", session.RemoteEndPoint?.ToString() ?? "");
                        w.WriteString("battleNodeId", session.BattleNodeId);
                        w.WriteNumber("sceneId", session.CurrentSceneId);
                        w.WriteNumber("routeVersion", session.RouteVersion);
                    }
                }));
            }

            case "/admin/drain":
            {
                var graceSec = ParseInt(request.QueryParams, "graceSec", 10);
                var reason = request.QueryParams.TryGetValue("reason", out var r) && !string.IsNullOrEmpty(r)
                    ? r
                    : "Admin initiated drain";

                _ = Task.Run(async () =>
                {
                    try
                    {
                        await gateway.DrainAndStopAsync(TimeSpan.FromSeconds(Math.Max(0, graceSec)), reason).ConfigureAwait(false);
                    }
                    catch
                    {
                    }
                }, CancellationToken.None);

                return AdminHttpResponse.Accepted(BuildJson(w =>
                {
                    w.WriteBoolean("ok", true);
                    w.WriteString("state", "Draining");
                    w.WriteNumber("graceSec", Math.Max(0, graceSec));
                }));
            }

            default:
                if (customFallback is not null)
                {
                    return await customFallback.HandleAsync(request, ct).ConfigureAwait(false);
                }

                return AdminHttpResponse.NotFound();
        }
    }

    private static string BuildJson(Action<Utf8JsonWriter> writeProps)
    {
        using var ms = new MemoryStream(256);
        using (var writer = new Utf8JsonWriter(ms))
        {
            writer.WriteStartObject();
            writeProps(writer);
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    private static int ParseInt(IReadOnlyDictionary<string, string> q, string key, int def) =>
        q.TryGetValue(key, out var s) && int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : def;

    private static double ParseDouble(IReadOnlyDictionary<string, string> q, string key, double def) =>
        q.TryGetValue(key, out var s) && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : def;
}
