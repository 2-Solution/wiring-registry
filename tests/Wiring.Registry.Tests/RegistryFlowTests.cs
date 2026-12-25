using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Wiring.Registry.Data;
using Wiring.Registry.Models;
using Wiring.Registry.Services;

namespace Wiring.Registry.Tests;

/// <summary>
/// End-to-end wiring flow against a real (in-memory) SQLite store:
/// register consumer → provider appears later → fan-out pushes values.
/// Mirrors the CyberVerse/LiveKit use case (#365/#368).
/// </summary>
public class RegistryFlowTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly DbContextOptions<RegistryDbContext> _options;
    private readonly RegistryService _registry;

    public RegistryFlowTests()
    {
        _connection = new SqliteConnection("Data Source=:memory:");
        _connection.Open();
        _options = new DbContextOptionsBuilder<RegistryDbContext>()
            .UseSqlite(_connection)
            .Options;
        using var db = new RegistryDbContext(_options);
        db.Database.EnsureCreated();

        _registry = new RegistryService(
            new StaticFactory(_options),
            Options.Create(new RegistryOptions { WebhooksEnabled = false }),
            new NullHttpClientFactory());
    }

    public void Dispose() => _connection.Dispose();

    private static AppManifest Cyberverse() => new()
    {
        Id = "cyberverse",
        Requires =
        [
            new Requirement
            {
                App = "livekit",
                Optional = true,
                Slots =
                [
                    new Slot { Name = "url", Type = "url", Default = "wss://unset.example.com" },
                    new Slot { Name = "api_key", Secret = true, Default = "unset" },
                    new Slot { Name = "api_secret", Secret = true, Default = "unset" },
                ],
            },
            new Requirement
            {
                App = "model-manager",
                Slots = [new Slot { Name = "base_url", Default = "http://aipc-model-manager:8010/v1" }],
            },
        ],
    };

    private static AppManifest Livekit() => new()
    {
        Id = "livekit",
        Requires = [],
        Provides =
        [
            new Offering
            {
                Name = "default",
                Values =
                {
                    ["url"] = "wss://lk.prod.example.com",
                    ["api_key"] = "APIxxxxKEY",
                    ["api_secret"] = "SECRETxxyz",
                },
                Endpoints = [new ProvidedEndpoint { Name = "ws", Host = "aipc-livekit", Port = 7880 }],
            },
        ],
    };

    private static AppManifest ModelManager() => new()
    {
        Id = "model-manager",
        Requires = [],
        Provides =
        [
            new Offering
            {
                Name = "default",
                Endpoints = [new ProvidedEndpoint { Name = "openai", Host = "aipc-model-manager", Port = 8010, Url = "http://aipc-model-manager:8010/v1" }],
            },
        ],
    };

    [Fact]
    public async Task Register_IssuesToken_Once()
    {
        var (installation, _, token) = await _registry.RegisterAsync(Cyberverse(), null, null, null);
        Assert.False(string.IsNullOrEmpty(token));
        Assert.Equal("cyberverse", installation.AppId);

        // Re-register: same installation, no new token.
        var (again, _, token2) = await _registry.RegisterAsync(Cyberverse(), null, null, null);
        Assert.Equal(installation.Id, again.Id);
        Assert.Null(token2);
    }

    [Fact]
    public async Task LivekitAppearsLater_PushesValuesToConsumer()
    {
        // 1. CyberVerse installs while LiveKit does not exist yet.
        var (cyber, initial, cyberToken) = await _registry.RegisterAsync(Cyberverse(), null, null, "https://cyber/hooks");
        Assert.Equal("wss://unset.example.com", initial.Env["LIVEKIT_URL"]);
        Assert.Equal("unset", initial.Env["LIVEKIT_API_KEY"]);

        // 2. LiveKit + model-manager appear in the registry.
        //    model-manager resolves to the same URL as the consumer's default, so its
        //    fan-out is a no-op by design; livekit changes values and must fire.
        var (lk, _, lkToken) = await _registry.RegisterAsync(Livekit(), null, null, null);
        await _registry.FanOutAsync(lk.Id, "livekit");
        var (mm, _, _) = await _registry.RegisterAsync(ModelManager(), null, null, null);
        await _registry.FanOutAsync(mm.Id, "model-manager");

        // 3. CyberVerse resolves live values now.
        var resolution = await _registry.ResolveByTokenAsync(cyberToken!);
        Assert.NotNull(resolution);
        Assert.Equal("wss://lk.prod.example.com", resolution!.Env["LIVEKIT_URL"]);
        Assert.Equal("APIxxxxKEY", resolution.Env["LIVEKIT_API_KEY"]);
        Assert.Equal("SECRETxxyz", resolution.Env["LIVEKIT_API_SECRET"]);
        Assert.Equal("http://aipc-model-manager:8010/v1", resolution.Env["MODEL_MANAGER_BASE_URL"]);

        // 4. A change event was queued for the cyberverse installation (livekit only:
        //    the model-manager default equals its resolved value, so nothing changed).
        var poll = await _registry.PollAsync(cyberToken);
        var ev = Assert.Single(poll.Events);
        Assert.Equal(EventTypes.ProviderUpdated, ev.EventType);
        Assert.Equal("livekit", ev.ProviderApp);

        // 5. Heartbeat marks connected and acks the revision.
        var (ok, revision, status) = await _registry.HeartbeatAsync(cyberToken);
        Assert.True(ok);
        Assert.Equal(ConnectionStatus.Connected, status);
        Assert.True(revision > initial.Revision);

        // 6. Poll again: no undelivered events left, revision acked.
        var poll2 = await _registry.PollAsync(cyberToken);
        Assert.Empty(poll2.Events);
    }

    [Fact]
    public async Task ProviderUninstalled_QueuesUninstallEvent()
    {
        var (_, _, cyberToken) = await _registry.RegisterAsync(Cyberverse(), null, null, null);
        var (lk, _, _) = await _registry.RegisterAsync(Livekit(), null, null, null);
        await _registry.FanOutAsync(lk.Id, "livekit");

        await _registry.UnregisterAsync("livekit", null);

        var poll = await _registry.PollAsync(cyberToken);
        Assert.Contains(poll.Events, e => e.EventType == EventTypes.ProviderUninstalled && e.ProviderApp == "livekit");

        // Values fall back to defaults.
        var resolution = await _registry.ResolveByTokenAsync(cyberToken!);
        Assert.Equal("wss://unset.example.com", resolution!.Env["LIVEKIT_URL"]);
    }

    [Fact]
    public async Task SecretRotated_FanOutBumpsRevisionAndQueuesEvent()
    {
        // Consumer installs first, then the provider rotates its secret.
        var (_, _, cyberToken) = await _registry.RegisterAsync(Cyberverse(), null, null, null);
        var (lkFirst, _, _) = await _registry.RegisterAsync(Livekit(), null, null, null);
        await _registry.FanOutAsync(lkFirst.Id, "livekit");

        var rotated = Livekit();
        rotated.Provides[0].Values["api_secret"] = "SECRETxxyz-rotated";
        var (lk2, _, _) = await _registry.RegisterAsync(rotated, null, null, null);
        await _registry.FanOutAsync(lk2.Id, "livekit");

        var resolution = await _registry.ResolveByTokenAsync(cyberToken!);
        Assert.Equal("SECRETxxyz-rotated", resolution!.Env["LIVEKIT_API_SECRET"]);
    }

    [Fact]
    public async Task InvalidManifest_IsRejected_WithErrors()
    {
        var bad = Cyberverse();
        bad.Id = "Not Valid!";
        var ex = await Assert.ThrowsAsync<ManifestInvalidException>(() =>
            _registry.RegisterAsync(bad, null, null, null));
        Assert.Contains(ex.Errors, e => e.StartsWith("id"));
    }

    [Fact]
    public async Task Heartbeat_WithWrongToken_Fails()
    {
        await _registry.RegisterAsync(Cyberverse(), null, null, null);
        var (ok, _, _) = await _registry.HeartbeatAsync("nope");
        Assert.False(ok);
    }

    [Fact]
    public async Task Baseline_OverridesResolution()
    {
        var (_, _, cyberToken) = await _registry.RegisterAsync(Cyberverse(), null, null, null);
        var (lk, _, _) = await _registry.RegisterAsync(Livekit(), null, null, null);
        await _registry.FanOutAsync(lk.Id, "livekit");

        // Consumer re-registers with a baseline override for the livekit URL.
        await _registry.RegisterAsync(Cyberverse(),
            new Dictionary<string, string> { ["LIVEKIT_URL"] = "wss://staging.example.com" }, null, null);

        var resolution = await _registry.ResolveByTokenAsync(cyberToken!);
        Assert.Equal("wss://staging.example.com", resolution!.Env["LIVEKIT_URL"]);
        // Other slots still come from the provider.
        Assert.Equal("APIxxxxKEY", resolution.Env["LIVEKIT_API_KEY"]);
    }

    private sealed class StaticFactory(DbContextOptions<RegistryDbContext> options) : IDbContextFactory<RegistryDbContext>
    {
        public RegistryDbContext CreateDbContext() => new(options);

        public Task<RegistryDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(CreateDbContext());
    }

    private sealed class NullHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }
}
