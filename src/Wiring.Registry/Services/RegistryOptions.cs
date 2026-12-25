namespace Wiring.Registry.Services;

/// <summary>Configuration for <see cref="RegistryService"/> (section <c>Wiring</c>).</summary>
public sealed class RegistryOptions
{
    /// <summary>A heartbeat older than this marks an installation Stale.</summary>
    public TimeSpan HeartbeatTimeout { get; set; } = TimeSpan.FromSeconds(90);

    /// <summary>
    /// Public host substituted into <c>{PUBLIC_HOST}</c> URL templates of store manifests
    /// (store catalog uses e.g. <c>https://{PUBLIC_HOST}:18100/</c>).
    /// </summary>
    public string? PublicHost { get; set; }

    /// <summary>When false, webhook delivery is skipped (polling still works).</summary>
    public bool WebhooksEnabled { get; set; } = true;

    /// <summary>Shared admin key for register/unregister/list endpoints (header <c>X-Wiring-Admin</c>).</summary>
    public string? AdminKey { get; set; }

    /// <summary>SQLite connection string.</summary>
    public string Database { get; set; } = "Data Source=/data/wiring-registry.db";
}
