#if GKMD_WINDOWS

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32;

// The whole file is compiled only for the Windows TFM (see the #if at the top),
// but the analyzer does not see that guard; the ACL and registry APIs below
// are Windows-only by construction.
#pragma warning disable CA1416

namespace GKMD.Internal.Usbip;

// The transport's install from the host controller package the assembly
// carries, with no vendor installer. usbip-win2's own installer runs
// "devnode.exe install usbip2_ude.inf ROOT\USBIP_WIN2\UDE" for the host
// controller (setup.iss at v.0.9.8.1); devnode.exe makes the devnode and puts
// the INF on it with four calls (userspace/devnode/main.cpp:232-295,
// install_devnode_and_driver): SetupDiCreateDeviceInfo with DICD_GENERATE_ID
// under the INF's class, the hardware id written with
// SetupDiSetDeviceRegistryProperty, DIF_REGISTERDEVICE, then
// UpdateDriverForPlugAndPlayDevices with INSTALLFLAG_FORCE. The SDK makes the
// same four calls.
//
// The installer's other step, "pnputil /add-driver usbip2_filter.inf
// /install", is the one that restarts every USB root hub: the filter is an
// extension INF on the generic USB\ROOT_HUB30 (drivers/ude_filter/
// usbip2_filter.inf at v.0.9.8.1), and its install reconfigures every hub
// that carries that id. The SDK never installs that extension INF. It runs
// the same filter as its own service, GKMDUsbipFilter, on its own root hub
// only (UsbipDriverInstaller.HubFilter.cs), so usbaudio reads the virtual
// hub's bus time and no other USB hub is touched.
internal static partial class UsbipDriverInstaller
{
    /// <summary>The setup class the host controller INF names: Class=USB,
    /// GUID_DEVCLASS_USB (usbip2_ude.inf lines 8-9).</summary>
    private const string UdeClassName = "USB";
    private static readonly Guid UdeClassGuid = new("36fc9e60-c465-11cf-8056-444553540000");

    /// <summary>usbip-win2's hardware id for its root-enumerated host
    /// controller. The INF matches this exact id.</summary>
    private const string UdeHardwareId = @"ROOT\USBIP_WIN2\UDE";

    /// <summary>An additional hardware id written only on the host
    /// controller devnode GKMD registered itself. It is what a removal uses
    /// to tell GKMD's own controller from one another program installed
    /// (<see cref="OwnerHardwareId"/> is stamped on both).</summary>
    private const string OwnedHardwareId = @"ROOT\GKMD_OWNED_UDE";

    /// <summary>Machine-wide lock over the install, repair and registration
    /// of the transport. Two programs must never register one devnode each;
    /// the loser reads the machine again after taking the lock.</summary>
    private const string TransportMutexName = @"Global\GKMD-USBIP-INSTALL";

    /// <summary>The package files this build embeds, with their pinned
    /// SHA-256 for each architecture. The build-time source of truth is
    /// Resources/usbip/UsbipPackage.json; these are the same values, kept in
    /// code so no JSON parser is needed in the NativeAOT image.</summary>
    private static readonly UdeFile[] UdeFiles =
    {
        new("usbip2_ude.inf",
            "1ae9e8dc497929de1a6be1291ae1dca6a19e7fd6c0351e8c266f65dd91f15073",
            "04b6ac34874198fc73b6bb11c003fc89f87df9d504f78109eb2b500d05ef09c1"),
        new("usbip2_ude.sys",
            "abd4fc43dce40e027e4acc884cbfe92433e026206f6565c5ee5284a39441169a",
            "38c64546938ea99b6c3ec69f3e5169ad79afc47a59faceb51cfb35d038e249a2"),
        new("usbip2_ude.cat",
            "84dd6cc5985857adf1514a9ee202210ff3ee1384c9be40fd49d6810e23e25f3a",
            "14c2aa313740e362256d4da721e18751f0ecf0dc19b5c5f3887f084145a6af78"),
    };

    private sealed class UdeFile
    {
        public UdeFile(string name, string x64Hash, string arm64Hash)
        {
            Name = name;
            X64Hash = x64Hash;
            Arm64Hash = arm64Hash;
        }

        public string Name { get; }
        public string X64Hash { get; }
        public string Arm64Hash { get; }

        public string HashFor(string arch) =>
            string.Equals(arch, "arm64", StringComparison.OrdinalIgnoreCase) ? Arm64Hash : X64Hash;
    }

