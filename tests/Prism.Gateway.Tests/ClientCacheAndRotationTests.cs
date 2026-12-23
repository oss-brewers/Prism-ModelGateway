using System.Collections.Concurrent;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Prism.Gateway.Hosting;
using Prism.Gateway.Pipeline;
using Prism.Gateway.Testing;

namespace Prism.Gateway.Tests;

/// <summary>A secret provider whose answers a test controls and whose reads it counts, by reference name.</summary>
internal sealed class ControlledSecrets : ISecretProvider
{
    private readonly ConcurrentDictionary<string, int> _reads = new(StringComparer.Ordinal);

    public Func<SecretReference, SecretValue> Answer { get; set; } = r => new SecretValue($"value-of-{r.Name}", "1");

    public int FailNext { get; set; }

    public int Reads(string name) => _reads.GetValueOrDefault(name);

    public int TotalReads => _reads.Values.Sum();

    public ValueTask<SecretValue> GetAsync(SecretReference reference, string? tenant, CancellationToken ct)
    {
        _reads.AddOrUpdate(reference.Name, 1, (_, n) => n + 1);
        if (FailNext > 0)
        {
            FailNext--;
            throw new InvalidOperationException("the vault is not reachable");
        }

        return ValueTask.FromResult(Answer(reference));
    }
}

/// <summary>GW-API-4: the cache of provider pipelines (design 03, section 4).</summary>
[Trait("Category", "Component")]
public sealed class ClientCacheTests
{
    private static GatewayTestHost.Builder Host(ControlledSecrets? secrets = null)
    {
        var builder = GatewayTestHost.Create()
            .WithModel("chat-1", new ScriptedResponse { Text = "ok", Repeat = true })
            .WithModel("chat-2", new ScriptedResponse { Text = "ok", Repeat = true });
        return secrets is null ? builder : builder.WithSetting("Connections:scripted:Credential", "k").WithServices(s => s.AddSingleton<ISecretProvider>(secrets));
    }

    private static ModelClientCache Cache(GatewayTestHost host) => host.Services.GetRequiredService<ModelClientCache>();

    [Fact]
    public async Task A_second_request_reuses_the_entry()
    {
        await using var host = await Host().BuildAsync();
        await (await host.ChatAsync("chat-1")).GetResponseAsync("1");
        await (await host.ChatAsync("chat-1")).GetResponseAsync("2");

        host.Provider.Creates.Should().Be(1);
        Cache(host).Count.Should().Be(1);
    }

    [Fact]
    public async Task Concurrent_first_requests_build_once()
    {
        await using var host = await Host().BuildAsync();

        await Task.WhenAll(Enumerable.Range(0, 32).Select(async i => await (await host.ChatAsync("chat-1")).GetResponseAsync($"{i}")));

        host.Provider.Creates.Should().Be(1);
        Cache(host).Builds.Should().Be(1);
    }

    [Fact]
    public async Task A_failed_build_is_not_cached_and_is_retried_by_the_next_request()
    {
        var secrets = new ControlledSecrets { FailNext = 1 };
        await using var host = await Host(secrets).BuildAsync();

        // Getting a client prepares its pipeline, so the build fails there.
        await host.Invoking(h => h.ChatAsync("chat-1").AsTask()).Should().ThrowAsync<GatewayUnavailableException>();
        Cache(host).Count.Should().Be(0, "a failed build leaves no entry");
        (await (await host.ChatAsync("chat-1")).GetResponseAsync("2")).Text.Should().Be("ok");

        secrets.Reads("k").Should().Be(2);
        host.Provider.Creates.Should().Be(1);
    }

    [Fact]
    public async Task An_idle_entry_expires()
    {
        await using var host = await Host().WithSetting("Tenancy:ClientIdleExpiry", "00:10:00").BuildAsync();
        await (await host.ChatAsync("chat-1")).GetResponseAsync("1");

        host.Time.Advance(TimeSpan.FromMinutes(9));
        Cache(host).Sweep();
        Cache(host).Count.Should().Be(1, "used within the idle expiry");
        host.Time.Advance(TimeSpan.FromMinutes(2));
        Cache(host).Sweep();
        Cache(host).Count.Should().Be(0);
    }

