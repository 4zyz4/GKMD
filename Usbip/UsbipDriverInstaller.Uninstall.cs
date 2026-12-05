#if GKMD_WINDOWS

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32;

// Compiled only for the Windows TFM; the analyzer does not see the guard.
#pragma warning disable CA1416

namespace GKMD.Internal.Usbip;

/// <summary>Removes what GKMD installed of usbip-win2: its filter from the
/// root hub, the host controller devnode GKMD registered, the driver package
/// GKMD added, the staged files and the install record. A host controller or
/// driver package another program installed is left alone. The caller should
/// dispose its controllers first; GKMD's own imports are detached here.</summary>
internal static partial class UsbipDriverInstaller
{
    internal static UsbipInstallResult Uninstall(Action<string>? progress, bool force)
    {
        RequireElevation();

        using var mutex = new Mutex(false, TransportMutexName);
        bool held;
        try { held = mutex.WaitOne(TimeoutScale.Apply(600_000)); }
        catch (AbandonedMutexException) { held = true; }
        if (!held)
            throw new InvalidOperationException(
                "Another GKMD USB transport install or removal held the machine-wide lock for ten minutes.");

        try
        {
            UsbipInstallRecord? record = UsbipInstallRecord.Read();
            bool reboot = false;

            // 1. Detach GKMD's devices so no import holds the controller.
            progress?.Invoke("Detaching GKMD controllers...");
            UsbipBackend.DetachAllOwned();
            int imports = VhciClient.GetImportedDevices().Count;
            if (imports > 0 && !force)
                throw new InvalidOperationException(
                    $"{imports} USB/IP device(s) are still attached through the host controller. " +
                    "Detach them first, or call UninstallUsbipBackend(force: true).");

            // 2. Take GKMD's filter out of the hubs that list it.
            progress?.Invoke("Removing the USB root hub filter...");
            foreach (string hub in HubsListingFilter())
            {
                if (!UnlistHubFilter(hub))
                {
                    Debug.WriteLine($"UsbipDriverInstaller: {hub} still lists {HubFilterService}.");
                    reboot = true;
                }
            }

            // 3. Remove the host controller devnode GKMD registered. Doing
            // this before the service is deleted unloads the filter with the
            // hub.
            progress?.Invoke("Removing the USB host controller...");
            bool recordRemoved = false;
            foreach (HostController controller in OwnedControllers(record))
            {
                if (!UnregisterHostController(controller.InstanceId))
                {
                    Debug.WriteLine($"UsbipDriverInstaller: {controller.InstanceId} could not be removed.");
                    reboot = true;
                    continue;
                }
                if (!WaitForDevNodeGone(controller.InstanceId, 15_000))
                {
                    Debug.WriteLine($"UsbipDriverInstaller: {controller.InstanceId} is still in the tree.");
                    reboot = true;
                    continue;
                }
                if (record?.Instance != null &&
                    string.Equals(controller.InstanceId, record.Instance, StringComparison.OrdinalIgnoreCase))
                    recordRemoved = true;
            }

            // 4. Delete the filter service and its images. A filter still
            // loaded by a hub that GKMD does not own keeps the service until
            // the next boot.
            if (!DeleteHubFilterService() || !DeleteHubFilterImages())
                reboot = true;

            // 5. Delete the driver package only when GKMD added it and no
            // remaining controller runs it.
            progress?.Invoke("Removing the driver package...");
            if (record?.OemInf is string oem && record.PackageAdded)
            {
                // Skip only the devnode this uninstall actually removed: its
                // phantom may still carry the INF. A controller GKMD merely
                // upgraded, or one it failed to remove, still uses the
                // package and keeps it.
                string? removedInstance = recordRemoved ? record.Instance : null;
                if (AnyControllerUsesInf(oem, removedInstance))
                {
                    Debug.WriteLine($"UsbipDriverInstaller: {oem} is still used by another host controller; left.");
                }
                else
                {
                    int rc = RunPnputil($"/delete-driver {oem} /uninstall /force");
                    Debug.WriteLine($"UsbipDriverInstaller: pnputil /delete-driver {oem} -> {rc}");
                    if (rc != 0) reboot = true;
                    else DeleteOrphanedUdeService();
                }
            }

            // 6. Staged files and registry notes.
            progress?.Invoke("Removing staged files...");
            DeleteStaging();
            DeleteRegistryNotes();
            UsbipInstallRecord.Delete();

            progress?.Invoke(reboot
                ? "USB transport removed; restart Windows to finish."
                : "USB transport removed.");
            return reboot ? UsbipInstallResult.RebootRequired : UsbipInstallResult.Success;
        }
        finally { mutex.ReleaseMutex(); }
    }

    /// <summary>The devnodes GKMD registered: those carrying
    /// <c>ROOT\GKMD_OWNED_UDE</c>, plus the record's instance when the
    /// record says GKMD owned it.</summary>
    private static List<HostController> OwnedControllers(UsbipInstallRecord? record)
    {
        var owned = new List<HostController>();
        foreach (HostController controller in HostControllers())
        {
            bool byRecord = record?.Owned == true &&
                            string.Equals(controller.InstanceId, record.Instance, StringComparison.OrdinalIgnoreCase);
            if (controller.Owned || byRecord || IsOwnedInstance(controller.InstanceId))
                owned.Add(controller);
        }
        return owned;
    }

