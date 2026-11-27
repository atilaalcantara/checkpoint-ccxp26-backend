using System.Security.Claims;
using System.Text.Json;
using Dapper;
using Fido2NetLib;
using Fido2NetLib.Objects;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.AspNetCore.Mvc;

namespace Checkpoint.Api;

public static class AdminAuth
{
    public static void MapAdminAuth(this WebApplication app)
    {
        app.MapHomologationPasskeys();
        app.MapPost("/api/admin/passkeys/invite", CreateInvite).RequireAuthorization().RequireRateLimiting("admin-auth").RequireCors("admin");
        app.MapPost("/api/admin/passkeys/invite/register/options", RegisterOptions).RequireRateLimiting("admin-auth").RequireCors("admin");
        app.MapPost("/api/admin/passkeys/invite/register/verify", RegisterVerify).RequireRateLimiting("admin-auth").RequireCors("admin");
        if (!HomologationPasskeys.Enabled(app.Environment, app.Configuration))
        {
            app.MapPost("/api/admin/passkeys/register/options", RegisterOptions).RequireRateLimiting("admin-auth").RequireCors("admin");
            app.MapPost("/api/admin/passkeys/register/verify", RegisterVerify).RequireRateLimiting("admin-auth").RequireCors("admin");
        }
        app.MapPost("/api/admin/auth/passkey/options", LoginOptions).RequireRateLimiting("admin-auth").RequireCors("admin");
        app.MapPost("/api/admin/auth/passkey/verify", LoginVerify).RequireRateLimiting("admin-auth").RequireCors("admin");
        app.MapGet("/api/admin/auth/me", (ClaimsPrincipal user) => user.Identity?.IsAuthenticated == true
            ? Results.Ok(new { id = user.FindFirstValue(ClaimTypes.NameIdentifier), name = user.Identity.Name, role = "admin" })
            : Results.Unauthorized()).RequireAuthorization().RequireCors("admin");
        app.MapPost("/api/admin/auth/logout", async (HttpContext context) =>
        {
            await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return Results.NoContent();
        }).RequireAuthorization().RequireCors("admin");
        app.MapGet("/api/admin/auth/csrf", (HttpContext context, Microsoft.AspNetCore.Antiforgery.IAntiforgery antiforgery) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return Results.Ok(new { token = antiforgery.GetAndStoreTokens(context).RequestToken });
        }).RequireAuthorization().RequireCors("admin");
        if (app.Environment.IsDevelopment() && app.Configuration.GetValue<bool>("Admin:EnableDevLogin"))
            app.MapPost("/api/admin/auth/dev-login", async (HttpContext ctx) =>
            {
                var ip = ctx.Connection.RemoteIpAddress;
                var origin = ctx.Request.Headers.Origin.ToString();
                if (ip is null || !System.Net.IPAddress.IsLoopback(ip) || !Uri.TryCreate(origin, UriKind.Absolute, out var uri) || uri.Scheme != "http" || uri.Host is not ("localhost" or "127.0.0.1") || uri.Port != 4321) return Results.Forbid();
                var claims = new[] { new Claim(ClaimTypes.NameIdentifier, "5f3f0000-0000-4000-8000-000000000001"), new Claim(ClaimTypes.Name, "Admin local"), new Claim(ClaimTypes.Role, "admin") };
                await ctx.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme)));
                return Results.Ok(new { success = true });
            }).RequireRateLimiting("admin-auth").RequireCors("admin");
    }

    private static async Task<IResult> CreateInvite(HttpContext ctx, PasskeyInvites invites, CancellationToken ct)
    {
        if (!RecentlyAuthenticated(ctx.User) || !Guid.TryParse(ctx.User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId)) return Results.Unauthorized();
        var hlg = HomologationPasskeys.Enabled(ctx.RequestServices.GetRequiredService<IHostEnvironment>(), ctx.RequestServices.GetRequiredService<IConfiguration>());
        if (!hlg && userId != Guid.Parse("5f3f0000-0000-4000-8000-000000000001")) return Results.Unauthorized();
        return Results.Ok(new { token = await invites.Create(userId, ct), expiresInSeconds = 300 });
    }

    private static async Task<IResult> RegisterOptions(HttpContext ctx, Store store, PasskeyInvites invites, IDistributedCacheChallenge challenges, [FromServices] IFido2 fido, [FromBody] InviteRequest request, CancellationToken ct)
    {
        var userId = await invites.Take(request.Token, ct);
        if (userId is null) return Results.Unauthorized();
        await using var db = await store.Open(ct);
        var name = await db.QuerySingleOrDefaultAsync<string>(new CommandDefinition("SELECT name FROM checkpoint.admin_users WHERE id=@userId", new { userId }, cancellationToken: ct));
        if (name is null) return Results.Forbid();
        var options = fido.RequestNewCredential(new RequestNewCredentialParams {
            User = new Fido2User { Id = userId.Value.ToByteArray(), Name = name, DisplayName = name },
            AuthenticatorSelection = new AuthenticatorSelection { ResidentKey = ResidentKeyRequirement.Required, UserVerification = UserVerificationRequirement.Required },
            AttestationPreference = AttestationConveyancePreference.None
        });
        await challenges.Put(ctx, options, "register:" + userId, ct);
        return Results.Ok(options);
    }

    private static async Task<IResult> RegisterVerify(HttpContext ctx, Store store, IDistributedCacheChallenge challenges, [FromServices] IFido2 fido, [FromBody] AuthenticatorAttestationRawResponse response, CancellationToken ct)
    {
        var state = await challenges.Take(ctx, ct);
        if (state is null || !state.UserId.StartsWith("register:") || !Guid.TryParse(state.UserId[9..], out var userId)) return Results.BadRequest(new { error = "Convite expirado. Solicite outro." });
        try
        {
            var original = JsonSerializer.Deserialize<CredentialCreateOptions>(state.Options, WebJson.Options) ?? throw new InvalidOperationException();
            var result = await fido.MakeNewCredentialAsync(new MakeNewCredentialParams {
                AttestationResponse = response, OriginalOptions = original,
                IsCredentialIdUniqueToUserCallback = async (args, token) => {
                    await using var db = await store.Open(token);
                    return !await db.ExecuteScalarAsync<bool>(new CommandDefinition("SELECT EXISTS(SELECT 1 FROM checkpoint.admin_passkeys WHERE credential_id=@id)", new { id = args.CredentialId }, cancellationToken: token));
                }
            }, ct);
            await using var connection = await store.Open(ct);
            await connection.ExecuteAsync(new CommandDefinition("INSERT INTO checkpoint.admin_passkeys(credential_id,user_id,public_key,sign_count,user_handle) VALUES(@Id,@userId,@PublicKey,@signCount,@userHandle)", new { result.Id, userId, result.PublicKey, signCount = (long)result.SignCount, userHandle = userId.ToByteArray() }, cancellationToken: ct));
            return Results.Ok(new { success = true });
        }
        catch (Fido2VerificationException) { return Results.BadRequest(new { error = "A validação WebAuthn falhou." }); }
    }

    private static async Task<IResult> LoginOptions(HttpContext ctx, IDistributedCacheChallenge challenges, [FromServices] IFido2 fido, CancellationToken ct)
    {
        var options = fido.GetAssertionOptions(new GetAssertionOptionsParams { UserVerification = UserVerificationRequirement.Required });
        await challenges.Put(ctx, options, "", ct);
        return Results.Ok(options);
    }

    private static async Task<IResult> LoginVerify(HttpContext ctx, Store store, IDistributedCacheChallenge challenges, [FromServices] IFido2 fido, [FromBody] AuthenticatorAssertionRawResponse response, CancellationToken ct)
    {
        var state = await challenges.Take(ctx, ct);
        if (state is null || state.UserId != "") return Results.BadRequest(new { error = "Challenge expirado. Solicite novamente." });
        try
        {
            var options = JsonSerializer.Deserialize<AssertionOptions>(state.Options, WebJson.Options) ?? throw new InvalidOperationException();
            var id = response.RawId;
            await using var db = await store.Open(ct);
            var hlg = HomologationPasskeys.Enabled(ctx.RequestServices.GetRequiredService<IHostEnvironment>(), ctx.RequestServices.GetRequiredService<IConfiguration>());
            var credential = await db.QuerySingleOrDefaultAsync<CredentialRow>(new CommandDefinition("SELECT c.credential_id,c.public_key,c.sign_count,c.user_handle,u.id,u.name FROM checkpoint.admin_passkeys c JOIN checkpoint.admin_users u ON u.id=c.user_id WHERE c.credential_id=@id AND (@hlg OR u.id='5f3f0000-0000-4000-8000-000000000001')", new { id, hlg }, cancellationToken: ct));
            if (credential is null) return Results.Unauthorized();
            var result = await fido.MakeAssertionAsync(new MakeAssertionParams {
                AssertionResponse = response, OriginalOptions = options, StoredPublicKey = credential.PublicKey,
                StoredSignatureCounter = (uint)credential.SignCount,
                IsUserHandleOwnerOfCredentialIdCallback = (args, _) => Task.FromResult(args.UserHandle.SequenceEqual(credential.UserHandle))
            }, ct);
            await db.ExecuteAsync(new CommandDefinition("UPDATE checkpoint.admin_passkeys SET sign_count=@counter WHERE credential_id=@id", new { counter = (long)result.SignCount, id }, cancellationToken: ct));
            var claims = new[] { new Claim(ClaimTypes.NameIdentifier, credential.Id.ToString()), new Claim(ClaimTypes.Name, credential.Name), new Claim(ClaimTypes.Role, "admin"), new Claim("passkey_verified_at", DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture)) };
            await ctx.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme)));
            return Results.Ok(new { success = true, name = credential.Name });
        }
        catch (Fido2VerificationException) { return Results.Unauthorized(); }
    }

    private static bool RecentlyAuthenticated(ClaimsPrincipal user) => long.TryParse(user.FindFirstValue("passkey_verified_at"), out var timestamp) && timestamp <= DateTimeOffset.UtcNow.ToUnixTimeSeconds() && timestamp >= DateTimeOffset.UtcNow.AddMinutes(-5).ToUnixTimeSeconds();
    private sealed class CredentialRow { public byte[] CredentialId { get; set; } = []; public byte[] PublicKey { get; set; } = []; public long SignCount { get; set; } public byte[] UserHandle { get; set; } = []; public Guid Id { get; set; } public string Name { get; set; } = ""; }
}