    /// <summary>One root-enumerated host controller devnode: its instance
    /// id, whether it is in the tree now, whether Windows has a driver bound
    /// to it, and whether GKMD registered it (it carries
    /// <c>ROOT\GKMD_OWNED_UDE</c>).</summary>
    internal readonly record struct HostController(string InstanceId, bool Present, bool HasDriver, bool Owned = false);

    /// <summary>Registering a PnP devnode and putting a kernel driver on it
    /// both need an elevated process. The vendor installer raised UAC itself;
    /// a P/Invoke path cannot, so report the requirement instead of failing
    /// halfway through staging.</summary>
    private static void RequireElevation()
    {
        if (IsElevated()) return;
        throw new UnauthorizedAccessException(
            "GKMD's USB transport install needs an elevated process: it registers a PnP device node " +
            "and installs a kernel driver. Run the host as administrator and try again.");
    }

    private static volatile string? s_pinnedDriverVer;

    /// <summary>The DriverVer of the host controller package this assembly
    /// carries for this machine, from its embedded INF.</summary>
    internal static string? PinnedDriverVer()
    {
        if (s_pinnedDriverVer != null) return s_pinnedDriverVer;
        string arch = ArchitectureName;
        using var s = typeof(UsbipDriverInstaller).Assembly.GetManifestResourceStream(
            $"GKMD.Usbip.{arch}.usbip2_ude.inf");
        if (s == null) return null;
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        byte[] raw = ms.ToArray();
        string text = raw.Length >= 2 && raw[0] == 0xFF && raw[1] == 0xFE
            ? System.Text.Encoding.Unicode.GetString(raw, 2, raw.Length - 2)
            : System.Text.Encoding.UTF8.GetString(raw);
        return s_pinnedDriverVer = DriverVerOf(text);
    }

    /// <summary>True when the published INF (oemNN.inf) is a package of the
    /// pinned release: its DriverVer is the embedded INF's.</summary>
    internal static bool IsPinnedPackage(string publishedInf) =>
        IsPackageOf(publishedInf, PinnedDriverVer());

    private static bool IsPackageOf(string publishedInf, string? driverVer)
    {
        try
        {
            string path = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.Windows), "INF", Path.GetFileName(publishedInf));
            return driverVer != null && File.Exists(path) && DriverVerOf(ReadInfText(path)) == driverVer;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>The whole value of an INF's DriverVer line, date and version,
    /// with the spaces around each part taken out
    /// ("DriverVer = 09/22/2026, 12.1.30.403" gives "09/22/2026,12.1.30.403"),
    /// or null. Both sides of a comparison are read from INF text this way,
    /// never from a tool's listing, which formats the value its own way.</summary>
    internal static string? DriverVerOf(string infText)
    {
        foreach (string raw in infText.Split('\n'))
        {
            int semi = raw.IndexOf(';');
            string line = (semi >= 0 ? raw[..semi] : raw).Trim();
            if (!line.StartsWith("DriverVer", StringComparison.OrdinalIgnoreCase)) continue;
            int eq = line.IndexOf('=');
            if (eq < 0) return null;
            string[] parts = line[(eq + 1)..].Split(',');
            for (int i = 0; i < parts.Length; i++) parts[i] = parts[i].Trim();
            return string.Join(",", parts);
        }
        return null;
    }

    /// <summary>An INF's text, UTF-16 with a byte order mark or UTF-8.</summary>
    internal static string ReadInfText(string path)
    {
        byte[] raw = File.ReadAllBytes(path);
        return raw.Length >= 2 && raw[0] == 0xFF && raw[1] == 0xFE
            ? System.Text.Encoding.Unicode.GetString(raw, 2, raw.Length - 2)
            : System.Text.Encoding.UTF8.GetString(raw);
    }

