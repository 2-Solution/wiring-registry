using Wiring.Registry.Models;
using Wiring.Registry.Services;

namespace Wiring.Registry.Tests;

public class ValueResolverTests
{
    private static Installation Consumer(Action<Requirement> configure)
    {
        var req = new Requirement { App = "livekit", Optional = true };
        configure(req);
        return new Installation
        {
            Id = Guid.NewGuid(),
            AppId = "cyberverse",
            Manifest = new AppManifest
            {
                Id = "cyberverse",
                Requires = [req],
            },
            ApiToken = "t",
        };
    }

    private static ProviderView Livekit(params (string Key, string Value)[] values) => new(
        Guid.NewGuid(), "livekit",
        new AppManifest
        {
            Id = "livekit",
            Provides =
            [
                new Offering
                {
                    Name = "default",
                    Values = values.ToDictionary(v => v.Key, v => v.Value),
                    Endpoints = [new ProvidedEndpoint { Name = "ws", Host = "aipc-livekit", Port = 7880, Url = "wss://livekit.example.com" }],
                },
            ],
        },
        [],
        values.ToDictionary(v => v.Key, v => v.Value));

    [Fact]
    public void ProviderAbsent_FallsBackToDefaults_RequirementStaysComplete()
    {
        var consumer = Consumer(r =>
        {
            r.Optional = true;
            r.Slots =
            [
                new Slot { Name = "url", Type = "url", Required = true, Default = "wss://unset.example.com" },
                new Slot { Name = "api_key", Secret = true, Required = true, Default = "unset" },
            ];
        });

        var resolution = ValueResolver.Resolve(consumer, []);

        var req = Assert.Single(resolution.Requirements);
        Assert.False(req.ProviderInstalled);
        Assert.True(req.Complete); // optional requirement: placeholders keep the app alive
        Assert.Equal("wss://unset.example.com", resolution.Env["LIVEKIT_URL"]);
        Assert.Equal("unset", resolution.Env["LIVEKIT_API_KEY"]);
        Assert.All(req.Slots, s => Assert.True(s.IsDefault));
    }

    [Fact]
    public void ProviderPresent_ResolvesFromOfferingValues()
    {
        var consumer = Consumer(r =>
        {
            r.Optional = false;
            r.Slots =
            [
                new Slot { Name = "url", Type = "url", Required = true },
                new Slot { Name = "api_key", Secret = true, Required = true },
                new Slot { Name = "api_secret", Secret = true, Required = true },
            ];
        });

        var resolution = ValueResolver.Resolve(consumer,
            [Livekit(("url", "wss://lk.prod.example.com"), ("api_key", "AKabc"), ("api_secret", "SKxyz"))]);

        var req = Assert.Single(resolution.Requirements);
        Assert.True(req.ProviderInstalled);
        Assert.True(req.Complete);
        Assert.Equal("wss://lk.prod.example.com", resolution.Env["LIVEKIT_URL"]);
        Assert.Equal("AKabc", resolution.Env["LIVEKIT_API_KEY"]);
        Assert.Equal("SKxyz", resolution.Env["LIVEKIT_API_SECRET"]);
        Assert.All(req.Slots, s =>
        {
            Assert.Equal(SlotStatus.Ok, s.Status);
            Assert.False(s.IsDefault);
        });
    }

    [Fact]
    public void StaticValue_WinsOverProvider()
    {
        var consumer = Consumer(r => r.Slots = [new Slot { Name = "url", Required = true, Static = "wss://override" }]);
        var resolution = ValueResolver.Resolve(consumer, [Livekit(("url", "wss://provider"))]);
        Assert.Equal("wss://override", resolution.Env["LIVEKIT_URL"]);
    }

    [Fact]
    public void Baseline_WinsOverProvider_DefaultsLose()
    {
        var consumer = Consumer(r => r.Slots = [new Slot { Name = "url", Required = true, Default = "wss://default" }]);
        consumer.Baseline["LIVEKIT_URL"] = "wss://from-baseline";
        var resolution = ValueResolver.Resolve(consumer, [Livekit(("url", "wss://provider"))]);
        Assert.Equal("wss://from-baseline", resolution.Env["LIVEKIT_URL"]);
    }

    [Fact]
    public void SourceSlot_ReadsRenamedProviderValue()
    {
        var consumer = Consumer(r => r.Slots = [new Slot { Name = "ws_url", Required = true, Source = "ws" }]);
        var resolution = ValueResolver.Resolve(consumer, [Livekit()]);
        // offering has no value "ws" but an endpoint named "ws" with a URL
        Assert.Equal("wss://livekit.example.com", resolution.Env["LIVEKIT_WS_URL"]);
    }

    [Fact]
    public void NamedService_SelectsMatchingOffering()
    {
        var consumer = new Installation
        {
            Id = Guid.NewGuid(),
            AppId = "cyberverse",
            ApiToken = "t",
            Manifest = new AppManifest
            {
                Id = "cyberverse",
                Requires =
                [
                    new Requirement
                    {
                        App = "livekit",
                        Service = "main",
                        Slots = [new Slot { Name = "url", Required = true }],
                    },
                ],
            },
        };
        var provider = new ProviderView(
            Guid.NewGuid(), "livekit",
            new AppManifest
            {
                Id = "livekit",
                Provides =
                [
                    new Offering { Name = "backup", Values = { ["url"] = "wss://backup" } },
                    new Offering { Name = "main", Values = { ["url"] = "wss://main" } },
                ],
            },
            [],
            new Dictionary<string, string>());

        var resolution = ValueResolver.Resolve(consumer, [provider]);
        Assert.Equal("wss://main", resolution.Env["LIVEKIT_MAIN_URL"]);
        Assert.Equal("LIVEKIT_MAIN_URL", ValueResolver.EnvKey("cyberverse",
            consumer.Manifest.Requires[0], "url"));
    }

    [Fact]
    public void ProviderInstalledButSlotMissing_StatusMissing()
    {
        var consumer = Consumer(r => r.Slots = [new Slot { Name = "api_key", Secret = true, Required = true }]);
        var resolution = ValueResolver.Resolve(consumer, [Livekit(("url", "wss://x"))]);
        var slot = Assert.Single(resolution.Requirements[0].Slots);
        Assert.Equal(SlotStatus.Missing, slot.Status);
        Assert.Null(slot.Value);
        Assert.False(resolution.Env.ContainsKey("LIVEKIT_API_KEY"));
    }

    [Fact]
    public void EnvKey_UsesUpperSnakeCase()
    {
        var req = new Requirement { App = "model-manager" };
        Assert.Equal("MODEL_MANAGER_BASE_URL", ValueResolver.EnvKey("cyberverse", req, "base_url"));

        var reqSvc = new Requirement { App = "livekit", Service = "main" };
        Assert.Equal("LIVEKIT_MAIN_API_KEY", ValueResolver.EnvKey("cyberverse", reqSvc, "api_key"));
    }
}
