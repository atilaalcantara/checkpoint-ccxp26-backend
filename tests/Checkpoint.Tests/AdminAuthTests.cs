using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.DependencyInjection;
using Checkpoint.Api;
using Xunit;

namespace Checkpoint.Tests;

[Collection("PostgreSQL")]
public sealed class AdminAuthTests(ApiFixture fixture)
{
    [Fact]
    public async Task Invitation_and_session_require_authentication_and_registration_requires_invite()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await fixture.Client.PostAsync("/api/admin/passkeys/invite", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await fixture.Client.PostAsJsonAsync("/api/admin/passkeys/register/options", new { token = "invalid" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await fixture.Client.GetAsync("/api/admin/auth/bootstrap-status")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await fixture.Client.GetAsync("/api/admin/auth/me")).StatusCode);
    }

    [Fact]
    public async Task Invite_can_be_consumed_only_once_under_concurrency()
    {
        var cache = new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions()));
        var invites = new PasskeyInvites(cache);
        var userId = Guid.NewGuid();
        var token = await invites.Create(userId, CancellationToken.None);
        Assert.Equal(userId, Assert.Single(await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => invites.Take(token, CancellationToken.None))), used => used is not null));
        Assert.Null(await invites.Take(token, CancellationToken.None));
    }

    [Fact]
    public async Task Invite_starts_webauthn_only_once()
    {
        var invites = fixture.Services.GetRequiredService<PasskeyInvites>();
        var token = await invites.Create(Guid.Parse("5f3f0000-0000-4000-8000-000000000001"), CancellationToken.None);
        using var client = fixture.Server.CreateClient();
        var response = await client.PostAsJsonAsync("/api/admin/passkeys/register/options", new { token });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("challenge", await response.Content.ReadAsStringAsync());
        Assert.Contains(response.Headers.GetValues("Set-Cookie"), value => value.StartsWith("checkpoint.webauthn="));
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/api/admin/passkeys/register/options", new { token })).StatusCode);
    }

    [Fact]
    public async Task Invite_registers_to_the_admin_who_created_it()
    {
        var userId = Guid.NewGuid();
        await fixture.Execute("INSERT INTO checkpoint.admin_users(id,name) VALUES(@userId,@name)", new { userId, name = "HLG-invite-test" });
        try
        {
            var token = await fixture.Services.GetRequiredService<PasskeyInvites>().Create(userId, CancellationToken.None);
            using var client = fixture.Server.CreateClient();
            var response = await client.PostAsJsonAsync("/api/admin/passkeys/invite/register/options", new { token });
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var json = await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
            Assert.Equal("HLG-invite-test", json.GetProperty("user").GetProperty("name").GetString());
        }
        finally { await fixture.Execute("DELETE FROM checkpoint.admin_users WHERE id=@userId", new { userId }); }
    }

    [Fact]
    public async Task Invite_expires_after_five_minutes()
    {
        var clock = new TestClock();
        var cache = new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions { Clock = clock }));
        var invites = new PasskeyInvites(cache);
        var token = await invites.Create(Guid.NewGuid(), CancellationToken.None);
        clock.UtcNow = clock.UtcNow.AddMinutes(6);
        Assert.Null(await invites.Take(token, CancellationToken.None));
    }

    [Fact]
    public async Task Database_accepts_multiple_passkeys_for_the_same_admin()
    {
        var userId = Guid.NewGuid();
        await fixture.Execute("INSERT INTO checkpoint.admin_users(id,name) VALUES(@userId,@name)", new { userId, name = $"test-{userId}" });
        try
        {
            await fixture.Execute("INSERT INTO checkpoint.admin_passkeys(credential_id,user_id,public_key,user_handle) VALUES(@id1,@userId,@key,@handle),(@id2,@userId,@key,@handle)", new { userId, id1 = Guid.NewGuid().ToByteArray(), id2 = Guid.NewGuid().ToByteArray(), key = new byte[] { 1 }, handle = userId.ToByteArray() });
            Assert.Equal(2L, await fixture.Query<long>("SELECT count(*) FROM checkpoint.admin_passkeys WHERE user_id=@userId", new { userId }));
        }
        finally { await fixture.Execute("DELETE FROM checkpoint.admin_passkeys WHERE user_id=@userId; DELETE FROM checkpoint.admin_users WHERE id=@userId", new { userId }); }
    }

    private sealed class TestClock : Microsoft.Extensions.Internal.ISystemClock
    {
        public DateTimeOffset UtcNow { get; set; } = DateTimeOffset.UtcNow;
    }

    [Fact]
    public async Task Challenge_can_be_consumed_only_once_under_concurrency()
    {
        var cache = new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions()));
        var challenges = new DistributedCacheChallenge(cache);
        var initial = new DefaultHttpContext();
        await challenges.Put(initial, new { challenge = "test" }, "", CancellationToken.None);
        var cookie = initial.Response.Headers.SetCookie.ToString().Split(';')[0];
        var calls = Enumerable.Range(0, 16).Select(async _ =>
        {
            var context = new DefaultHttpContext();
            context.Request.Headers.Cookie = cookie;
            return await challenges.Take(context, CancellationToken.None);
        });
        Assert.Single(await Task.WhenAll(calls), result => result is not null);
    }
}
