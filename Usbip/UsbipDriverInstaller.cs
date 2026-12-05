#if GKMD_WINDOWS

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace GKMD.Internal.Usbip;

/// <summary>Deploys the bundled usbip-win2 transport on demand (issue #39).
///
/// <para>Composite USB personas need a driver-backed USB device for their
/// audio endpoints, which no user-mode API can create. GKMD carries the
/// transport inside the assembly and installs it itself: the consumer calls
/// <see cref="GKMD.GKContext.CreateController"/> with a composite profile and
/// it works. There is no separate download, no second package, and nothing
/// for a user to go find.</para>
///
/// <para>Each build embeds exactly one architecture's usbip-win2 host
/// controller package, unmodified: <c>usbip2_ude.inf</c>, <c>.sys</c> and
/// <c>.cat</c> of the x64 0.9.8.1 release, or the ARM64 build of the same
/// tag. The package is chosen at run time from the OS architecture rather
/// than the process architecture, so an x64 host process running under
/// emulation on Windows on Arm installs the ARM64 transport — ARM64 Windows
/// loads only ARM64 kernel drivers. A build whose embedded package does not
/// match the machine reports that instead of installing a driver that cannot
/// load. Every staged file is checked against its pinned SHA-256 (the values
/// recorded in <c>Resources/usbip/UsbipPackage.json</c>) before it is used;
/// the BSD-2-Clause notice is written beside the package.</para>
///
/// <para>The SDK does not run usbip-win2's installer. It registers the host
/// controller devnode (<c>ROOT\USBIP_WIN2\UDE</c>) with SetupDi and puts the
/// pinned package on it through PnP
/// (<see cref="EnsureTransportInstalled"/>), the two steps usbip-win2's own
/// <c>devnode.exe</c> takes. That installer also installs an extension INF
/// that adds a root-hub filter to every USB 3 root hub, which re-enumerates
/// the whole USB tree; GKMD never installs that INF. It runs the same filter
/// as <c>GKMDUsbipFilter</c> on its own root hub only
/// (<see cref="EnsureHubFilter"/>), so usbaudio reads the virtual hub's bus
/// time and no other USB hub is touched.</para>
///
/// <para>Install is silent, needs the same elevation
/// <see cref="GKMD.GKContext.InstallUsbipBackend"/> already needs, and is
/// idempotent: a host controller that answers short-circuits to a no-op.
/// Installing only stages the signed package, registers the devnode and
/// forces the package on it; it adds no Apps entry, uninstaller, Start menu
/// folder or shortcut.</para></summary>
internal static partial class UsbipDriverInstaller
{
    public const string Version = "0.9.8.1";
    private const string NoticeFile = "THIRD-PARTY-NOTICES.txt";

    /// <summary>The architecture whose host controller package this build
    /// embedded ("x64" or "arm64"), or null when neither is present. One
    /// build carries exactly one package, so a host can check this before
    /// offering to install and avoid installing a driver for the wrong
    /// machine.</summary>
    internal static string? BundledArchitecture
    {
        get
        {
            var asm = typeof(UsbipDriverInstaller).Assembly;
            foreach (string arch in new[] { "x64", "arm64" })
                if (asm.GetManifestResourceInfo($"GKMD.Usbip.{arch}.usbip2_ude.inf") != null)
                    return arch;
            return null;
        }
    }

    /// <summary>The architecture this machine needs, from the OS rather than
    /// the process: an x64 host process under emulation on Windows on Arm
    /// still needs the ARM64 kernel driver.</summary>
    private static string ArchitectureName =>
        RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "arm64" : "x64";

    private static readonly object s_lock = new();

    /// <summary>True when the vhci host controller is present and started,
    /// meaning composite personas can be created right now with no install
    /// step.</summary>
    public static bool IsInstalled => VhciClient.IsAvailable();

