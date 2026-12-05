using System;
using System.Collections.Generic;
using System.Linq;
using GKMD.Internal;

namespace GKMD;

/// <summary>
/// The top-level entry point for the GKMD SDK. Owns the in-process
/// state for one consuming application: loaded profile catalog, allocated
/// controller indices, and the lifecycle of every <see cref="GKController"/>
/// it creates.
///
/// <para><b>Lifecycle:</b> create one <see cref="GKContext"/> at app startup,
/// dispose at shutdown. Disposing the context disposes every controller it
/// owns. Multiple contexts in one process are supported but not encouraged
/// (they share the same controller-index pool).</para>
///
/// <para><b>Backend:</b> every controller is presented through a USB/IP
/// virtual host controller: usbip-win2 on Windows, the in-kernel
/// <c>vhci_hcd</c> on Linux. Both are driven from managed code, so no
/// user-mode driver package or PnP device node is involved.</para>
///
/// <para><b>Admin requirement:</b> Windows requires SeLoadDriverPrivilege
/// (admin) for the one-time USB/IP transport install and for attaching each
/// virtual controller. Linux requires root for the same attach (the vhci
/// sysfs files are root-writable) and for loading <c>vhci_hcd</c>, matching
/// every other virtual-controller library on either platform.</para>
/// </summary>
public sealed class GKContext : IDisposable
{
    private readonly object _lock = new();
    private readonly Dictionary<int, GKController> _controllers = new();
    // Indices claimed by a create that is still attaching. The index must be
    // reserved before the slow USB/IP attach, not inserted after it: two
    // concurrent creates would otherwise both pick the same first free
    // index, register the same busid "1-N", and the later attach fails
    // ST_DEV_BUSY (0xE1020002) -- and its cleanup detaches the winner's
    // device too. Released once the controller is in _controllers or the
    // create threw.
    private readonly HashSet<int> _reservedIndices = new();
    private readonly List<GKProfile> _profiles = new();
    private readonly Dictionary<string, GKProfile> _profilesById = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    /// <summary>Create a new SDK context. Loading profiles and creating
    /// controllers are separate steps; this constructor only allocates the
    /// in-process state.</summary>
    public GKContext()
    {
    }

    // ════════════════════════════════════════════════════════════════════
    //  Transport lifecycle
    // ════════════════════════════════════════════════════════════════════

    /// <summary>True if the platform's USB/IP virtual host controller
    /// (usbip-win2 on Windows, the in-kernel <c>vhci_hcd</c> on Linux) is
    /// already present on this machine. Does not require admin to check.</summary>
    public bool IsDriverInstalled => Internal.Usbip.UsbipBackend.IsAvailable;

    /// <summary>Issue #39: true when the USB transport that composite
    /// personas ride is already available on this machine. Pure presence
    /// probe: requires no admin and installs nothing.</summary>
    public static bool IsUsbipBackendAvailable => Internal.Usbip.UsbipBackend.IsAvailable;

    /// <summary>Issue #39: install the USB transport if it is absent, or
    /// repair a present one that is not answering. On Windows this registers
    /// the host controller devnode and installs the bundled signed driver
    /// package through PnP (no vendor installer, no wizard); on Linux it loads
    /// <c>vhci_hcd</c> through <c>modprobe</c> (through <c>pkexec</c> when this
    /// process is not root). A supported older usbip-win2 stays usable and is
    /// not moved; call <see cref="UpgradeUsbipBackend"/> for that. Idempotent,
    /// requires elevation, and reports progress through
    /// <paramref name="progress"/>.</summary>
    public static void InstallUsbipBackend(Action<string>? progress = null)
    {
#if GKMD_WINDOWS
        var result = Internal.Usbip.UsbipDriverInstaller.Install(progress, interactive: false);
#else
        // Linux has no silent installer: loading the module needs root, and a
        // non-root process has to go through pkexec's authorisation dialog.
        // That dialog is the Linux equivalent of the Windows install prompt,
        // not a wizard, so an otherwise programmatic install may raise it.
        var result = Internal.Usbip.UsbipDriverInstaller.Install(progress, interactive: true);
#endif
        if (result != Internal.Usbip.UsbipInstallResult.Success)
            throw new InvalidOperationException(
                result == Internal.Usbip.UsbipInstallResult.RebootRequired
                    ? "The USB/IP transport was installed but a reboot is required before it can be used."
                    : "The USB/IP transport install did not complete.");
    }

