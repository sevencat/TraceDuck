using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using TraceDuck.Core.Security;
using TraceDuck.Server.Auth;

namespace TraceDuck.Server.Admin;

/// <summary>
/// 认证端点。设计文档 §9.10。
/// <para>
/// 服务端不建会话、不发 Cookie：这里只做"校验令牌是否有效"，
/// 令牌由前端存进 sessionStorage，之后每个请求带 <c>Authorization: Bearer</c>。
/// </para>
/// </summary>
public static class AuthEndpoints
{
    /// <summary>注册认证路由。</summary>
    public static void Map(IEndpointRouteBuilder endpoints)
    {
        // 登录页用它校验用户输入的令牌；成功后前端自己保存
        endpoints.MapPost("/api/auth/verify", (HttpContext context, VerifyTokenRequest request, AdminDependencies deps) =>
        {
            if (string.IsNullOrWhiteSpace(request.Token))
            {
                return Results.Json(
                    new { error = "invalid-request", detail = "token 不能为空。" },
                    statusCode: StatusCodes.Status400BadRequest);
            }

            if (VerifyToken(request.Token, deps))
            {
                return Results.Ok(new { ok = true });
            }

            return Results.Json(
                new { error = "unauthorized", detail = "令牌无效。" },
                statusCode: StatusCodes.Status401Unauthorized);
        });

        // 前端启动时用它判断是否需要跳登录页
        endpoints.MapGet("/api/auth/me", (HttpContext context, AdminDependencies deps) =>
        {
            var presented = ApiKeyAuthenticator.ExtractKey(context.Request);

            if (!string.IsNullOrWhiteSpace(presented) && VerifyToken(presented, deps))
            {
                return Results.Ok(new { authenticated = true, mode = "token" });
            }

            // 未配置 AdminToken 且来自 loopback：后端本身允许匿名管理，界面上也放行
            if (!deps.Authorizer.HasAdminToken && AdminAuthorizer.IsLoopback(context))
            {
                return Results.Ok(new { authenticated = true, mode = "loopback" });
            }

            return Results.Json(
                new { authenticated = false },
                statusCode: StatusCodes.Status401Unauthorized);
        });
    }

    /// <summary>
    /// 校验一个候选令牌：既可能是 <c>Auth:AdminToken</c>，也可能是具备 admin 作用域的 API Key。
    /// </summary>
    private static bool VerifyToken(string token, AdminDependencies deps)
    {
        var trimmed = token.Trim();

        // 借用统一鉴权逻辑：构造一个只带该令牌的请求头来判定
        var context = new DefaultHttpContext();
        context.Request.Headers.Authorization = "Bearer " + trimmed;
        context.Connection.RemoteIpAddress = System.Net.IPAddress.Loopback;

        return deps.Authorizer.Authorize(context, out _) is null;
    }
}

/// <summary>校验令牌的请求体。</summary>
/// <param name="Token">候选令牌。</param>
public sealed record VerifyTokenRequest(string? Token);