    /// <summary>Ensure the transport is installed at the ABI this build
    /// speaks. Idempotent and safe to call on every composite create. This is
    /// a probe: it never registers a devnode or installs a package. When the
    /// transport is absent, or present but unusable, it throws so the host UI
    /// can ask the user to run <see cref="GKMD.GKContext.InstallUsbipBackend"/>.
    /// Returns true when the driver is usable.</summary>
    /// <param name="progress">Optional status callback: consumers with a
    /// UI can surface "repairing the transport" while an existing devnode is
    /// restarted.</param>
    public static bool EnsureInstalled(Action<string>? progress = null)
    {
        // An install already ran this boot and Windows will not load the new
        // transport until the next restart. The old image may still answer
        // IOCTLs, so a presence probe is not proof the transport is usable:
        // keep the reboot requirement sticky and refuse to build a controller
        // against a half-loaded driver.
        if (NeedsRebootThisBoot())
            throw new UsbipRebootRequiredException(RebootRequiredMessage());

        if (IsInstalled && VhciClient.IsCurrentAbi())
        {
            StampOwnerHardwareId();
            return true;
        }

        lock (s_lock)
        {
            if (IsInstalled && VhciClient.IsCurrentAbi())
            {
                StampOwnerHardwareId();
                return true;
            }

            bool presentWithDriver = false;
            bool presentWithoutDriver = false;
            foreach (HostController controller in HostControllers())
            {
                if (!controller.Present) continue;
                if (controller.HasDriver) presentWithDriver = true;
                else presentWithoutDriver = true;
            }

            // A host controller with a driver that merely stopped answering
            // is repaired by restarting it. A driverless devnode is not: the
            // package still has to go on it, which is an install.
            if (presentWithDriver)
            {
                progress?.Invoke("Repairing the existing USB transport...");
                if (TryRestartHostController(progress) && VhciClient.IsCurrentAbi())
                {
                    StampOwnerHardwareId();
                    return true;
                }

                if (NeedsRebootThisBoot())
                    throw new UsbipRebootRequiredException(RebootRequiredMessage());
                throw new UsbipInstallRequiredException(true, RepairRequiredMessage());
            }

            if (presentWithoutDriver)
                throw new UsbipInstallRequiredException(true, FinishRequiredMessage());

            if (IsInstalled)
            {
                if (NeedsRebootThisBoot())
                    throw new UsbipRebootRequiredException(RebootRequiredMessage());
                throw new UsbipInstallRequiredException(true, UpgradeRequiredMessage());
            }

            throw new UsbipInstallRequiredException(false, InstallRequiredMessage());
        }
    }

    /// <summary>Install the transport from the package this assembly carries,
    /// then report whether it is usable. Called from the install prompt after
    /// the user clicks install; never runs on its own.
    ///
    /// <para><paramref name="interactive"/> only selects the progress wording:
    /// the package install is always silent. A run that the driver install
    /// reports as reboot-pending returns
    /// <see cref="UsbipInstallResult.RebootRequired"/> and is recorded once
    /// per boot so later calls ask for the reboot instead of reinstalling in a
    /// loop.</para></summary>
    public static UsbipInstallResult Install(Action<string>? progress = null, bool interactive = true)
    {
        lock (s_lock)
        {
            // Already installed this boot; a second run cannot load the new
            // image. Report the pending reboot instead of reinstalling.
            if (NeedsRebootThisBoot())
                return UsbipInstallResult.RebootRequired;

            if (IsInstalled && VhciClient.IsCurrentAbi())
            {
                ClearNeedsRebootMarker();
                StampOwnerHardwareId();
                // The transport can already be installed by another program
                // (or by an earlier GKMD) without the root-hub filter. An
                // explicit install is the user's chance to attach it.
                EnsureHubFilter(progress);
                return UsbipInstallResult.Success;
            }

            progress?.Invoke(interactive
                ? $"正在安装 USB 传输驱动（usbip-win2 {Version}，{ArchitectureName}）..."
                : $"Installing USB transport (usbip-win2 {Version}, {ArchitectureName})...");

            bool reboot = EnsureTransportInstalled(progress);
            if (reboot)
            {
                MarkNeedsReboot();
                progress?.Invoke("安装完成，需要重启电脑。");
                return UsbipInstallResult.RebootRequired;
            }

            progress?.Invoke("正在检查 USBip 驱动...");
            if (WaitForCurrentAbi(progress, 60_000))
            {
                ClearNeedsRebootMarker();
                StampOwnerHardwareId();
                EnsureHubFilter(progress);
                progress?.Invoke("USB audio transport ready.");
                return UsbipInstallResult.Success;
            }

            MarkNeedsReboot();
            return UsbipInstallResult.RebootRequired;
        }
    }

