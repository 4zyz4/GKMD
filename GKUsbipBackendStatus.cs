namespace GKMD;

/// <summary>The state of the platform's USB/IP transport, as reported by
/// <see cref="GKContext.GetUsbipBackendStatus"/>. A pure read: querying it
/// needs neither elevation nor any change to the machine.</summary>
public sealed class GKUsbipBackendStatus
{
    /// <summary>True when the host controller's device interface is present
    /// and answering.</summary>
    public bool IsAvailable { get; init; }

    /// <summary>The transport in use: <c>usbip-win2</c> on Windows,
    /// <c>vhci_hcd</c> on Linux.</summary>
    public string Transport { get; init; } = "";

    /// <summary>The request layout the installed driver speaks
    /// (<c>0.9.8.1</c>, <c>0.9.8.0</c>, <c>0.9.7.x</c>), or
    /// <c>in-kernel</c> on Linux. Null when no host controller answers.</summary>
    public string? Abi { get; init; }

    /// <summary>The installed driver package's <c>DriverVer</c> (date and
    /// version), or null when it cannot be read.</summary>
    public string? PackageVersion { get; init; }

    /// <summary>True when the host controller runs the pinned usbip-win2
    /// package this build carries. Always true on Linux, which has no
    /// versioned package.</summary>
    public bool IsPinnedPackage { get; init; }

    /// <summary>True when a supported older usbip-win2 is installed and
    /// <see cref="GKContext.UpgradeUsbipBackend"/> would move it to the
    /// pinned release. False when no upgrade is needed or possible. An older
    /// transport stays usable; the upgrade is optional and only enables the
    /// pinned driver and its root-hub filter.</summary>
    public bool NeedsUpgrade { get; init; }

    /// <summary>True when an install or upgrade already ran this boot and
    /// Windows needs a restart before the new image is used.</summary>
    public bool NeedsReboot { get; init; }

    /// <summary>Where the root-hub filter stands. <see cref="GKUsbipFilterState.None"/>
    /// on Linux and on machines without the filter.</summary>
    public GKUsbipFilterState FilterState { get; init; }

    /// <summary>The filter image the service loads, or null when none is
    /// deployed.</summary>
    public string? FilterImagePath { get; init; }
}

/// <summary>State of usbip-win2's root-hub filter on GKMD's own host
/// controller.</summary>
public enum GKUsbipFilterState
{
    /// <summary>No usbip filter is present or needed.</summary>
    None,
    /// <summary>A usbip filter (GKMD's or usbip-win2's own) is loaded on the
    /// root hub.</summary>
    Loaded,
    /// <summary>The filter is listed in the root hub's <c>UpperFilters</c>
    /// and loads at the hub's next start, because devices are attached or the
    /// hub was not restarted this session.</summary>
    Waiting,
    /// <summary>The filter cannot run here: the host controller is another
    /// usbip-win2 release, or the service is marked for deletion.</summary>
    Unavailable,
    /// <summary>The pinned filter failed to start on the hub and is not
    /// added again until a later pin.</summary>
    Failed,
}