    [Fact]
    public async Task Past_the_maximum_count_the_entry_used_longest_ago_goes()
    {
        await using var host = await Host().WithSetting("Tenancy:MaxCachedClients", "1").BuildAsync();
        await (await host.ChatAsync("chat-1")).GetResponseAsync("1");
        host.Time.Advance(TimeSpan.FromSeconds(1));
        await (await host.ChatAsync("chat-2")).GetResponseAsync("2");

        Cache(host).Sweep();

        Cache(host).Keys.Should().ContainSingle().Which.Model.Should().Be("chat-2");
    }

    [Fact]
    public async Task A_change_of_the_tenants_settings_retires_its_entries()
    {
        await using var host = await Host().Grant().BuildAsync();
        await (await host.ChatAsync("chat-1")).GetResponseAsync("1");

        await host.Administration.UpdateSettingsAsync(GatewayTestHost.Operator, host.Tenant, new TenantModelSettings { CaptureContent = false }, 0, default);
        Cache(host).Keys.Should().BeEmpty();
        await (await host.ChatAsync("chat-1")).GetResponseAsync("2");

        Cache(host).Keys.Should().ContainSingle().Which.SettingsVersion.Should().Be(1);
        host.Provider.Creates.Should().Be(2);
    }

    [Fact]
    public async Task A_credential_at_its_maximum_age_is_fetched_again_and_a_new_version_builds_a_new_entry()
    {
        var secrets = new ControlledSecrets();
        await using var host = await Host(secrets).WithSetting("Secrets:MaxAge", "00:01:00").BuildAsync();
        await (await host.ChatAsync("chat-1")).GetResponseAsync("1");

        secrets.Answer = _ => new SecretValue("rotated", "2");
        host.Time.Advance(TimeSpan.FromMinutes(2));
        await (await host.ChatAsync("chat-1")).GetResponseAsync("2");

        host.Provider.Creates.Should().Be(2);
        Cache(host).Count.Should().Be(1);
    }

    [Fact]
    public async Task A_stream_in_flight_keeps_its_client_after_eviction()
    {
        await using var host = await Host().BuildAsync();
        var stream = new ObservableStreamClient(3);
        host.Provider.SetChatClient("chat-1", stream);
        var chat = await host.ChatAsync("chat-1");
        await using var updates = chat.GetStreamingResponseAsync("x").GetAsyncEnumerator();
        (await updates.MoveNextAsync()).Should().BeTrue();

        Cache(host).EvictTenant(host.Tenant);
        Cache(host).Count.Should().Be(0);
        stream.Gate.SetResult(true);
        var rest = new List<string>();
        while (await updates.MoveNextAsync())
        {
            if (updates.Current.Text.Length > 0)
            {
                rest.Add(updates.Current.Text); // the gateway's last update carries only the usage
            }
        }

        rest.Should().Equal("u1 ", "u2 ");
        stream.Cancelled.Should().BeFalse("eviction does not cut a stream that holds its client");
    }

    [Fact]
    public async Task A_retired_entry_is_disposed_only_when_its_last_lease_ends()
    {
        await using var host = await Host().BuildAsync();
        var cache = Cache(host);
        var settings = await host.Services.GetRequiredService<Tenancy.TenantSettingsProvider>().GetAsync(host.Tenant, default);
        var resolved = await host.Services.GetRequiredService<Resolution.RouteResolver>()
            .ResolveAsync(settings, new ModelRef("scripted", "chat-1"), [], ModelKind.Chat, ModelCapabilities.None, default);
        var lease = await cache.AcquireChatAsync(host.Tenant, settings, resolved[0], default);

        cache.Evict(lease.Key);
        lease.Entry.IsDisposed.Should().BeFalse("a call still holds it");
        lease.Dispose();
        lease.Entry.IsDisposed.Should().BeTrue();
    }