    /// <summary>A read-only snapshot of the USB/IP transport: presence, the
    /// IOCTL ABI the installed driver speaks (<c>0.9.8.1</c>,
    /// <c>0.9.8.0</c>, <c>0.9.7.x</c> or <c>in-kernel</c>), whether it is the
    /// pinned package, whether <see cref="UpgradeUsbipBackend"/> would change
    /// it, whether a reboot is pending, and where the root-hub filter stands.
    /// Needs neither elevation nor any change to the machine.</summary>
    public static GKUsbipBackendStatus GetUsbipBackendStatus() =>
        Internal.Usbip.UsbipDriverInstaller.GetStatus();

    /// <summary>Move a supported older usbip-win2 to the pinned 0.9.8.1
    /// release this build carries, or install it when nothing is present. The
    /// host controller must have no attached devices. On Linux this is the
    /// same as <see cref="InstallUsbipBackend"/>: the kernel's
    /// <c>vhci_hcd</c> has no versioned package. Requires elevation.</summary>
    public static void UpgradeUsbipBackend(Action<string>? progress = null)
    {
        var result = Internal.Usbip.UsbipDriverInstaller.Upgrade(progress);
        if (result != Internal.Usbip.UsbipInstallResult.Success)
            throw new InvalidOperationException(
                result == Internal.Usbip.UsbipInstallResult.RebootRequired
                    ? "The USB/IP transport was upgraded but a reboot is required before the new driver is used."
                    : "The USB/IP transport upgrade did not complete.");
    }

    /// <summary>Remove what GKMD installed of the USB/IP transport: its
    /// root-hub filter, the host controller devnode GKMD registered, the
    /// driver package GKMD added, the staged files and the install record. A
    /// controller or package another program installed is left alone. Dispose
    /// the context's controllers first. Requires elevation.
    ///
    /// <para><paramref name="force"/> removes the controller even when devices
    /// are still attached through it; without it, a non-empty host controller
    /// is reported as an error. A removal that Windows only finishes at the
    /// next boot throws <see cref="Internal.Usbip.UsbipRebootRequiredException"/>.</para>
    ///
    /// <para>On Linux this throws <see cref="PlatformNotSupportedException"/>:
    /// <c>vhci_hcd</c> belongs to the running kernel and is shared with every
    /// other USB/IP user.</para></summary>
    public static void UninstallUsbipBackend(Action<string>? progress = null, bool force = false)
    {
        var result = Internal.Usbip.UsbipDriverInstaller.Uninstall(progress, force);
        if (result == Internal.Usbip.UsbipInstallResult.RebootRequired)
            throw new Internal.Usbip.UsbipRebootRequiredException(
                "The USB/IP transport was removed, but Windows will not finish removing the " +
                "filter service or its image until the next boot. Reboot to complete the removal.");
        if (result != Internal.Usbip.UsbipInstallResult.Success)
            throw new InvalidOperationException("The USB/IP transport removal did not complete.");
    }

    /// <summary>Ensure the platform's USB/IP transport is usable. Idempotent.
    /// Installing now requires the user's explicit action, so this does not
    /// install the driver package itself: on Windows, when the usbip-win2
    /// transport is missing or too old, it throws
    /// <see cref="Internal.Usbip.UsbipInstallRequiredException"/> (and
    /// <see cref="Internal.Usbip.UsbipRebootRequiredException"/> after an
    /// upgrade that only a reboot will load); on Linux it throws
    /// <see cref="Internal.Usbip.UsbipInstallRequiredException"/> when
    /// <c>vhci_hcd</c> is not loaded. A UI turns those into a prompt.
    /// Pair it with <see cref="InstallUsbipBackend"/> when the caller wants
    /// to install programmatically.</summary>
    /// <exception cref="Internal.Usbip.UsbipInstallRequiredException">Thrown
    /// when the transport is not ready; installing it is the caller's next
    /// step.</exception>
    public void InstallDriver()
    {
        ThrowIfDisposed();
        Internal.Usbip.UsbipDriverInstaller.EnsureInstalled();
    }

    /// <summary>Removes ALL GKMD virtual devices on the system,
    /// including orphans from previous runs that weren't cleanly disposed.
    /// Static (no GKContext instance needed). Requires admin.</summary>
    public static void RemoveAllVirtualControllers()
    {
        Internal.Usbip.UsbipBackend.DetachAllOwned();
    }