    /// <summary>Move a supported older usbip-win2 to the pinned 0.9.8.1
    /// package this build carries, or install it when nothing is present.
    /// Older releases stay usable and are still detected by
    /// <see cref="EnsureInstalled"/>; this is the explicit upgrade behind
    /// <see cref="GKUsbipBackendStatus.NeedsUpgrade"/> and the filter. The
    /// host controller must have no attached devices: a driver change under a
    /// live import would disconnect the program that holds it.</summary>
    public static UsbipInstallResult Upgrade(Action<string>? progress = null)
    {
        lock (s_lock)
        {
            if (NeedsRebootThisBoot())
                return UsbipInstallResult.RebootRequired;

            if (IsInstalled && IsPinnedInstalled())
            {
                ClearNeedsRebootMarker();
                StampOwnerHardwareId();
                EnsureHubFilter(progress);
                return UsbipInstallResult.Success;
            }

            progress?.Invoke($"正在升级 USB 传输驱动（usbip-win2 {Version}，{ArchitectureName}）...");
            bool reboot = EnsureTransportInstalled(progress, forceUpgrade: true);
            if (reboot)
            {
                MarkNeedsReboot();
                progress?.Invoke("升级完成，需要重启电脑。");
                return UsbipInstallResult.RebootRequired;
            }

            progress?.Invoke("正在检查 USBip 驱动...");
            if (WaitForCurrentAbi(progress, 60_000))
            {
                ClearNeedsRebootMarker();
                StampOwnerHardwareId();
                EnsureHubFilter(progress);
                progress?.Invoke("USB audio transport ready.");
                return UsbipInstallResult.Success;
            }

            MarkNeedsReboot();
            return UsbipInstallResult.RebootRequired;
        }
    }

    /// <summary>A read-only snapshot of the transport, for the host UI and
    /// the C ABI. Never installs, repairs or changes anything.</summary>
    internal static GKUsbipBackendStatus GetStatus()
    {
        bool available = VhciClient.IsAvailable();
        string? abi = available ? VhciClient.InstalledLayout() : null;
        string? inf = available ? FirstDrivenInf() : null;
        bool pinned = inf != null && IsPinnedPackage(inf);
        return new GKUsbipBackendStatus
        {
            IsAvailable = available,
            Transport = "usbip-win2",
            Abi = abi,
            PackageVersion = inf != null ? InstalledPackageVersion() : null,
            IsPinnedPackage = pinned,
            NeedsUpgrade = available && abi != null && !pinned,
            NeedsReboot = NeedsRebootThisBoot(),
            FilterState = GetFilterState(),
            FilterImagePath = File.Exists(HubFilterImagePath) ? HubFilterImagePath : null,
        };
    }

    private static string RebootRequiredMessage() =>
        $"usbip-win2 {Version} was installed, but Windows will not finish loading the new " +
        "USB transport until the next boot. Reboot, then create the controller again.";

    private static string InstallRequiredMessage() =>
        $"The usbip-win2 {Version} USB transport is not installed. Run InstallUsbipBackend " +
        "to install the bundled driver package, then create the controller again.";

    private static string FinishRequiredMessage() =>
        $"The usbip-win2 {Version} host controller is present but has no driver. Run " +
        "InstallUsbipBackend to finish installing the bundled driver package.";

    private static string RepairRequiredMessage() =>
        "usbip-win2's host controller is installed but not answering, and restarting it did " +
        "not recover it. Run InstallUsbipBackend to put the bundled package back on it, or " +
        "repair usbip-win2, and try again.";

    private static string UpgradeRequiredMessage() =>
        "An older usbip-win2 is installed and cannot be used by this build. Run " +
        $"InstallUsbipBackend to install the bundled {Version} package.";

    private static string NeedsRebootMarkerPath =>
        Path.Combine(Path.GetTempPath(), $"GKMD_usbip_needs_reboot_{Version}");