    [Fact]
    public async Task The_providers_factory_is_called_by_the_cache_alone()
    {
        await using var host = await Host().BuildAsync();
        for (var i = 0; i < 3; i++)
        {
            await (await host.ChatAsync("chat-1")).GetResponseAsync($"{i}");
            await (await host.ChatAsync("chat-2")).GetResponseAsync($"{i}");
        }

        _ = await host.ChatAsync("chat-1");
        host.Provider.Creates.Should().Be(Cache(host).Builds).And.Be(2);
    }
}

/// <summary>GW-SEC-2: a credential rotates with no restart (design 06, section 6).</summary>
[Trait("Category", "Component")]
public sealed class SecretRotationTests
{
    private static GatewayTestHost.Builder Host(ControlledSecrets secrets, params ScriptedResponse[] script) =>
        GatewayTestHost.Create()
            .WithModel("chat-1", script.Length == 0 ? [new ScriptedResponse { Text = "ok", Repeat = true }] : script)
            .WithSetting("Connections:scripted:Credential", "k")
            .WithSetting("Secrets:MaxAge", "00:05:00")
            .WithServices(s => s.AddSingleton<ISecretProvider>(secrets));

    [Fact]
    public async Task A_rotated_credential_is_used_within_the_maximum_age_with_no_restart()
    {
        var secrets = new ControlledSecrets { Answer = _ => new SecretValue("old-key-000000", "1") };
        await using var host = await Host(secrets).BuildAsync();
        await (await host.ChatAsync("chat-1")).GetResponseAsync("1");

        secrets.Answer = _ => new SecretValue("new-key-111111", "2");
        host.Time.Advance(TimeSpan.FromMinutes(4));
        await (await host.ChatAsync("chat-1")).GetResponseAsync("2");
        host.Provider.Contexts[^1].Credential!.Reveal().Should().Be("old-key-000000", "within the maximum age the cached credential is used");

        host.Time.Advance(TimeSpan.FromMinutes(2));
        await (await host.ChatAsync("chat-1")).GetResponseAsync("3");
        host.Provider.Contexts[^1].Credential!.Reveal().Should().Be("new-key-111111");
    }

    [Fact]
    public async Task An_unchanged_version_keeps_the_providers_client()
    {
        var secrets = new ControlledSecrets { Answer = _ => new SecretValue("same-key-222222", "7") };
        await using var host = await Host(secrets).BuildAsync();
        await (await host.ChatAsync("chat-1")).GetResponseAsync("1");

        host.Time.Advance(TimeSpan.FromMinutes(6));
        await (await host.ChatAsync("chat-1")).GetResponseAsync("2");

        secrets.Reads("k").Should().Be(2, "the credential was fetched again at its maximum age");
        host.Provider.Creates.Should().Be(1, "its version did not change, so the client was kept");
    }

    [Fact]
    public async Task A_refused_credential_removes_the_entry_and_the_next_request_fetches_again()
    {
        var secrets = new ControlledSecrets();
        await using var host = await Host(secrets, ScriptedResponse.Failing(new ModelAuthenticationException("401")), ScriptedResponse.WithText("ok")).BuildAsync();

        await (await host.ChatAsync("chat-1")).Invoking(c => c.GetResponseAsync("1")).Should().ThrowAsync<ModelAuthenticationException>();
        host.Services.GetRequiredService<ModelClientCache>().Count.Should().Be(0);
        (await (await host.ChatAsync("chat-1")).GetResponseAsync("2")).Text.Should().Be("ok");

        secrets.Reads("k").Should().Be(2);
        host.Provider.Creates.Should().Be(2);
    }

    [Fact]
    public async Task No_secret_is_fetched_at_start_up_or_for_an_unused_connection()
    {
        var secrets = new ControlledSecrets();
        await using var host = await Host(secrets)
            .WithSetting("Connections:other:Provider", "scripted").WithSetting("Connections:other:Credential", "k-other").BuildAsync();

        secrets.TotalReads.Should().Be(0, "nothing is fetched at start-up");
        await (await host.ChatAsync("chat-1")).GetResponseAsync("1");

        secrets.Reads("k").Should().Be(1);
        secrets.Reads("k-other").Should().Be(0, "a connection no call used is never read");
    }
}