public sealed record InviteRequest(string? Token);
public sealed class PasskeyInvites(IDistributedCache cache)
{
    private readonly SemaphoreSlim consumeLock = new(1, 1);
    private static string Key(string token) => "admin-invite:" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token)));
    public async Task<string> Create(Guid userId, CancellationToken ct)
    {
        var token = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        await cache.SetStringAsync(Key(token), userId.ToString(), new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(5) }, ct);
        return token;
    }
    public async Task<Guid?> Take(string? token, CancellationToken ct)
    {
        if (token is null || token.Length != 43 || token.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_')) return null;
        var key = Key(token);
        await consumeLock.WaitAsync(ct);
        try { var value = await cache.GetStringAsync(key, ct); await cache.RemoveAsync(key, ct); return Guid.TryParse(value, out var userId) ? userId : null; }
        finally { consumeLock.Release(); }
    }
}

public sealed record ChallengeState(string Options, string UserId);
public interface IDistributedCacheChallenge
{
    Task Put(HttpContext context, object options, string userId, CancellationToken ct);
    Task<ChallengeState?> Take(HttpContext context, CancellationToken ct);
}
public sealed class DistributedCacheChallenge(IDistributedCache cache) : IDistributedCacheChallenge
{
    private readonly SemaphoreSlim consumeLock = new(1, 1);
    public async Task Put(HttpContext context, object optionsObject, string userId, CancellationToken ct)
    {
        var token = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        var options = new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(3) };
        await cache.SetStringAsync("admin-webauthn:" + token, JsonSerializer.Serialize(new ChallengeState(JsonSerializer.Serialize(optionsObject, optionsObject.GetType(), WebJson.Options), userId)), options, ct);
        context.Response.Cookies.Append("checkpoint.webauthn", token, new CookieOptions { HttpOnly = true, Secure = context.Request.IsHttps, SameSite = SameSiteMode.Strict, Path = "/api/admin", MaxAge = TimeSpan.FromMinutes(3) });
    }
    public async Task<ChallengeState?> Take(HttpContext context, CancellationToken ct)
    {
        var token = context.Request.Cookies["checkpoint.webauthn"];
        context.Response.Cookies.Delete("checkpoint.webauthn", new CookieOptions { Path = "/api/admin", Secure = context.Request.IsHttps, SameSite = SameSiteMode.Strict });
        if (string.IsNullOrEmpty(token)) return null;
        var key = "admin-webauthn:" + token;
        await consumeLock.WaitAsync(ct);
        try
        {
            var state = await cache.GetStringAsync(key, ct);
            await cache.RemoveAsync(key, ct);
            return state is null ? null : JsonSerializer.Deserialize<ChallengeState>(state);
        }
        finally { consumeLock.Release(); }
    }
}
internal static class WebJson { public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { PropertyNameCaseInsensitive = true }; }