    /// <summary>Approximate UTC instant of the current boot, from the same
    /// system-wide tick origin every process shares.</summary>
    private static DateTime CurrentBootTimeUtc()
    {
        try { return DateTime.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64); }
        catch { return DateTime.MinValue; }
    }

    /// <summary>True when an install already ran this boot and Windows will
    /// not finish loading the new transport until the next restart (the
    /// driver install asked for it, or the running image stayed at the old
    /// ABI): a reboot, not another install, is what is needed. Compared on the
    /// boot instant, so the marker self-clears after a restart.</summary>
    private static bool NeedsRebootThisBoot()
    {
        try
        {
            if (!File.Exists(NeedsRebootMarkerPath)) return false;
            string text = File.ReadAllText(NeedsRebootMarkerPath);
            if (!DateTime.TryParse(text, CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind, out DateTime marked))
                return false;
            return Math.Abs((marked - CurrentBootTimeUtc()).TotalMinutes) < 3;
        }
        catch { return false; }
    }

    private static void MarkNeedsReboot()
    {
        try
        {
            File.WriteAllText(NeedsRebootMarkerPath,
                CurrentBootTimeUtc().ToString("o", CultureInfo.InvariantCulture));
        }
        catch { }
    }

    private static void ClearNeedsRebootMarker()
    {
        try { if (File.Exists(NeedsRebootMarkerPath)) File.Delete(NeedsRebootMarkerPath); } catch { }
    }

    /// <summary>Poll, bounded, until the vhci host controller is present and
    /// accepting the current IOCTL ABI, then stamp the owner hardware id. PnP
    /// settles asynchronously: the driver's own device arrives quickly.</summary>
    private static bool WaitForCurrentAbi(Action<string>? progress, int timeoutMs = 60_000)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < TimeoutScale.Apply(timeoutMs))
        {
            if (VhciClient.IsAvailable() && VhciClient.IsCurrentAbi())
            {
                StampOwnerHardwareId();
                progress?.Invoke("USB audio transport ready.");
                return true;
            }
            Thread.Sleep(250);
        }
        return false;
    }

    /// <summary>Restart the vhci devnode so it republishes its device
    /// interface. This is the cheap repair for an installed-but-unusable
    /// transport, and it never touches a root-hub filter INF.
    ///
    /// <para>Done through CfgMgr rather than <c>pnputil /restart-device</c>
    /// because that command's <c>/deviceid</c> form does not exist on
    /// Windows 10's pnputil, where it prints usage and exits zero: a
    /// silent no-op that would make this repair look like it ran. The
    /// remove-then-setup pair below is the documented restart sequence
    /// and behaves the same on 10 and 11.</para></summary>
    private static bool TryRestartHostController(Action<string>? progress)
    {
        // Every CfgMgr call here can block indefinitely inside the PnP
        // subsystem: CM_Query_And_Remove_SubTree waits on the driver
        // stack's removal, and a wedged PnP operation elsewhere on the
        // machine holds a global lock that stalls all of them. Observed
        // during development, where an unrelated stuck pnputil made this
        // sequence hang for tens of minutes.
        //
        // A repair must never be able to hang a consumer's
        // CreateController call, so the PnP work runs on a background
        // thread and this method only ever waits a bounded time for the
        // OUTCOME it cares about: the device interface reappearing. If
        // the thread is still stuck when the budget expires, it is
        // abandoned (background, so it cannot keep the process alive) and
        // the repair reports failure.
        var worker = new Thread(() =>
        {
            try
            {
                // Same instance-number caveat as StampOwnerHardwareId:
                // the vhci root is not always 0000. Repair the first
                // present controller that carries the usbip UDE id.
                uint devInst = 0;
                bool located = false;
                for (int n = 0; n < 16 && !located; n++)
                {
                    if (CM_Locate_DevNodeW(out devInst, $"ROOT\\USB\\{n:D4}", CM_LOCATE_DEVNODE_NORMAL) != CR_SUCCESS)
                        continue;
                    foreach (var hwid in GetMultiSz(devInst, CM_DRP_HARDWAREID))
                        if (hwid.IndexOf("USBIP_WIN2", StringComparison.OrdinalIgnoreCase) >= 0) { located = true; break; }
                }
                if (!located)
                    return;

                // Start it first. The common broken state is a devnode
                // that is root-enumerated with its driver loaded but
                // never started (DN_STARTED clear, no problem code), and
                // for that a plain setup is the whole fix: cheap, and it
                // does not block the way a subtree removal does. Only
                // escalate to remove-and-setup when starting fails.
                if (CM_Setup_DevNode(devInst, CM_SETUP_DEVNODE_READY) == CR_SUCCESS)
                    return;

                CM_Query_And_Remove_SubTreeW(devInst, out _, IntPtr.Zero, 0, 0);
                if (CM_Setup_DevNode(devInst, CM_SETUP_DEVNODE_READY) != CR_SUCCESS
                    && CM_Locate_DevNodeW(out uint root, null, CM_LOCATE_DEVNODE_NORMAL) == CR_SUCCESS)
                {
                    // Still not up, so ask the root to re-enumerate and
                    // let PnP rebuild the devnode.
                    CM_Reenumerate_DevNode(root, 0);
                }
            }
            catch { /* the poll below is the only verdict that matters */ }
        })
        { IsBackground = true, Name = "GKUsbipRepair" };
        worker.Start();

        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < TimeoutScale.Apply(30_000))
        {
            if (VhciClient.IsAvailable())
            {
                progress?.Invoke("USB audio transport ready.");
                return true;
            }
            Thread.Sleep(250);
        }
        return false;
    }

    /// <summary>Additional hardware ID stamped onto the emulated host
    /// controller so a composite persona's devnode ancestry names
    /// GKMD (issue #42).
    ///
    /// <para>A composite persona is byte-for-byte a real Sony pad at every
    /// level a filter can inspect, which is required for the UAC class
    /// driver to bind and must not change. That leaves a host with nothing
    /// of its own to match on: no GKMD token is present anywhere in
    /// the chain, so a consumer filtering its own virtual pads out of
    /// enumeration picks the persona up as a second controller. On hardware
    /// that showed up as SDL assigning player index 1 and lighting a lone
    /// pad red.</para>
    ///
    /// <para>The token goes on the host controller, the one node
    /// GKMD brings to the tree, and never on the persona. It is
    /// added to the existing hardware IDs rather than replacing them: the
    /// upstream ROOT\USBIP_WIN2\UDE id stays first, so driver matching
    /// resolves exactly as before and the write is additive.</para></summary>
    private const string OwnerHardwareId = "ROOT\\GKMD_UDE";

    /// <summary>Append <see cref="OwnerHardwareId"/> to the host
    /// controller's hardware IDs if it is not already there. Idempotent,
    /// cheap enough to run on every composite create (one registry read,
    /// and a write only on the first call per machine), and best-effort:
    /// a machine where this cannot be written still creates controllers,
    /// it just cannot be filtered by the token.</summary>
    internal static bool StampOwnerHardwareId()
    {
        // The vhci host controller is ROOT-enumerated, and its instance
        // NUMBER is not stable: deleting and reinstalling the transport
        // (or a second install racing a phantom of the first) makes PnP
        // allocate ROOT\USB\0001 while a stamped 0000 lingers, and every
        // attach then rides the unstamped sibling. Found live 2026-08-07:
        // 0000 present and stamped, 0001 present, unstamped, and carrying
        // the personas, which broke the #42 ancestry filter downstream.
        // So: enumerate the instance-number space and stamp EVERY present
        // controller whose hardware IDs mark it as the usbip UDE root,
        // rather than assuming instance 0000.
        bool any = false;
        for (int n = 0; n < 16; n++)
        {
            string instanceId = $"ROOT\\USB\\{n:D4}";
            if (StampOne(instanceId))
                any = true;
        }
        return any;
    }

    private static bool StampOne(string instanceId)
    {
        try
        {
            if (CM_Locate_DevNodeW(out uint devInst, instanceId, CM_LOCATE_DEVNODE_NORMAL) != CR_SUCCESS)
                return false;

            string[] ids = GetMultiSz(devInst, CM_DRP_HARDWAREID);
            bool isUde = false;
            foreach (var id in ids)
            {
                if (string.Equals(id, OwnerHardwareId, StringComparison.OrdinalIgnoreCase))
                    return true; // already stamped
                if (id.IndexOf("USBIP_WIN2", StringComparison.OrdinalIgnoreCase) >= 0)
                    isUde = true;
            }
            if (!isUde)
                return false; // some other root-enumerated USB controller: leave it alone

            // Upstream's id stays at index 0 so driver matching is unchanged.
            var merged = new string[ids.Length + 1];
            Array.Copy(ids, merged, ids.Length);
            merged[ids.Length] = OwnerHardwareId;

            // SetupDi, not CM_Set_DevNode_Registry_Property. The CfgMgr
            // setter reports CR_SUCCESS on this devnode and the Enum key is
            // left untouched, so the stamp silently does nothing. The
            // SPDRP_HARDWAREID path below is what usbip-win2's own
            // installer uses to write this exact property
            // (userspace/devnode/main.cpp, install_devnode_and_driver).
            byte[] buf = MultiSzToBytes(merged);
            IntPtr set = SetupDiCreateDeviceInfoList(IntPtr.Zero, IntPtr.Zero);
            if (set == INVALID_HANDLE_VALUE) return false;
            try
            {
                var data = new SP_DEVINFO_DATA { cbSize = Marshal.SizeOf<SP_DEVINFO_DATA>() };
                if (!SetupDiOpenDeviceInfoW(set, instanceId, IntPtr.Zero, 0, ref data))
                    return false;
                if (!SetupDiSetDeviceRegistryPropertyW(set, ref data, SPDRP_HARDWAREID, buf, (uint)buf.Length))
                    return false;
            }
            finally { SetupDiDestroyDeviceInfoList(set); }

            System.Diagnostics.Debug.WriteLine(
                $"UsbipDriverInstaller: stamped {OwnerHardwareId} onto {instanceId} " +
                $"(was {ids.Length} id(s)).");
            return true;
        }
        catch { return false; }
    }

    /// <summary>Read a REG_MULTI_SZ devnode property, or an empty array.</summary>
    private static string[] GetMultiSz(uint devInst, uint prop)
    {
        uint len = 0, type = 0;
        CM_Get_DevNode_Registry_PropertyW(devInst, prop, ref type, null, ref len, 0);
        if (len == 0) return Array.Empty<string>();
        var buf = new byte[len];
        if (CM_Get_DevNode_Registry_PropertyW(devInst, prop, ref type, buf, ref len, 0) != CR_SUCCESS)
            return Array.Empty<string>();
        return System.Text.Encoding.Unicode.GetString(buf, 0, (int)len)
            .Split('\0', StringSplitOptions.RemoveEmptyEntries);
    }

    private static byte[] MultiSzToBytes(string[] values)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var v in values) { sb.Append(v); sb.Append('\0'); }
        sb.Append('\0'); // REG_MULTI_SZ terminator
        return System.Text.Encoding.Unicode.GetBytes(sb.ToString());
    }

    // cfgmgr32.h and setupapi.h number these DIFFERENTLY, and the two
    // sets are one apart on exactly this property: CM_DRP_DEVICEDESC is
    // 1 and CM_DRP_HARDWAREID is 2, while SPDRP_DEVICEDESC is 0 and
    // SPDRP_HARDWAREID is 1. Reading with the SetupDi number returns the
    // device description, which then gets written back as the hardware
    // id and unbinds the driver.
    private const uint CM_DRP_HARDWAREID = 0x00000002; // cfgmgr32.h
    private const uint SPDRP_HARDWAREID = 0x00000001;  // setupapi.h
    private static readonly IntPtr INVALID_HANDLE_VALUE = new(-1);

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVINFO_DATA
    {
        public int cbSize;
        public Guid ClassGuid;
        public uint DevInst;
        public IntPtr Reserved;
    }

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_DevNode_Registry_PropertyW(uint dnDevInst, uint ulProperty,
        ref uint pulRegDataType, byte[]? Buffer, ref uint pulLength, uint ulFlags);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern IntPtr SetupDiCreateDeviceInfoList(IntPtr ClassGuid, IntPtr hwndParent);

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool SetupDiOpenDeviceInfoW(IntPtr DeviceInfoSet, string DeviceInstanceId,
        IntPtr hwndParent, uint Flags, ref SP_DEVINFO_DATA DeviceInfoData);

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool SetupDiSetDeviceRegistryPropertyW(IntPtr DeviceInfoSet,
        ref SP_DEVINFO_DATA DeviceInfoData, uint Property, byte[] PropertyBuffer, uint PropertyBufferSize);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr DeviceInfoSet);

    private const uint CM_LOCATE_DEVNODE_NORMAL = 0;
    private const uint CM_SETUP_DEVNODE_READY = 0;
    private const int CR_SUCCESS = 0;

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Locate_DevNodeW(out uint pdnDevInst, string? pDeviceID, uint ulFlags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Query_And_Remove_SubTreeW(uint dnAncestor, out uint pVetoType,
        IntPtr pszVetoName, uint ulNameLength, uint ulFlags);

    [DllImport("cfgmgr32.dll")]
    private static extern int CM_Setup_DevNode(uint dnDevInst, uint ulFlags);

    [DllImport("cfgmgr32.dll")]
    private static extern int CM_Reenumerate_DevNode(uint dnDevInst, uint ulFlags);
}

#endif