    /// <summary>The install or upgrade itself, under the machine-wide
    /// transport lock. The caller has already found the transport unusable,
    /// or asked for an explicit upgrade. Returns true when the driver install
    /// asked Windows for a restart.</summary>
    internal static bool EnsureTransportInstalled(Action<string>? progress, bool forceUpgrade = false)
    {
        RequireElevation();
        string arch = ArchitectureName;
        string? bundled = BundledArchitecture;
        if (bundled == null)
            throw new InvalidOperationException(
                "This GKMD build carries no usbip-win2 host controller package. The Windows build " +
                "embeds Resources/usbip/<arch>/usbip2_ude.*; rebuild the SDK.");
        if (!string.Equals(bundled, arch, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"This GKMD build embeds only the {bundled} usbip-win2 package, but this machine needs " +
                $"the {arch} one (OS architecture {RuntimeInformation.OSArchitecture}). Ship the " +
                $"{arch} build (dotnet build -r win-{arch}) or rebuild with -p:UsbipPayloadArch={arch}.");

        using var mutex = new Mutex(false, TransportMutexName);
        bool held;
        try { held = mutex.WaitOne(TimeoutScale.Apply(600_000)); }
        catch (AbandonedMutexException) { held = true; }
        if (!held)
            throw new InvalidOperationException(
                "Another GKMD USB transport install held the machine-wide lock for ten minutes.");

        try
        {
            // Read the machine again under the lock: another program may have
            // finished an install while this one waited.
            if (!forceUpgrade && VhciClient.IsAvailable() && VhciClient.IsCurrentAbi()) return false;
            if (forceUpgrade && VhciClient.IsAvailable() && IsPinnedInstalled()) return false;

            var present = new List<HostController>();
            var driven = new List<HostController>();
            foreach (HostController controller in HostControllers())
            {
                if (!controller.Present) continue;
                present.Add(controller);
                if (controller.HasDriver) driven.Add(controller);
            }

            if (present.Count == 0)
            {
                progress?.Invoke("Registering the USB host controller...");
                string inf = StageUdePackage();
                string instance = RegisterHostController();
                List<string>? before = UdePackageNames();
                var record = new UsbipInstallRecord(
                    instance, true, PinnedDriverVer(), null, false,
                    before?.ToArray() ?? Array.Empty<string>(), DateTime.UtcNow, SdkVersion);
                UsbipInstallRecord.Write(record);
                bool installed = false;
                bool timedOut = false;
                try
                {
                    progress?.Invoke("Installing the USB host controller driver...");
                    installed = ForceInstallDriver(inf, out bool reboot, out timedOut, out string error);
                    if (!installed)
                        throw new InvalidOperationException(
                            "The usbip-win2 host controller driver install failed: " + error);
                    RecordPackage(record, instance, before);
                    return reboot;
                }
                catch
                {
                    // A driver install that failed outright leaves a devnode
                    // with no driver; take it out. One that timed out may
                    // still be running inside PnP, so the devnode is left for
                    // the next run to finish (the single present, driverless
                    // branch below) instead of racing the install.
                    if (!installed && !timedOut) UnregisterHostController(instance);
                    throw;
                }
            }

            if (driven.Count > 0)
            {
                // A pinned controller whose interface stopped answering is a
                // cheap repair, not a reinstall.
                if (forceUpgrade && !VhciClient.IsAvailable())
                {
                    progress?.Invoke("Repairing the existing USB transport...");
                    TryRestartHostController(progress);
                }
                if (forceUpgrade && IsPinnedInstalled() && VhciClient.IsAvailable()) return false;

                if (!forceUpgrade)
                {
                    if (VhciClient.IsAvailable())
                    {
                        // The interface answers an ABI this build speaks:
                        // nothing to do. (The fast path above normally catches
                        // this; this covers a race between the two reads.)
                        if (VhciClient.IsCurrentAbi()) return false;
                    }
                    else
                    {
                        // A controller with a driver but no device interface is
                        // the cheap repair: restart the devnode. A restart that
                        // does not bring the interface back is not something a
                        // driver install can fix without risking a hang.
                        progress?.Invoke("Repairing the existing USB transport...");
                        if (!TryRestartHostController(progress) || !VhciClient.IsAvailable())
                            throw new InvalidOperationException(
                                "usbip-win2's host controller is installed but not answering, and " +
                                "restarting it did not recover it. Repair or reinstall usbip-win2, or " +
                                "restart Windows, and try again.");
                        if (VhciClient.IsCurrentAbi()) return false;
                    }
                }

                // The interface is present but its IOCTL ABI is not one this
                // build speaks, or the caller asked for the pinned release. Put
                // the pinned package on the devnode, unless a device is still
                // attached through it.
                int imports = VhciClient.GetImportedDevices().Count;
                if (imports > 0)
                    throw new InvalidOperationException(
                        $"The usbip-win2 host controller has {imports} attached device(s). Detach " +
                        "them, then run the install or upgrade again.");

                HostController target = driven[0];
                foreach (HostController controller in driven)
                    if (controller.Owned) { target = controller; break; }

                progress?.Invoke(forceUpgrade
                    ? "Upgrading the existing USB transport..."
                    : "Updating the existing USB transport...");
                string inf = StageUdePackage();
                List<string>? before = UdePackageNames();
                var record = new UsbipInstallRecord(
                    target.InstanceId, target.Owned || IsOwnedInstance(target.InstanceId),
                    PinnedDriverVer(), null, false,
                    before?.ToArray() ?? Array.Empty<string>(), DateTime.UtcNow, SdkVersion);
                UsbipInstallRecord.Write(record);
                if (!ForceInstallDriver(inf, out bool reboot, out _, out string error))
                    throw new InvalidOperationException(
                        "The usbip-win2 host controller driver update failed: " + error);
                RecordPackage(record, target.InstanceId, before);
                return reboot;
            }

            // Several present controllers with no driver are leftovers from
            // interrupted installs (or an old vendor devnode beside a GKMD
            // one). They hold no devices and have no driver stack, so keep
            // one and remove the rest: UpdateDriverForPlugAndPlayDevices
            // installs by hardware ID and must not see a second devnode with
            // the same id. Prefer a devnode GKMD registered, otherwise the
            // first one.
            HostController missing;
            if (present.Count > 1)
            {
                int keep = 0;
                for (int i = 0; i < present.Count; i++)
                {
                    if (present[i].Owned || IsOwnedInstance(present[i].InstanceId))
                    {
                        keep = i;
                        break;
                    }
                }

                for (int i = 0; i < present.Count; i++)
                {
                    if (i == keep) continue;
                    progress?.Invoke($"Removing a leftover USB host controller ({present[i].InstanceId})...");
                    if (!UnregisterHostController(present[i].InstanceId) ||
                        !WaitForDevNodeGone(present[i].InstanceId, 10_000))
                        throw new InvalidOperationException(
                            $"usbip-win2 host controllers ({string.Join(", ", present.ConvertAll(c => c.InstanceId))}) " +
                            $"are present with no driver, and the leftover {present[i].InstanceId} could not be " +
                            "removed. Restart Windows and run the install again.");
                }

                missing = present[keep];
                progress?.Invoke("Finishing the interrupted USB host controller install...");
            }
            else
            {
                // Exactly one present controller with no driver: a previous
                // install was cut short between registration and the driver.
                // Put the package on it instead of registering another.
                progress?.Invoke("Finishing the interrupted USB host controller install...");
                missing = present[0];
            }

            string inf2 = StageUdePackage();
            List<string>? before2 = UdePackageNames();
            var record2 = new UsbipInstallRecord(
                missing.InstanceId, missing.Owned || IsOwnedInstance(missing.InstanceId),
                PinnedDriverVer(), null, false,
                before2?.ToArray() ?? Array.Empty<string>(), DateTime.UtcNow, SdkVersion);
            UsbipInstallRecord.Write(record2);
            if (!ForceInstallDriver(inf2, out bool reboot2, out _, out string error2))
                throw new InvalidOperationException(
                    "The usbip-win2 host controller driver install failed: " + error2);
            RecordPackage(record2, missing.InstanceId, before2);
            return reboot2;
        }
        finally { mutex.ReleaseMutex(); }
    }

    /// <summary>Complete a record with the package the install put on and
    /// whether that package was new to the driver store.</summary>
    private static void RecordPackage(UsbipInstallRecord record, string instance, List<string>? before)
    {
        string? oem = DriverInfPathOf(instance);
        bool added = oem != null && before != null &&
                     !before.Exists(p => p.Equals(oem, StringComparison.OrdinalIgnoreCase));
        UsbipInstallRecord.Write(record with { OemInf = oem, PackageAdded = added });
    }

    /// <summary>The published names (oemNN.inf) of every usbip2_ude package
    /// in the driver store, or null when the listing cannot be read. The
    /// published name is matched by its oemNN.inf shape, so the result does
    /// not depend on the language pnputil prints in.</summary>
    private static List<string>? UdePackageNames()
    {
        try
        {
            var psi = new ProcessStartInfo("pnputil.exe", "/enum-drivers")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            using var p = Process.Start(psi);
            if (p == null) return null;
            string output = p.StandardOutput.ReadToEnd();
            if (!p.WaitForExit(TimeoutScale.Apply(30_000)))
            {
                try { p.Kill(entireProcessTree: true); } catch { }
                return null;
            }
            var names = new List<string>();
            string? current = null;
            foreach (string raw in output.Split('\n'))
            {
                string line = raw.Trim();
                var match = Regex.Match(line, @"\boem\d+\.inf\b", RegexOptions.IgnoreCase);
                if (match.Success) { current = match.Value; continue; }
                if (current != null && line.Contains("usbip2_ude.inf", StringComparison.OrdinalIgnoreCase))
                    names.Add(current);
            }
            return names;
        }
        catch { return null; }
    }

    /// <summary>Run pnputil from System32 with a bounded wait.</summary>
    private static int RunPnputil(string arguments)
    {
        try
        {
            var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "pnputil.exe"), arguments)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            using var p = Process.Start(psi);
            if (p == null) return -1;
            _ = p.StandardOutput.ReadToEndAsync();
            _ = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(TimeoutScale.Apply(60_000)))
            {
                try { p.Kill(entireProcessTree: true); } catch { }
                return -1;
            }
            return p.ExitCode;
        }
        catch { return -1; }
    }

    private static string SdkVersion =>
        typeof(UsbipDriverInstaller).Assembly.GetName().Version?.ToString() ?? "";

    /// <summary>Every <c>ROOT\USB</c> devnode whose hardware ids carry
    /// usbip-win2's, present or not, with whether it is present and whether a
    /// driver is bound.</summary>
    internal static List<HostController> HostControllers()
    {
        var found = new List<HostController>();
        foreach (string id in DeviceIdList("ROOT"))
        {
            if (!id.StartsWith(@"ROOT\USB\", StringComparison.OrdinalIgnoreCase)) continue;
            bool present = CM_Locate_DevNodeW(out uint devInst, id, CM_LOCATE_DEVNODE_NORMAL) == CR_SUCCESS;
            if (!present && CM_Locate_DevNodeW(out devInst, id, CM_LOCATE_DEVNODE_PHANTOM) != CR_SUCCESS) continue;

            bool isUde = false;
            bool owned = false;
            foreach (string hw in GetMultiSz(devInst, CM_DRP_HARDWAREID))
            {
                if (hw.IndexOf("USBIP_WIN2", StringComparison.OrdinalIgnoreCase) >= 0) isUde = true;
                else if (string.Equals(hw, OwnedHardwareId, StringComparison.OrdinalIgnoreCase)) owned = true;
            }
            if (!isUde) continue;

            found.Add(new HostController(id, present, DriverInfPathOf(devInst) != null, owned));
        }
        return found;
    }

    /// <summary>True when the devnode carries <c>ROOT\GKMD_OWNED_UDE</c>,
    /// the mark only a devnode GKMD registered has. Present or not.</summary>
    internal static bool IsOwnedInstance(string instanceId)
    {
        uint devInst;
        if (CM_Locate_DevNodeW(out devInst, instanceId, CM_LOCATE_DEVNODE_NORMAL) != CR_SUCCESS &&
            CM_Locate_DevNodeW(out devInst, instanceId, CM_LOCATE_DEVNODE_PHANTOM) != CR_SUCCESS)
            return false;
        return Array.Exists(GetMultiSz(devInst, CM_DRP_HARDWAREID),
            h => h.Equals(OwnedHardwareId, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The published INF the first present, driven host controller
    /// runs, or null.</summary>
    internal static string? FirstDrivenInf()
    {
        foreach (HostController controller in HostControllers())
        {
            if (!controller.Present || !controller.HasDriver) continue;
            if (CM_Locate_DevNodeW(out uint devInst, controller.InstanceId, CM_LOCATE_DEVNODE_NORMAL) != CR_SUCCESS)
                continue;
            string? inf = GetStringProperty(devInst, DEVPKEY_Device_DriverInfPath);
            if (!string.IsNullOrEmpty(inf)) return inf;
        }
        return null;
    }

    /// <summary>True when the first present, driven host controller runs the
    /// pinned package this build carries.</summary>
    internal static bool IsPinnedInstalled()
    {
        string? inf = FirstDrivenInf();
        return inf != null && IsPinnedPackage(inf);
    }

    /// <summary>The DriverVer of the package the first present, driven host
    /// controller runs, or null.</summary>
    internal static string? InstalledPackageVersion()
    {
        string? inf = FirstDrivenInf();
        if (inf == null) return null;
        try
        {
            string path = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.Windows), "INF", Path.GetFileName(inf));
            return File.Exists(path) ? DriverVerOf(ReadInfText(path)) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Register the host controller's devnode, as devnode.exe does
    /// (main.cpp:248-265), with GKMD's stamp after usbip-win2's id, and return
    /// its instance id.</summary>
    private static string RegisterHostController()
    {
        Guid cls = UdeClassGuid;
        IntPtr set = SetupDiCreateDeviceInfoListForClass(ref cls, IntPtr.Zero);
        if (set == INVALID_HANDLE_VALUE)
            throw new InvalidOperationException(
                $"SetupDiCreateDeviceInfoList for the usbip-win2 host controller failed ({Marshal.GetLastWin32Error()}).");
        try
        {
            var data = new SP_DEVINFO_DATA { cbSize = Marshal.SizeOf<SP_DEVINFO_DATA>() };
            if (!SetupDiCreateDeviceInfoW(set, UdeClassName, ref cls, null, IntPtr.Zero, DICD_GENERATE_ID, ref data))
                throw new InvalidOperationException(
                    $"SetupDiCreateDeviceInfo for the usbip-win2 host controller failed ({Marshal.GetLastWin32Error()}).");

            // usbip-win2's id first, so driver matching is what devnode.exe
            // gets. The GKMD stamp after it is the one StampOne adds to a host
            // controller another installer registered.
            byte[] ids = MultiSzToBytes(new[] { UdeHardwareId, OwnerHardwareId, OwnedHardwareId });
            if (!SetupDiSetDeviceRegistryPropertyW(set, ref data, SPDRP_HARDWAREID, ids, (uint)ids.Length))
                throw new InvalidOperationException(
                    $"Writing the host controller's hardware ids failed ({Marshal.GetLastWin32Error()}).");
            if (!SetupDiCallClassInstaller(DIF_REGISTERDEVICE, set, ref data))
                throw new InvalidOperationException(
                    $"DIF_REGISTERDEVICE for the usbip-win2 host controller failed ({Marshal.GetLastWin32Error()}).");

            var buf = new char[512];
            if (SetupDiGetDeviceInstanceIdW(set, ref data, buf, (uint)buf.Length, out uint len) && len > 0)
                return new string(buf, 0, (int)len - 1);

            throw new InvalidOperationException(
                $"The registered host controller could not be named ({Marshal.GetLastWin32Error()}).");
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
    }

    /// <summary>Remove a host controller devnode this install registered and
    /// could not put a driver on. A devnode with no driver has nothing to
    /// stop, so this does not wait on a driver stack.</summary>
    private static bool UnregisterHostController(string instanceId)
    {
        try
        {
            IntPtr set = SetupDiCreateDeviceInfoList(IntPtr.Zero, IntPtr.Zero);
            if (set == INVALID_HANDLE_VALUE) return false;
            try
            {
                var data = new SP_DEVINFO_DATA { cbSize = Marshal.SizeOf<SP_DEVINFO_DATA>() };
                if (!SetupDiOpenDeviceInfoW(set, instanceId, IntPtr.Zero, 0, ref data))
                    return false;
                bool removed = SetupDiCallClassInstaller(DIF_REMOVE, set, ref data);
                System.Diagnostics.Debug.WriteLine(
                    $"UsbipDriverInstaller: removed the registered {instanceId} after its failed install: {removed}.");
                return removed;
            }
            finally { SetupDiDestroyDeviceInfoList(set); }
        }
        catch { return false; }
    }

    /// <summary>Put the staged INF on the host controller through
    /// UpdateDriverForPlugAndPlayDevices with INSTALLFLAG_FORCE, the call
    /// devnode.exe makes. It runs on a thread of its own because the call has
    /// no timeout: a device that will not let go of its driver would hold the
    /// caller's thread forever. The thread belongs to this process; the
    /// calling thread only waits a bounded time for its outcome.</summary>
    private static bool ForceInstallDriver(
        string inf, out bool rebootRequired, out bool timedOut, out string error)
    {
        // The service key outlives a host controller removed without its
        // package, and may hold KMDF's debug values from 0.9.7.5's INF. The
        // driver reads them when it loads, which the forced install below
        // does.
        ClearStaleWdfDebugValues();

        bool apiOk = false;
        bool reboot = false;
        int win32 = 0;
        Exception? thrown = null;
        timedOut = false;
        using var done = new ManualResetEventSlim(false);
        var worker = new Thread(() =>
        {
            try
            {
                apiOk = UpdateDriverForPlugAndPlayDevicesW(
                    IntPtr.Zero, UdeHardwareId, inf, INSTALLFLAG_FORCE, out int needsReboot);
                if (apiOk)
                    reboot = needsReboot != 0;
                else
                    win32 = Marshal.GetLastWin32Error();
            }
            catch (Exception ex) { thrown = ex; }
            finally
            {
                // The waiting thread gives up after the timeout and disposes
                // the event; the install may still be running inside PnP and
                // must not crash the process when it finally returns.
                try { done.Set(); } catch (ObjectDisposedException) { }
            }
        }) { IsBackground = true, Name = "GKUsbipDriverInstall" };
        worker.Start();

        if (!done.Wait(TimeoutScale.Apply(90_000)))
        {
            timedOut = true;
            rebootRequired = false;
            error = "UpdateDriverForPlugAndPlayDevices did not return within 90 s";
            return false;
        }
        if (thrown != null)
        {
            rebootRequired = false;
            error = thrown.GetType().Name + ": " + thrown.Message;
            return false;
        }
        if (!apiOk)
        {
            rebootRequired = false;
            error = win32 != 0
                ? $"Win32 error {win32}"
                : "UpdateDriverForPlugAndPlayDevices returned false";
            return false;
        }
        rebootRequired = reboot;
        error = "";
        return true;
    }

    /// <summary>Write the pinned host controller files to an
    /// administrators-only directory, verify each against its pinned hash,
    /// write the BSD-2-Clause notice beside them, and return the INF's
    /// path.</summary>
    internal static string StageUdePackage()
    {
        RequireElevation();
        string arch = ArchitectureName;
        string? bundled = BundledArchitecture;
        if (bundled == null)
            throw new InvalidOperationException(
                "This GKMD build carries no usbip-win2 host controller package. Rebuild the SDK.");
        if (!string.Equals(bundled, arch, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"This GKMD build embeds only the {bundled} usbip-win2 package, but this machine needs " +
                $"the {arch} one (OS architecture {RuntimeInformation.OSArchitecture}).");

        string root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "GKMD");
        string dir = Path.Combine(root, "usbip", $"{Version}-{arch}");
        Directory.CreateDirectory(dir);
        ProtectDirectory(root);
        ProtectDirectory(dir);

        var asm = typeof(UsbipDriverInstaller).Assembly;
        foreach (UdeFile file in UdeFiles)
        {
            string logical = $"GKMD.Usbip.{arch}.{file.Name}";
            using var src = asm.GetManifestResourceStream(logical)
                ?? throw new InvalidOperationException(
                    $"Embedded resource '{logical}' is missing from the GKMD assembly.");
            StageStream(dir, file.Name, src, file.HashFor(arch));
        }

        // The license's "documentation and/or other materials provided with
        // the distribution", met where the driver is deployed from.
        try
        {
            using var notice = asm.GetManifestResourceStream("GKMD.Resources." + NoticeFile);
            if (notice != null)
            {
                using var nf = File.Create(Path.Combine(dir, NoticeFile));
                notice.CopyTo(nf);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

        return Path.Combine(dir, "usbip2_ude.inf");
    }

    /// <summary>Stage one file atomically: write a process-unique temporary
    /// name, check it against the pinned hash, then move it into place. An
    /// existing file with the right hash is reused.</summary>
    private static void StageStream(string dir, string name, Stream source, string expectedHash)
    {
        string path = Path.Combine(dir, name);
        if (File.Exists(path) && HashMatches(path, expectedHash)) return;

        string temp = path + "." + Environment.ProcessId + ".tmp";
        try
        {
            using (var fs = File.Create(temp)) source.CopyTo(fs);
            if (!HashMatches(temp, expectedHash))
                throw new InvalidOperationException(
                    $"The staged usbip-win2 file '{name}' failed its SHA-256 check. Refusing to " +
                    "install an unverified driver package.");
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
        }
    }

    private static bool HashMatches(string path, string expected)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return Convert.ToHexString(SHA256.HashData(fs)).Equals(expected, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    /// <summary>Restrict a staging directory to SYSTEM and Administrators.
    /// Best effort: a directory whose ACL cannot be written is still hash
    /// checked before every use, and the package's catalog is signed.</summary>
    private static void ProtectDirectory(string dir)
    {
        try
        {
            var info = new DirectoryInfo(dir);
            var security = info.GetAccessControl();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            var inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
            var admin = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            security.AddAccessRule(new FileSystemAccessRule(
                admin, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(
                system, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            info.SetAccessControl(security);
        }
        catch { /* the hashes above are the guarantee; the ACL is defence in depth */ }
    }

    /// <summary>Delete KMDF's debug values that 0.9.7.5's INF wrote, only
    /// while each holds DWORD 1. 0.9.8.1's INF does not write them, and
    /// nothing deletes a value an older INF left, so a machine that ever ran
    /// 0.9.7.5 would otherwise load the pinned driver with the KMDF verifier
    /// on.</summary>
    private static void ClearStaleWdfDebugValues()
    {
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Services\usbip2_ude\Parameters\Wdf", writable: true);
            if (k == null) return;
            foreach (string name in new[] { "VerifierOn", "VerboseOn" })
                if (k.GetValue(name) is int value && value == 1)
                    k.DeleteValue(name, throwOnMissingValue: false);
        }
        catch { }
    }

    /// <summary>Every device instance id under an enumerator, or every one
    /// when <paramref name="enumerator"/> is null.</summary>
    private static List<string> DeviceIdList(string? enumerator)
    {
        uint flags = enumerator == null ? 0 : CM_GETIDLIST_FILTER_ENUMERATOR;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            if (CM_Get_Device_ID_List_SizeW(out uint len, enumerator, flags) != CR_SUCCESS) break;
            var list = new char[len];
            // A device that arrives between the two calls makes the list
            // longer than the size read: read the size again.
            if (CM_Get_Device_ID_ListW(enumerator, list, len, flags) != CR_SUCCESS) continue;
            return new List<string>(new string(list).Split('\0', StringSplitOptions.RemoveEmptyEntries));
        }
        return new List<string>();
    }

    /// <summary>The published INF (oemNN.inf) the devnode's driver came
    /// from, present or not, or null.</summary>
    private static string? DriverInfPathOf(uint devInst)
    {
        string? inf = GetStringProperty(devInst, DEVPKEY_Device_DriverInfPath);
        return string.IsNullOrEmpty(inf) ? null : inf;
    }

    /// <summary>The published INF (oemNN.inf) the devnode's driver came
    /// from, present or not, or null.</summary>
    private static string? DriverInfPathOf(string instanceId)
    {
        uint devInst;
        if (CM_Locate_DevNodeW(out devInst, instanceId, CM_LOCATE_DEVNODE_NORMAL) != CR_SUCCESS &&
            CM_Locate_DevNodeW(out devInst, instanceId, CM_LOCATE_DEVNODE_PHANTOM) != CR_SUCCESS)
            return null;
        return DriverInfPathOf(devInst);
    }

    private static string? GetStringProperty(uint devInst, DEVPROPKEY key)
    {
        uint size = 0;
        CM_Get_DevNode_PropertyW(devInst, ref key, out _, null, ref size, 0);
        if (size == 0) return null;
        var buf = new byte[size];
        if (CM_Get_DevNode_PropertyW(devInst, ref key, out uint type, buf, ref size, 0) != CR_SUCCESS ||
            type != DEVPROP_TYPE_STRING)
            return null;
        return System.Text.Encoding.Unicode.GetString(buf, 0, (int)size).TrimEnd('\0');
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DEVPROPKEY
    {
        public Guid fmtid;
        public uint pid;
    }

    private static readonly DEVPROPKEY DEVPKEY_Device_DriverInfPath =
        new() { fmtid = new Guid("a8b865dd-2e3d-4094-ad97-e593a70c75d6"), pid = 5 };

    private const uint DICD_GENERATE_ID = 0x00000001;
    private const uint DIF_REGISTERDEVICE = 0x00000019;
    private const uint DIF_REMOVE = 0x00000005;
    private const uint INSTALLFLAG_FORCE = 0x00000001;
    private const uint CM_GETIDLIST_FILTER_ENUMERATOR = 0x00000001;
    private const uint CM_LOCATE_DEVNODE_PHANTOM = 0x00000001;
    private const uint DEVPROP_TYPE_STRING = 0x00000012;

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_DevNode_PropertyW(uint dnDevInst, ref DEVPROPKEY propertyKey,
        out uint propertyType, byte[]? buffer, ref uint bufferSize, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_Device_ID_List_SizeW(out uint length, string? filter, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_Device_ID_ListW(string? filter, [Out] char[] buffer, uint length, uint flags);

    [DllImport("setupapi.dll", EntryPoint = "SetupDiCreateDeviceInfoList", SetLastError = true)]
    private static extern IntPtr SetupDiCreateDeviceInfoListForClass(ref Guid classGuid, IntPtr hwndParent);

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool SetupDiCreateDeviceInfoW(IntPtr deviceInfoSet, string deviceName,
        ref Guid classGuid, string? deviceDescription, IntPtr hwndParent, uint creationFlags,
        ref SP_DEVINFO_DATA deviceInfoData);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiCallClassInstaller(uint installFunction, IntPtr deviceInfoSet,
        ref SP_DEVINFO_DATA deviceInfoData);

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool SetupDiGetDeviceInstanceIdW(IntPtr deviceInfoSet,
        ref SP_DEVINFO_DATA deviceInfoData, [Out] char[] deviceInstanceId, uint deviceInstanceIdSize,
        out uint requiredSize);

    [DllImport("newdev.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool UpdateDriverForPlugAndPlayDevicesW(IntPtr hwndParent, string hardwareId,
        string fullInfPath, uint installFlags, out int rebootRequired);
}

#endif
