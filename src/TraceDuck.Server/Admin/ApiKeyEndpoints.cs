using System.Globalization;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using TraceDuck.Core.Security;
using TraceDuck.Core.Storage;
using TraceDuck.Storage;

namespace TraceDuck.Server.Admin;

/// <summary>
/// API Key 管理接口。设计文档 §9.8。
/// <para>
/// 明文只在创建时返回一次，之后只能看到前缀。删除/禁用立即生效（并让鉴权缓存失效）。
/// </para>
/// </summary>
public static class ApiKeyEndpoints
{
    /// <summary>注册 API Key 管理路由。</summary>
    public static void Map(IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/settings/keys");

        group.MapGet("/", (HttpContext context, AdminDependencies deps) =>
        {
            var failure = deps.Authorizer.Authorize(context, out _);
            if (failure is not null)
            {
                return failure;
            }

            var keys = deps.Meta.ListApiKeys()
                .Select(static k => new
                {
                    keyId = k.KeyId,
                    name = k.Name,
                    prefix = k.Prefix,
                    scopes = ApiKeyScopes.ToNames(k.Scopes),
                    createdAt = k.CreatedAt,
                    lastUsedAt = k.LastUsedAt,
                    isActive = k.IsActive,
                });

            return Results.Ok(keys);
        });

        group.MapPost("/", (HttpContext context, CreateApiKeyRequest request, AdminDependencies deps) =>
        {
            var failure = deps.Authorizer.Authorize(context, out _);
            if (failure is not null)
            {
                return failure;
            }

            if (string.IsNullOrWhiteSpace(request.Name))
            {
                return Results.Json(
                    new { error = "invalid-request", detail = "name 不能为空。" },
                    statusCode: StatusCodes.Status400BadRequest);
            }

            var scopes = ApiKeyScopes.Combine(request.Scopes);

            if (scopes == ApiKeyScope.None)
            {
                return Results.Json(
                    new { error = "invalid-request", detail = "scopes 至少包含 ingest / query / admin 之一。" },
                    statusCode: StatusCodes.Status400BadRequest);
            }

            var generated = ApiKeyFormat.Generate();
            var keyId = "k_" + RandomHex(12);
            var now = DateTime.UtcNow;

            deps.Meta.UpsertApiKey(new ApiKeyRecord
            {
                KeyId = keyId,
                Name = request.Name.Trim(),
                Prefix = generated.Prefix,
                Hash = generated.Hash,
                Scopes = scopes,
                CreatedAt = now,
                IsActive = true,
            });

            deps.Authenticator.InvalidateCache();

            deps.Logger.LogInformation("已创建 API Key {KeyId}（名称 {Name}，作用域 {Scopes}）", keyId, request.Name, ApiKeyScopes.ToStoreValue(scopes));

            // 明文只在这里返回一次
            return Results.Json(
                new
                {
                    keyId,
                    name = request.Name.Trim(),
                    key = generated.Plaintext,
                    scopes = ApiKeyScopes.ToNames(scopes),
                },
                statusCode: StatusCodes.Status201Created);
        });

        group.MapPatch("/{keyId}", (HttpContext context, string keyId, UpdateApiKeyRequest request, AdminDependencies deps) =>
        {
            var failure = deps.Authorizer.Authorize(context, out _);
            if (failure is not null)
            {
                return failure;
            }

            var existing = deps.Meta.GetApiKey(keyId);
            if (existing is null)
            {
                return Results.NotFound(new { error = "not-found", detail = $"API Key {keyId} 不存在。" });
            }

            if (request.IsActive is not null && !deps.Meta.SetApiKeyActive(keyId, request.IsActive.Value))
            {
                return Results.NotFound(new { error = "not-found" });
            }

            if (!string.IsNullOrWhiteSpace(request.Name) && !deps.Meta.RenameApiKey(keyId, request.Name.Trim()))
            {
                return Results.NotFound(new { error = "not-found" });
            }

            deps.Authenticator.InvalidateCache();
            return Results.NoContent();
        });

        group.MapDelete("/{keyId}", (HttpContext context, string keyId, AdminDependencies deps) =>
        {
            var failure = deps.Authorizer.Authorize(context, out _);
            if (failure is not null)
            {
                return failure;
            }

            if (!deps.Meta.DeleteApiKey(keyId))
            {
                return Results.NotFound(new { error = "not-found", detail = $"API Key {keyId} 不存在。" });
            }

            deps.Authenticator.InvalidateCache();
            deps.Logger.LogWarning("已删除 API Key {KeyId}", keyId);

            return Results.NoContent();
        });
    }

    private static string RandomHex(int length)
    {
        var bytes = new byte[(length + 1) / 2];
        RandomNumberGenerator.Fill(bytes);

        return Convert.ToHexStringLower(bytes)[..length];
    }
}

/// <summary>创建 API Key 的请求体。</summary>
/// <param name="Name">名称。</param>
/// <param name="Scopes">作用域列表（`ingest` / `query` / `admin`）。</param>
public sealed record CreateApiKeyRequest(string? Name, string[]? Scopes);

/// <summary>更新 API Key 的请求体（字段为 null 表示不改）。</summary>
/// <param name="Name">新名称。</param>
/// <param name="IsActive">启用/禁用。</param>
public sealed record UpdateApiKeyRequest(string? Name, bool? IsActive);
