using System.Text.Json.Serialization;

namespace Wiring.Registry.Models;

/// <summary>Connection state of an installed app.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ConnectionStatus
{
    /// <summary>Manifest registered, no heartbeat yet.</summary>
    Pending,

    /// <summary>Heartbeat seen within the freshness window.</summary>
    Connected,

    /// <summary>No heartbeat within the freshness window.</summary>
    Stale,
}

/// <summary>Why a required slot could not be filled.</summary>
public enum SlotStatus
{
    /// <summary>Resolved from a provider value, a static value or a default.</summary>
    Ok,

    /// <summary>Provider is installed but does not publish this slot (or is not wired yet).</summary>
    Missing,

    /// <summary>Provider app is not installed in the registry.</summary>
    ProviderMissing,

    /// <summary>No value and no default for a required slot.</summary>
    Unresolved,
}

/// <summary>One resolved value for one slot of one requirement.</summary>
public sealed class ResolvedSlot
{
    public required string Name { get; set; }

    /// <summary>Resolved value; for secrets this is the real value (API responses only).</summary>
    public string? Value { get; set; }

    /// <summary>Serialized as lowercase string (<c>ok</c>, <c>missing</c>, <c>provider_missing</c>, <c>unresolved</c>).</summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public required SlotStatus Status { get; set; }

    /// <summary>True when the value did not come from the provider (static or default).</summary>
    public bool IsDefault { get; set; }

    /// <summary>Set when the value is secret.</summary>
    public bool Secret { get; set; }
}

/// <summary>Resolution result for one requirement of one app.</summary>
public sealed class ResolvedRequirement
{
    public required string App { get; set; }

    public string? Service { get; set; }

    /// <summary>Provider installation id when the provider is installed.</summary>
    public string? ProviderInstallationId { get; set; }

    /// <summary>False when the provider app is not installed at all.</summary>
    public bool ProviderInstalled { get; set; }

    /// <summary>True when every required (non-optional) slot resolved, or requirement itself optional.</summary>
    public bool Complete { get; set; }

    public List<ResolvedSlot> Slots { get; set; } = [];
}

/// <summary>Full resolution payload returned to an app at registration or on change.</summary>
public sealed class Resolution
{
    public required string InstallationId { get; set; }

    public required string AppId { get; set; }

    /// <summary>Monotonic revision of this installation's configuration; bumps whenever wiring changes.</summary>
    public long Revision { get; set; }

    public DateTime ResolvedAt { get; set; } = DateTime.UtcNow;

    public List<ResolvedRequirement> Requirements { get; set; } = [];

    /// <summary>
    /// Flattened configuration pairs the consumer writes into its .env / compose env.
    /// Secret values included (this endpoint is authenticated per installation).
    /// </summary>
    public Dictionary<string, string> Env { get; set; } = [];
}

/// <summary>An installed app: manifest + installation-scoped data.</summary>
public sealed class Installation
{
    public Guid Id { get; set; }

    /// <summary>App id from the manifest (store catalog id).</summary>
    public required string AppId { get; set; }

    /// <summary>Human label for this instance, e.g. <c>cyberverse@prod</c>.</summary>
    public string? Instance { get; set; }

    public AppManifest Manifest { get; set; } = null!;

    /// <summary>Baseline values supplied at registration (already substituted templates etc.).</summary>
    public Dictionary<string, string> Baseline { get; set; } = [];

    /// <summary>Token the app uses for webhook/poll/heartbeat calls.</summary>
    public required string ApiToken { get; set; }

    public string? WebhookUrl { get; set; }

    public ConnectionStatus Status { get; set; } = ConnectionStatus.Pending;

    public DateTime? LastHeartbeatUtc { get; set; }

    /// <summary>Last revision the app acknowledged (via heartbeat or ack).</summary>
    public long AckedRevision { get; set; }

    /// <summary>Bumped whenever this installation's resolved configuration changes.</summary>
    public long Revision { get; set; }

    public DateTime RegisteredUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>Subscription of one app installation to changes of another app.</summary>
public sealed class Subscription
{
    public Guid Id { get; set; }

    /// <summary>Subscriber installation.</summary>
    public Guid SubscriberId { get; set; }

    public Installation? Subscriber { get; set; }

    /// <summary>App id the subscriber depends on.</summary>
    public required string ProviderApp { get; set; }

    /// <summary>Optional named service of the provider.</summary>
    public string? Service { get; set; }

    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>Change event types pushed to / polled by apps.</summary>
public static class EventTypes
{
    /// <summary>A required provider (re)appeared or changed values.</summary>
    public const string ProviderUpdated = "provider.updated";

    /// <summary>A provider was uninstalled; consumers fall back to defaults.</summary>
    public const string ProviderUninstalled = "provider.uninstalled";

    /// <summary>A secret was rotated by the provider.</summary>
    public const string SecretRotated = "secret.rotated";

    /// <summary>The consumer's own manifest was re-registered.</summary>
    public const string ManifestUpdated = "manifest.updated";
}

/// <summary>An event queued for one installation.</summary>
public sealed class PendingEvent
{
    public Guid Id { get; set; }

    public Guid InstallationId { get; set; }

    public Installation? Installation { get; set; }

    public Guid? ProviderInstallationId { get; set; }

    public string EventType { get; set; } = EventTypes.ProviderUpdated;

    /// <summary>App id of the provider that changed (null for self events).</summary>
    public string? ProviderApp { get; set; }

    public long Revision { get; set; }

    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;

    public bool Delivered { get; set; }

    public DateTime? DeliveredUtc { get; set; }

    public int DeliveryAttempts { get; set; }
}
