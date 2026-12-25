using System.Text.Json;
using System.Text.Json.Serialization;

namespace Wiring.Registry.Models;

/// <summary>
/// What a single wiring slot contributes. A slot of an app that <c>requires</c> a
/// service is one entry per environment variable / config value the app reads.
/// </summary>
public sealed class Slot
{
    /// <summary>Slot name, e.g. <c>url</c>, <c>api_key</c>, <c>asr_url</c>.</summary>
    public required string Name { get; set; }

    /// <summary>Value type: <c>string</c> (default), <c>number</c>, <c>bool</c>, <c>url</c>.</summary>
    public string Type { get; set; } = "string";

    /// <summary>If true the app cannot start without a resolved value and no default.</summary>
    public bool Required { get; set; }

    /// <summary>Used when the providing app is absent or does not supply this slot.</summary>
    public string? Default { get; set; }

    /// <summary>True for credentials: the registry never returns them in listings and masks them in logs.</summary>
    public bool Secret { get; set; }

    /// <summary>Static value supplied by the consumer at registration time (wins over everything).</summary>
    public string? Static { get; set; }

    /// <summary>
    /// If set, the value is looked up from the provider's <c>provides.values</c> map
    /// instead of the slot with the same name (e.g. slot <c>url</c> reading the
    /// provider's <c>ws_url</c>).
    /// </summary>
    public string? Source { get; set; }
}

/// <summary>A service the app needs from another app / the platform.</summary>
public sealed class Requirement
{
    /// <summary>Provider app id (store catalog id), e.g. <c>livekit</c>, <c>model-manager</c>.</summary>
    public required string App { get; set; }

    /// <summary>
    /// Optional: this requirement consumes one named offering of the provider
    /// (provider's <c>provides.services[].name</c>). Enables multi-provider apps.
    /// </summary>
    public string? Service { get; set; }

    /// <summary>True when the app must keep working (with placeholders/defaults) if the provider is absent.</summary>
    public bool Optional { get; set; } = true;

    /// <summary>Human readable hint, e.g. what the app degrades to without this provider.</summary>
    public string? Description { get; set; }

    /// <summary>Slots resolved for this requirement.</summary>
    public List<Slot> Slots { get; set; } = [];
}

/// <summary>An endpoint the app exposes to other apps.</summary>
public sealed class ProvidedEndpoint
{
    public required string Name { get; set; }

    /// <summary>Host on the compose network, e.g. <c>aipc-speaches</c>.</summary>
    public string? Host { get; set; }

    public int? Port { get; set; }

    /// <summary>Public HTTPS URL template; <c>{PUBLIC_HOST}</c> is substituted at registration time.</summary>
    public string? Url { get; set; }

    /// <summary><c>none</c> (default), <c>apikey</c>, <c>bearer</c>, <c>basic</c>, <c>oidc</c>.</summary>
    public string Auth { get; set; } = "none";
}

/// <summary>
/// A named offering of an app. Defaults to a single unnamed offering
/// (<see cref="Name"/> == "default"), so multi-offering apps (e.g. several LiveKit rooms)
/// stay backwards compatible with the flat form.
/// </summary>
public sealed class Offering
{
    public string Name { get; set; } = "default";

    public string? Description { get; set; }

    /// <summary>Static values published to consumers (URLs, well-known non-secret settings).</summary>
    public Dictionary<string, string> Values { get; set; } = [];

    /// <summary>Environment variable pairs consumers can write verbatim into their .env (already substituted).</summary>
    public Dictionary<string, string> Env { get; set; } = [];

    public List<ProvidedEndpoint> Endpoints { get; set; } = [];
}

/// <summary>
/// The standardized wiring manifest of one store app. Serialized with the same
/// casing as the JSON schema in README.md.
/// </summary>
public sealed class AppManifest
{
    /// <summary>Unique app id, normally the store catalog id, e.g. <c>cyberverse</c>.</summary>
    public required string Id { get; set; }

    public string? DisplayName { get; set; }

    /// <summary>Version of the manifest document, currently <c>wiring-app/1</c>.</summary>
    public string Format { get; set; } = "wiring-app/1";

    public List<Requirement> Requires { get; set; } = [];

    public List<Offering> Provides { get; set; } = [];
}

/// <summary>
/// Accepts both the exact JSON casing (<c>api_key</c>, <c>base_url</c>) used in the
/// README schema and PascalCase / camelCase, because store manifests are hand-written.
/// </summary>
internal sealed class SnakeCaseNamingPolicy : JsonNamingPolicy
{
    public static readonly SnakeCaseNamingPolicy Instance = new();

    public override string ConvertName(string name)
    {
        if (string.IsNullOrEmpty(name)) return name;
        var sb = new System.Text.StringBuilder(name.Length + 4);
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (char.IsUpper(c))
            {
                if (i > 0) sb.Append('_');
                sb.Append(char.ToLowerInvariant(c));
            }
            else
            {
                sb.Append(c);
            }
        }
        return sb.ToString();
    }
}

/// <summary>Shared JSON options for manifests (snake_case, case-insensitive reads).</summary>
public static class ManifestJson
{
    public static readonly JsonSerializerOptions Read = new()
    {
        PropertyNamingPolicy = SnakeCaseNamingPolicy.Instance,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static readonly JsonSerializerOptions Write = new()
    {
        PropertyNamingPolicy = SnakeCaseNamingPolicy.Instance,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
}