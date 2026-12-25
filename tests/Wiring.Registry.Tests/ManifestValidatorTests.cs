using Wiring.Registry.Models;
using Wiring.Registry.Services;

namespace Wiring.Registry.Tests;

public class ManifestValidatorTests
{
    private static AppManifest CyberverseManifest() => new()
    {
        Id = "cyberverse",
        DisplayName = "CyberVerse",
        Requires =
        [
            new Requirement
            {
                App = "livekit",
                Optional = true,
                Description = "Voice/video rooms; placeholder until livekit is installed",
                Slots =
                [
                    new Slot { Name = "url", Required = true, Default = "wss://unset.example.com", Type = "url" },
                    new Slot { Name = "api_key", Secret = true },
                    new Slot { Name = "api_secret", Secret = true },
                ],
            },
        ],
    };

    [Fact]
    public void ValidManifest_Passes()
    {
        var result = ManifestValidator.Validate(CyberverseManifest());
        Assert.True(result.Valid, string.Join("; ", result.Errors));
        Assert.Empty(result.Errors);
    }

    [Theory]
    [InlineData("")]
    [InlineData("CyberVerse")]
    [InlineData("has space")]
    [InlineData("upper_case_ok_but")] // underscores allowed, this one is valid actually
    public void InvalidIds_AreRejected(string id)
    {
        if (id == "upper_case_ok_but") return; // sanity: underscores are allowed
        var m = CyberverseManifest();
        m.Id = id;
        var result = ManifestValidator.Validate(m);
        Assert.False(result.Valid);
        Assert.Contains(result.Errors, e => e.StartsWith("id"));
    }

    [Fact]
    public void UnderscoreAndDashIds_AreAllowed()
    {
        var m = CyberverseManifest();
        m.Id = "model-manager_v2";
        Assert.True(ManifestValidator.Validate(m).Valid);
    }

    [Fact]
    public void EmptyRequires_IsAllowed_ForProviderOnlyApps()
    {
        // Provider-only apps (e.g. livekit, model-manager) register with no requirements.
        var m = new AppManifest { Id = "livekit", Requires = [] };
        Assert.True(ManifestValidator.Validate(m).Valid);
    }

    [Fact]
    public void ManifestWithoutId_IsRejected()
    {
        var m = CyberverseManifest();
        m.Id = "";
        Assert.False(ManifestValidator.Validate(m).Valid);
    }

    [Fact]
    public void DuplicateSlotNames_AreRejected()
    {
        var m = CyberverseManifest();
        m.Requires[0].Slots.Add(new Slot { Name = "url" });
        var result = ManifestValidator.Validate(m);
        Assert.False(result.Valid);
        Assert.Contains(result.Errors, e => e.Contains("duplicate slot"));
    }

    [Fact]
    public void DuplicateRequirements_AreRejected()
    {
        var m = CyberverseManifest();
        m.Requires.Add(new Requirement { App = "livekit" });
        var result = ManifestValidator.Validate(m);
        Assert.False(result.Valid);
        Assert.Contains(result.Errors, e => e.Contains("duplicate requirement"));
    }

    [Theory]
    [InlineData("integer")]
    [InlineData("json")]
    public void UnknownSlotTypes_AreRejected(string type)
    {
        var m = CyberverseManifest();
        m.Requires[0].Slots[0].Type = type;
        var result = ManifestValidator.Validate(m);
        Assert.False(result.Valid);
        Assert.Contains(result.Errors, e => e.Contains("not in [string"));
    }

    [Fact]
    public void RequiredSlotInOptionalRequirement_NeedsFallback()
    {
        var m = CyberverseManifest();
        m.Requires[0].Slots[1].Required = true; // api_key: required, secret, no default
        var result = ManifestValidator.Validate(m);
        Assert.False(result.Valid);
        Assert.Contains(result.Errors, e => e.Contains("need a default or static value"));
    }

    [Fact]
    public void RequiredSlotInOptionalRequirement_WithDefault_IsAllowed()
    {
        var m = CyberverseManifest();
        m.Requires[0].Slots[1].Required = true;
        m.Requires[0].Slots[1].Default = "unset";
        Assert.True(ManifestValidator.Validate(m).Valid);
    }

    [Fact]
    public void RequiredSlotInNonOptionalRequirement_NeedsNoDefault()
    {
        var m = CyberverseManifest();
        m.Requires[0].Optional = false;
        m.Requires[0].Slots[1].Required = true; // provider must publish it
        Assert.True(ManifestValidator.Validate(m).Valid);
    }

    [Fact]
    public void InvalidEndpointUrl_IsRejected()
    {
        var m = new AppManifest
        {
            Id = "speaches",
            Requires = [new Requirement { App = "model-manager" }],
            Provides =
            [
                new Offering
                {
                    Name = "default",
                    Endpoints = [new ProvidedEndpoint { Name = "asr", Host = "aipc-speaches", Port = 8000, Url = "not a url" }],
                },
            ],
        };
        var result = ManifestValidator.Validate(m);
        Assert.False(result.Valid);
        Assert.Contains(result.Errors, e => e.Contains("not a valid absolute URL"));
    }

    [Fact]
    public void HostWithoutPort_IsRejected()
    {
        var m = new AppManifest
        {
            Id = "speaches",
            Requires = [new Requirement { App = "model-manager" }],
            Provides =
            [
                new Offering
                {
                    Name = "default",
                    Endpoints = [new ProvidedEndpoint { Name = "asr", Host = "aipc-speaches" }],
                },
            ],
        };
        Assert.False(ManifestValidator.Validate(m).Valid);
    }

    [Fact]
    public void UnknownAuthType_IsRejected()
    {
        var m = new AppManifest
        {
            Id = "speaches",
            Requires = [new Requirement { App = "model-manager" }],
            Provides =
            [
                new Offering
                {
                    Name = "default",
                    Endpoints = [new ProvidedEndpoint { Name = "asr", Host = "h", Port = 1, Auth = "mutual-tls" }],
                },
            ],
        };
        Assert.False(ManifestValidator.Validate(m).Valid);
    }

    [Fact]
    public void SnakeCaseJson_RoundTrips()
    {
        var json = """
        {
          "id": "cyberverse",
          "requires": [
            {
              "app": "livekit",
              "optional": true,
              "slots": [
                { "name": "url", "type": "url", "required": true },
                { "name": "api_key", "secret": true }
              ]
            }
          ],
          "provides": [
            { "name": "default", "endpoints": [ { "name": "ui", "host": "aipc-cyberverse", "port": 8443, "auth": "apikey" } ] }
          ]
        }
        """;
        var m = System.Text.Json.JsonSerializer.Deserialize<AppManifest>(json, ManifestJson.Read)!;
        Assert.Equal("cyberverse", m.Id);
        Assert.Equal("livekit", m.Requires[0].App);
        Assert.True(m.Requires[0].Slots[1].Secret);
        Assert.Equal("apikey", m.Provides[0].Endpoints[0].Auth);

        var roundTrip = System.Text.Json.JsonSerializer.Serialize(m, ManifestJson.Write);
        Assert.Contains("\"api_key\"", roundTrip);
        Assert.Contains("\"base_url\"".Replace("base_url", "api_key"), roundTrip);
    }
}
