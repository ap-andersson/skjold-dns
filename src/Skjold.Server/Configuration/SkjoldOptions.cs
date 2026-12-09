namespace Skjold.Server.Configuration;

/// <summary>
/// Startup options from appsettings / environment (prefix Skjold__, e.g. Skjold__Dns__Port=53).
/// InstanceName and DefaultUpstreams are only used to initialize a fresh database; after that they are
/// managed through the API. Joining a group happens in the UI (or POST /api/join).
/// </summary>
public sealed class SkjoldOptions
{
    public const string Section = "Skjold";

    public string DataDir { get; set; } = "data";
    public DnsOptions Dns { get; set; } = new();

    public string? InstanceName { get; set; }
    public string[]? DefaultUpstreams { get; set; }

    /// <summary>Add the default adlist on a fresh primary.</summary>
    public bool SeedDefaultAdlists { get; set; } = true;

    /// <summary>Sets the admin password at start if none is set yet (scripted installs; avoids the first-run screen).</summary>
    public string? AdminPassword { get; set; }

    /// <summary>Clears the admin password at start, so the first-run screen comes back. Remove it again afterwards.</summary>
    public bool ResetAdminPassword { get; set; }

    /// <summary>Download adlists automatically. Turned off in some tests.</summary>
    public bool AutoUpdateAdlists { get; set; } = true;

    public sealed class DnsOptions
    {
        public bool Enabled { get; set; } = true;
        public string Address { get; set; } = "::";
        public int Port { get; set; } = 53;
    }
}