    /// <summary>Same device eviction as
    /// <see cref="RemoveAllVirtualControllers()"/>. The USB/IP transport has
    /// no installed driver package to preserve, so <paramref name="preserveInstall"/>
    /// is ignored.</summary>
    public static void RemoveAllVirtualControllers(bool preserveInstall)
    {
        Internal.Usbip.UsbipBackend.DetachAllOwned();
    }

    /// <summary>Disposes a set of controllers concurrently. The per-controller
    /// wall-clock for each Dispose() call is reported through
    /// <paramref name="perControllerCallback"/> so callers can log a
    /// "disposed slot N in M ms" line for each.</summary>
    public void DisposeControllersInParallel(
        IEnumerable<GKController> controllers,
        Action<GKController, long>? perControllerCallback = null)
    {
        if (controllers == null) throw new ArgumentNullException(nameof(controllers));
        var arr = controllers.Where(c => c != null).ToArray();
        if (arr.Length == 0) return;
        if (arr.Length == 1)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try { arr[0].Dispose(); } catch { }
            perControllerCallback?.Invoke(arr[0], sw.ElapsedMilliseconds);
            return;
        }
        System.Threading.Tasks.Parallel.ForEach(arr, c =>
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try { c.Dispose(); } catch { }
            perControllerCallback?.Invoke(c, sw.ElapsedMilliseconds);
        });
    }

    // ════════════════════════════════════════════════════════════════════
    //  Profile catalog
    // ════════════════════════════════════════════════════════════════════

    /// <summary>All profiles currently loaded in this context, in stable
    /// order by ID. Empty until you call one of the <c>LoadProfiles*</c>
    /// methods.</summary>
    public IReadOnlyList<GKProfile> AllProfiles
    {
        get { ThrowIfDisposed(); lock (_lock) return _profiles.ToArray(); }
    }

    /// <summary>Look up a profile by its stable ID slug. Returns null if
    /// no profile with that ID is loaded.</summary>
    public GKProfile? GetProfile(string id)
    {
        if (id == null) throw new ArgumentNullException(nameof(id));
        ThrowIfDisposed();
        lock (_lock)
            return _profilesById.TryGetValue(id, out var p) ? p : null;
    }

    /// <summary>Load the built-in profile catalog.</summary>
    public int LoadDefaultProfiles()
    {
        ThrowIfDisposed();
        int added = 0;
        lock (_lock)
        {
            foreach (var entry in StaticProfileRegistry.AllProfiles)
            {
                if (_profilesById.ContainsKey(entry.Key)) continue;
                var pub = new GKProfile(entry.Value);
                _profiles.Add(pub);
                _profilesById[entry.Key] = pub;
                added++;
            }
            _profiles.Sort((a, b) => string.Compare(a.Id, b.Id, StringComparison.Ordinal));
        }
        return added;
    }

    // ════════════════════════════════════════════════════════════════════
    //  Controller lifecycle
    // ════════════════════════════════════════════════════════════════════

    /// <summary>Create a new virtual controller using the given profile.
    /// Allocates the next free controller index, creates the USB/IP device
    /// (which pre-creates the per-index shared sections and events and
    /// attaches through usbip-win2's vhci), and returns a live
    /// <see cref="GKController"/> ready for input via
    /// <see cref="GKController.SubmitState"/> or
    /// <see cref="GKController.SubmitRawReport"/>. Requires admin.
    ///
    /// <para>All profile paths ride the USB/IP backend: plain HID
    /// (DualSense, DualShock 4), and vendor-class (Xbox 360 wired).</para>
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="profile"/> is null.</exception>
    /// <exception cref="ArgumentException">The profile has neither a HID
    /// descriptor nor a USB configuration and can't be deployed.</exception>
    /// <exception cref="InvalidOperationException">Transport install failed or
    /// device attach failed.</exception>
    public GKController CreateController(GKProfile profile)
    {
        if (profile == null) throw new ArgumentNullException(nameof(profile));
        if (!profile.IsDeployable && profile.Inner.UsbConfiguration == null)
            throw new ArgumentException($"Profile '{profile.Id}' has no HID descriptor or USB configuration and cannot be deployed.", nameof(profile));
        ThrowIfDisposed();

        int index;
        lock (_lock)
        {
            index = 0;
            while (_controllers.ContainsKey(index) || _reservedIndices.Contains(index)) index++;
            _reservedIndices.Add(index);
        }

        try
        {
            return CreateUsbipController(index, profile);
        }
        finally
        {
            lock (_lock) _reservedIndices.Remove(index);
        }
    }

    // The USB/IP create path. The backend's device emulator pre-creates the
    // per-index shared sections and events, attaches through usbip-win2's
    // vhci, and the GKController then binds to the same sections it always
    // does. No PnP, no INF, no driver install.
    private GKController CreateUsbipController(int index, GKProfile profile)
    {
        Internal.Usbip.UsbipBackendHandle handle =
            Internal.Usbip.UsbipBackend.CreateDevice(profile.Inner, index);
        try
        {
            var controller = new GKController(this, index, profile, instanceId: null, handle);
            lock (_lock) _controllers[index] = controller;
            return controller;
        }
        catch
        {
            try { handle.Dispose(); } catch { }
            try { Internal.SharedMemoryIO.DestroyController(index); } catch { }
            throw;
        }
    }

    /// <summary>Create a controller pinned to a specific index. Used by live
    /// profile-switching workflows where the consumer wants to dispose the
    /// existing controller at index N and replace it with one running a
    /// different profile while keeping the same N. The index must be free
    /// (the previous controller at that index must already be disposed).</summary>
    /// <exception cref="InvalidOperationException">If the index is already
    /// in use by another live controller.</exception>
    public GKController CreateControllerAt(int index, GKProfile profile)
    {
        if (profile == null) throw new ArgumentNullException(nameof(profile));
        if (!profile.IsDeployable && profile.Inner.UsbConfiguration == null)
            throw new ArgumentException($"Profile '{profile.Id}' has no HID descriptor or USB configuration and cannot be deployed.", nameof(profile));
        if (index < 0) throw new ArgumentOutOfRangeException(nameof(index));
        ThrowIfDisposed();

        lock (_lock)
        {
            if (_controllers.ContainsKey(index) || _reservedIndices.Contains(index))
                throw new InvalidOperationException(
                    $"Controller index {index} is already in use. Dispose the existing controller first.");
            _reservedIndices.Add(index);
        }

        try
        {
            return CreateUsbipController(index, profile);
        }
        finally
        {
            lock (_lock) _reservedIndices.Remove(index);
        }
    }

    /// <summary>All currently-live controllers owned by this context.</summary>
    public IReadOnlyCollection<GKController> ActiveControllers
    {
        get { ThrowIfDisposed(); lock (_lock) return _controllers.Values.ToArray(); }
    }

    /// <summary>Re-apply friendly names to every live controller. USB/IP
    /// devices take their strings from the profile's device descriptor, so
    /// this is a no-op for the USB/IP backend (kept for API compatibility).
    /// </summary>
    public void FinalizeNames()
    {
        ThrowIfDisposed();
    }

    // Called by GKController.Dispose; the context tears down its half of the state.
    internal void OnControllerDisposing(GKController controller)
    {
        // Tear the device down BEFORE freeing its index. The USB/IP dispose
        // can block briefly waiting for the vhci port to be released; if the
        // index were freed first, a concurrent CreateController could pick
        // it (and hence the same busid "1-N") while the old device is still
        // registered, letting the old teardown unregister/destroy the new
        // controller's section. Keeping the index occupied until the device
        // is gone serializes the two.
        try { controller.UsbipHandle?.Dispose(); } catch { }
        try { Internal.SharedMemoryIO.DestroyController(controller.Index); } catch { }
        lock (_lock) _controllers.Remove(controller.Index);
    }

    private void ThrowIfDisposed()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(GKContext));
    }

    /// <summary>Disposes every controller this context owns and frees its
    /// resources. Safe to call multiple times.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        GKController[] toDispose;
        lock (_lock)
        {
            toDispose = _controllers.Values.ToArray();
            _controllers.Clear();
        }
        if (toDispose.Length == 0) return;
        if (toDispose.Length == 1)
        {
            try { toDispose[0].Dispose(); } catch { /* swallow during shutdown */ }
            return;
        }
        System.Threading.Tasks.Parallel.ForEach(toDispose, c =>
        {
            try { c.Dispose(); } catch { /* swallow during shutdown */ }
        });
    }
}