    private static bool WaitForDevNodeGone(string instanceId, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < TimeoutScale.Apply(timeoutMs))
        {
            if (CM_Locate_DevNodeW(out _, instanceId, CM_LOCATE_DEVNODE_NORMAL) != CR_SUCCESS) return true;
            Thread.Sleep(100);
        }
        return false;
    }

    /// <summary>True when any present or phantom host controller other than
    /// <paramref name="exceptInstance"/> still runs
    /// <paramref name="publishedInf"/>.</summary>
    private static bool AnyControllerUsesInf(string publishedInf, string? exceptInstance)
    {
        foreach (HostController controller in HostControllers())
        {
            if (exceptInstance != null &&
                string.Equals(controller.InstanceId, exceptInstance, StringComparison.OrdinalIgnoreCase))
                continue;
            uint devInst;
            if (CM_Locate_DevNodeW(out devInst, controller.InstanceId, CM_LOCATE_DEVNODE_NORMAL) != CR_SUCCESS &&
                CM_Locate_DevNodeW(out devInst, controller.InstanceId, CM_LOCATE_DEVNODE_PHANTOM) != CR_SUCCESS)
                continue;
            string? inf = GetStringProperty(devInst, DEVPKEY_Device_DriverInfPath);
            if (string.Equals(inf, publishedInf, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>Delete the host controller's service key once its package is
    /// gone. pnputil leaves the key behind in a stopped state on some
    /// machines; it is inert, and the next install rewrites it, but a
    /// complete removal does not leave it.</summary>
    private static void DeleteOrphanedUdeService()
    {
        try
        {
            List<string>? remaining = UdePackageNames();
            if (remaining == null || remaining.Count > 0) return;
            IntPtr scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
            if (scm == IntPtr.Zero) return;
            try
            {
                IntPtr svc = OpenServiceW(scm, "usbip2_ude", DELETE);
                if (svc == IntPtr.Zero) return;
                try
                {
                    if (!DeleteService(svc))
                    {
                        int err = Marshal.GetLastWin32Error();
                        if (err != ERROR_SERVICE_MARKED_FOR_DELETE)
                            Debug.WriteLine($"UsbipDriverInstaller: delete usbip2_ude service -> Win32 {err}.");
                    }
                }
                finally { CloseServiceHandle(svc); }
            }
            finally { CloseServiceHandle(scm); }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"UsbipDriverInstaller: usbip2_ude service not deleted: {ex.GetType().Name}.");
        }
    }

    private static bool DeleteHubFilterService()
    {
        IntPtr scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
        if (scm == IntPtr.Zero) return false;
        try
        {
            IntPtr svc = OpenServiceW(scm, HubFilterService, SERVICE_STOP | SERVICE_QUERY_STATUS | DELETE);
            if (svc == IntPtr.Zero)
            {
                int err = Marshal.GetLastWin32Error();
                // Nothing to remove.
                return err == ERROR_SERVICE_DOES_NOT_EXIST;
            }
            try
            {
                // A kernel filter cannot be stopped on its own; stopping asks
                // PnP to unload it when the last hub that uses it goes away.
                ControlService(svc, SERVICE_CONTROL_STOP, out _);
                if (DeleteService(svc)) return true;
                int err = Marshal.GetLastWin32Error();
                Debug.WriteLine($"UsbipDriverInstaller: DeleteService({HubFilterService}) -> Win32 {err}.");
                return err == ERROR_SERVICE_MARKED_FOR_DELETE;
            }
            finally { CloseServiceHandle(svc); }
        }
        finally { CloseServiceHandle(scm); }
    }

    private static bool DeleteHubFilterImages()
    {
        bool all = true;
        foreach (string image in HubFilterImages())
        {
            try { File.Delete(image); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Debug.WriteLine($"UsbipDriverInstaller: {image} not deleted: {ex.GetType().Name}.");
                all = false;
            }
        }
        return all;
    }

    private static void DeleteStaging()
    {
        try
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "GKMD", "usbip");
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine($"UsbipDriverInstaller: staging not deleted: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static void DeleteRegistryNotes()
    {
        try
        {
            Registry.LocalMachine.DeleteSubKeyTree(@"SOFTWARE\GKMD\UsbipHubRestart",
                throwOnMissingSubKey: false);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"UsbipDriverInstaller: restart note not deleted: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private const uint SERVICE_STOP = 0x0020;
    private const uint SERVICE_QUERY_STATUS = 0x0004;
    private const uint DELETE = 0x00010000;
    private const uint SERVICE_CONTROL_STOP = 0x00000001;
    private const int ERROR_SERVICE_DOES_NOT_EXIST = 1060;

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_STATUS
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteService(IntPtr service);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ControlService(IntPtr service, uint control, out SERVICE_STATUS status);
}

#endif
