#if GKMD_WINDOWS

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;
using Microsoft.Win32;

// The whole file is compiled only for the Windows TFM (see the #if at the top).
#pragma warning disable CA1416

namespace GKMD.Internal.Usbip;

// usbip-win2's root-hub filter on the root hub of GKMD's own host controller,
// and on no other hub. Windows' USB audio driver (usbaudio.sys) reads the bus
// time through the hub's bus interface (USB_BUS_INTERFACE_USBDI,
// QueryBusTime). Under the virtual host controller that call fails, and
// usbaudio then takes a speaker stream in 20 ms pairs where a real controller
// takes it one 10 ms period at a time. A game that renders to the controller
// speaker and to its main output from one audio engine drops samples on the
// main output. usbip-win2's filter answers that call and passes
// select-configuration, select-interface and pipe-reset requests to the host
// controller, which UDE does not.
//
// usbip-win2's installer adds the filter to every USB 3 root hub through its
// extension INF (usbip2_filter.inf, AddFilter on USB\ROOT_HUB30), and that
// install restarts every USB 3 root hub on the machine. GKMD does not. It runs
// the filter as a service of its own, GKMDUsbipFilter, and lists that service
// in the UpperFilters of its own host controller's root hub alone. The filter
// attaches only to a hub whose device belongs to \Driver\usbip2_ude, and no
// other hub lists it. A restart of that one hub loads it, which this does only
// while no device sits on the hub: the hub carries nothing but usbip imports.
//
// The image is usbip2_filter.sys of the pinned release, checked against its
// pinned hash (UsbipPackage.json), unmodified. Its signature is its own,
// embedded in the file, so no package goes into the driver store and no INF
// matches any device.
internal static partial class UsbipDriverInstaller
{
    /// <summary>The service GKMD runs the root-hub filter under, and the
    /// name a hub's UpperFilters lists. usbip-win2's own installer uses
    /// usbip2_filter, so the two never collide.</summary>
    internal const string HubFilterService = "GKMDUsbipFilter";

    /// <summary>The filter's file in the pinned package and its embedded
    /// resource name's last part.</summary>
    internal const string HubFilterFile = "usbip2_filter.sys";

    /// <summary>The driver object names of the two filters a hub's stack can
    /// show: usbip-win2's own install, and GKMD's.</summary>
    private const string VendorHubFilterDriver = @"\Driver\usbip2_filter";
    private const string VendorHubFilterService = "usbip2_filter";
    private const string OwnHubFilterDriver = @"\Driver\" + HubFilterService;

    /// <summary>SHA-256 of the pinned usbip2_filter.sys for this machine's
    /// architecture, as UsbipPackage.json lists it.</summary>
    internal static string PinnedHubFilterHash() =>
        RuntimeInformation.OSArchitecture == Architecture.Arm64
            ? "29734c76f96a33dcfdfbaf633997deb8af98df5b8f5c11195e5ac955f0a97399"
            : "b93a5fc3c23d56f9b49634742374e32f269e53f764caa2d5fcb43e3259f7eced";

    /// <summary>The image's file name: the service name and the first eight
    /// hex digits of its hash, so a later pin writes a new file beside an
    /// older one that a running hub still holds.</summary>
    internal static string HubFilterImageName => $"{HubFilterService}_{PinnedHubFilterHash()[..8]}.sys";

    /// <summary>Full path of the image the service loads.</summary>
    internal static string HubFilterImagePath => Path.Combine(Environment.SystemDirectory, "drivers", HubFilterImageName);

    /// <summary>The service's ImagePath value, the form an INF install
    /// writes.</summary>
    private static string HubFilterServiceBinary => @"\SystemRoot\System32\drivers\" + HubFilterImageName;

    /// <summary>The host controllers' interface list that the last pass on a
    /// create found every hub of acted on, or null.</summary>
    private static string? s_hubFilteredFor;

    /// <summary>What the last pass in this process found, for the probes:
    /// hubs seen, hubs whose stack holds a usbip filter, and hubs that list
    /// the filter and wait for their next start because devices are
    /// attached.</summary>
    internal static (int Hubs, int Filtered, int Waiting) LastHubFilterPass => (
        Volatile.Read(ref s_passHubs), Volatile.Read(ref s_passFiltered), Volatile.Read(ref s_passWaiting));
    private static int s_passHubs, s_passFiltered, s_passWaiting;

    /// <summary>True when GKMD's filter is already in every driven host
    /// controller's root hub, or is waiting for its next start. Best effort:
    /// a non-elevated create cannot write the image, the service or the hub's
    /// UpperFilters, and simply leaves the transport as it is.</summary>
    internal static bool EnsureHubFilter(Action<string>? progress = null)
    {
        if (!VhciClient.IsAvailable() || !IsElevated()) return false;

        string? list = VhciClient.InterfaceList();
        if (list != null && string.Equals(list, Volatile.Read(ref s_hubFilteredFor), StringComparison.Ordinal))
            return true;

        bool ran = false;
        try
        {
            ran = TryRunUnderTransportLock(() =>
            {
                string? now = VhciClient.InterfaceList();
                if (now != null && string.Equals(now, Volatile.Read(ref s_hubFilteredFor), StringComparison.Ordinal))
                    return;
                RunHubFilterPass(progress, now);
            });
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"UsbipDriverInstaller: root hub filter not checked: {ex.GetType().Name}: {ex.Message}");
        }
        return ran;
    }

    /// <summary>Run <paramref name="work"/> under the machine-wide transport
    /// lock taken with no wait. False, with nothing run, when another program
    /// holds it; a later create tries again.</summary>
    private static bool TryRunUnderTransportLock(Action work)
    {
        Mutex m;
        try { m = new Mutex(false, TransportMutexName); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return false;
        }
        using (m)
        {
            bool held;
            try { held = m.WaitOne(0); }
            catch (AbandonedMutexException) { held = true; }
            if (!held) return false;
            try { work(); return true; }
            finally { m.ReleaseMutex(); }
        }
    }

    /// <summary>One pass and its bookkeeping. The caller holds the transport
    /// lock. A pass whose every hub reached a state no later create in this
    /// process changes keeps the list, so creates pass over it. A hub not
    /// checked, because a lock was held elsewhere, the hub was down for
    /// another reason or a step failed, leaves it for the next create.</summary>
    private static void RunHubFilterPass(Action<string>? progress, string? list)
    {
        var (hubs, filtered, waiting, unchecked_) = AttachHubFilters(progress);
        Debug.WriteLine($"UsbipDriverInstaller: root hub filter pass: {hubs} hub(s), {filtered} filtered, " +
                        $"{waiting} waiting, {unchecked_} not checked.");
        Volatile.Write(ref s_passHubs, hubs);
        Volatile.Write(ref s_passFiltered, filtered);
        Volatile.Write(ref s_passWaiting, waiting);
        if (list != null && hubs > 0 && unchecked_ == 0)
            Volatile.Write(ref s_hubFilteredFor, list);
    }

    /// <summary>One pass over the driven host controllers. The caller holds
    /// the transport lock.</summary>
    private static (int Hubs, int Filtered, int Waiting, int Unchecked) AttachHubFilters(Action<string>? progress)
    {
        int hubs = 0, filtered = 0, waiting = 0, unchecked_ = 0;
        foreach (uint controller in DrivenHostControllerNodes())
        {
            hubs++;
            try
            {
                switch (AttachHubFilter(controller, WaitForRootHub(controller), progress))
                {
                    case HubFilterState.Loaded: filtered++; break;
                    case HubFilterState.Waiting: waiting++; break;
                    case HubFilterState.Unavailable:
                    case HubFilterState.Failed: break;
                    default: unchecked_++; break;
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"UsbipDriverInstaller: root hub filter on {DeviceIdOf(controller)} not checked: " +
                                $"{ex.GetType().Name}: {ex.Message}");
                unchecked_++;
            }
        }
        return (hubs, filtered, waiting, unchecked_);
    }

    private enum HubFilterState { Loaded, Waiting, Unavailable, Failed, NotChecked }

    /// <summary>A hub restart's outcome: the hub back as asked within the
    /// budget, the removal refused with the hub left as it was, the hub not
    /// back as asked, the restart still running when the budget ran out, or
    /// no restart because a device was on the hub or an attach held the
    /// gate.</summary>
    private enum HubRestart { Back, Refused, NotBack, Running, Busy }

    // ── The gate between a hub restart and the attaches ──────────────────

    /// <summary>The name of the machine-wide gate between a root hub's
    /// restart and the attaches. A restart holds it from its last check that
    /// no device sits on the hub to its end, and an attach holds it across
    /// its plugin request (VhciClient.Attach), so no device lands on a hub
    /// that a restart takes away.</summary>
    internal const string HubRestartGateObject = "GKMD-USBIP-HUBRESTART";

    /// <summary>Hold the hub restart gate until the scope ends, waiting up to
    /// 30 s for a restart or another attach in any program to end. An
    /// abandoned gate is taken. While another holds it,
    /// <paramref name="whileWaiting"/> runs every 250 ms. A gate that cannot
    /// be opened, on a process that cannot create the global object, is a
    /// no-op scope: the attach proceeds as it did before the filter existed.
    /// Throws when the gate is held past the 30 s. Dispose the scope on the
    /// thread that made it.</summary>
    internal static IDisposable HoldHubRestartGate(Action? whileWaiting = null)
    {
        Mutex m;
        try { m = new Mutex(false, @"Global\" + HubRestartGateObject); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return NoopScope.Instance;
        }

        int budget = TimeoutScale.Apply(30_000);
        var sw = Stopwatch.StartNew();
        bool held;
        try { held = m.WaitOne(0); }
        catch (AbandonedMutexException) { held = true; }
        while (!held && sw.ElapsedMilliseconds < budget)
        {
            whileWaiting?.Invoke();
            long left = Math.Max(0, budget - sw.ElapsedMilliseconds);
            try { held = m.WaitOne((int)(whileWaiting == null ? left : Math.Min(left, 250))); }
            catch (AbandonedMutexException) { held = true; }
        }
        if (held) return new MutexHold(m);
        m.Dispose();
        throw new InvalidOperationException(
            "A GKMD USB/IP root hub restart or another program's attach held the attach gate for 30 s, " +
            "so the device was not plugged in.");
    }

    private sealed class NoopScope : IDisposable
    {
        internal static readonly NoopScope Instance = new();
        public void Dispose() { }
    }

    private sealed class MutexHold : IDisposable
    {
        private readonly Mutex _m;
        private bool _done;
        internal MutexHold(Mutex m) => _m = m;
        public void Dispose()
        {
            if (_done) return;
            _done = true;
            _m.ReleaseMutex();
            _m.Dispose();
        }
    }

    /// <summary>Hubs this process started or enumerated again after finding
    /// them down: once each.</summary>
    private static readonly HashSet<string> s_hubRecoveryTried = new(StringComparer.OrdinalIgnoreCase);

    private static bool FirstRecoveryHere(string hubId)
    {
        lock (s_hubRecoveryTried) return s_hubRecoveryTried.Add(hubId);
    }

    /// <summary>The filter on one root hub, <paramref name="hub"/>, or 0 when
    /// the host controller published none. Loaded when a usbip filter is in
    /// the hub's stack after the call. Waiting when the hub lists GKMD's and
    /// loads it at its next start: devices are attached, Windows refused the
    /// hub's restart, or a restart was tried this Windows session.
    /// Unavailable when the filter cannot run on the hub: its service is
    /// marked for deletion, or the host controller runs a usbip-win2 release
    /// other than the pinned one. Failed when this pin's filter failed on the
    /// hub, now or before. NotChecked when a lock or the gate was held
    /// elsewhere, the hub is down for another reason, a restart still runs,
    /// or a step failed.</summary>
    private static HubFilterState AttachHubFilter(uint controller, uint hub, Action<string>? progress)
    {
        string id = hub != 0 ? DeviceIdOf(hub) : DeviceIdOf(controller) + @"\root hub";
        using var pnp = TryHoldPnpLock(0);
        if (pnp == null) return HubFilterState.NotChecked;

        // The hub's restart on its own thread, in the steps of the host
        // controller's repair: start it, and when that fails, or removeFirst
        // asks, remove it and start it again, then have its parent enumerate
        // it. Back when the controller's root hub returns within the budget:
        // with GKMD's filter in its stack (withFilter), or started (not
        // withFilter).
        HubRestart Restart(uint target, bool removeFirst, bool withFilter)
        {
            var sw = Stopwatch.StartNew();
            int remove = int.MinValue, start = int.MinValue, tried = 0;
            uint veto = 0;
            var worker = new Thread(() =>
            {
                Mutex? gate = null;
                bool held = false;
                try
                {
                    gate = new Mutex(false, @"Global\" + HubRestartGateObject);
                    try { held = gate.WaitOne(0); }
                    catch (AbandonedMutexException) { held = true; }
                    if (!held) return;
                    // Every removal is of a hub with no device on it and no
                    // import on its host controller, checked under the gate.
                    bool Empty() => CM_Get_Child(out _, target, 0) != CR_SUCCESS &&
                                    VhciClient.GetImportedDevices().Count == 0;
                    if (removeFirst && !Empty()) return;
                    NoteHubRestartTried(id);
                    tried = 1;
                    if (!removeFirst)
                    {
                        start = CM_Setup_DevNode(target, CM_SETUP_DEVNODE_READY);
                        if (start == CR_SUCCESS || !Empty()) return;
                    }
                    remove = CM_Query_And_Remove_SubTreeW(target, out veto, IntPtr.Zero, 0, CM_REMOVE_UI_OK);
                    if (remove != CR_SUCCESS) return;
                    start = CM_Setup_DevNode(target, CM_SETUP_DEVNODE_READY);
                    // The hub's record may be gone with the removal. Its
                    // parent enumerates it again.
                    if (start != CR_SUCCESS) CM_Reenumerate_DevNode(controller, 0);
                }
                catch { /* the outcome below is the verdict */ }
                finally
                {
                    if (held) gate!.ReleaseMutex();
                    gate?.Dispose();
                }
            }) { IsBackground = true, Name = "GKMDUsbipHubRestart" };
            worker.Start();
            int budget = TimeoutScale.Apply(15_000);
            HubRestart outcome =
                !worker.Join(budget) ? HubRestart.Running
                : tried == 0 ? HubRestart.Busy
                : removeFirst && remove != CR_SUCCESS ? HubRestart.Refused
                : HubBack(controller, withFilter,
                          Math.Max(TimeoutScale.Apply(5_000), budget - (int)sw.ElapsedMilliseconds))
                    ? HubRestart.Back
                    : HubRestart.NotBack;
            Debug.WriteLine(
                $"UsbipDriverInstaller: {id} restarted {(withFilter ? "for" : "without")} the root hub " +
                $"filter (remove CR {Volatile.Read(ref remove)}, veto {Volatile.Read(ref veto)}, " +
                $"setup CR {Volatile.Read(ref start)}): {outcome} after {sw.ElapsedMilliseconds} ms.");
            return outcome;
        }

        // A hub that is not started gets five seconds, as one still starting
        // at sign-in needs. Null when it runs, else the state to report. A
        // hub down with a driver failure while it lists GKMD's filter has the
        // filter as its suspect: the filter leaves the list, the hub starts
        // without it, and no pass adds this pin again (HubFilterFailed),
        // unless the filter's service or image is missing, which is no fault
        // of the filter's. A hub down for another reason, one whose restart
        // ended between its removal and its start, is started once in this
        // process, and one not in the tree is enumerated again. A disabled
        // hub stays as it is.
        HubFilterState? Down()
        {
            if (HubRunning(controller)) return null;
            if (CM_Get_Child(out uint down, controller, 0) != CR_SUCCESS)
            {
                if (!FirstRecoveryHere(id)) return HubFilterState.NotChecked;
                int again = CM_Reenumerate_DevNode(controller, 0);
                Debug.WriteLine($"UsbipDriverInstaller: {id} is not in the tree; its host controller " +
                                $"enumerated it again (CR {again}).");
                return WaitForRootHub(controller) != 0 && HubRunning(controller)
                    ? null
                    : HubFilterState.NotChecked;
            }
            if (CM_Get_DevNode_Status(out _, out uint problem, down, 0) != CR_SUCCESS)
                return HubFilterState.NotChecked;
            string[] listedNow = GetMultiSz(down, CM_DRP_UPPERFILTERS);
            if (FilterFailure(problem) && Array.Exists(listedNow, IsOwnFilter))
            {
                bool intact = HubFilterServiceIntact();
                string[] without = Array.FindAll(listedNow, f => !IsOwnFilter(f));
                byte[] value = MultiSzToBytes(without);
                int cr = CM_Set_DevNode_Registry_PropertyW(down, CM_DRP_UPPERFILTERS,
                    without.Length == 0 ? null : value, without.Length == 0 ? 0u : (uint)value.Length, 0);
                if (intact) NoteHubFilterFailed();
                Debug.WriteLine($"UsbipDriverInstaller: {id} listed the root hub filter and stayed down " +
                                $"with problem {problem}: unlisted (CR {cr}); " +
                                (intact ? "this filter is not added again." :
                                          "its service or image was missing, so a later pass adds it again."));
                if (cr == CR_SUCCESS) Restart(down, removeFirst: false, withFilter: false);
                return intact ? HubFilterState.Failed : HubFilterState.NotChecked;
            }
            if (problem == CM_PROB_DISABLED || !FirstRecoveryHere(id)) return HubFilterState.NotChecked;
            return Restart(down, removeFirst: false, withFilter: false) == HubRestart.Back
                ? null
                : HubFilterState.NotChecked;
        }

        if (hub == 0 || !IsStarted(hub))
        {
            if (Down() is { } state) return state;
            if (CM_Get_Child(out uint up, controller, 0) != CR_SUCCESS || !IsStarted(up))
                return HubFilterState.NotChecked;
            hub = up;
        }

        string[] stack = GetStackProperty(hub);
        string[] upper = GetMultiSz(hub, CM_DRP_UPPERFILTERS);
        bool listed = Array.Exists(upper, IsOwnFilter);
        bool vendorLoaded = Array.Exists(stack, d => d.Equals(VendorHubFilterDriver, StringComparison.OrdinalIgnoreCase));
        bool vendorListed = Array.Exists(upper, f => f.Equals(VendorHubFilterService, StringComparison.OrdinalIgnoreCase));
        bool ownLoaded = Array.Exists(stack, IsOwnFilterDriver);

        if (vendorLoaded || vendorListed || HubFilterFailed())
        {
            // usbip-win2's own install serves this hub, is listed to serve it
            // at the next start, or GKMD's filter failed on it before. A
            // second filter of the same code would send each request to the
            // host controller twice, so GKMD's leaves the list either way,
            // and a hub that runs it lets it go at its next start.
            if (listed)
            {
                string[] rest = Array.FindAll(upper, f => !IsOwnFilter(f));
                byte[] restValue = MultiSzToBytes(rest);
                int cr = CM_Set_DevNode_Registry_PropertyW(hub, CM_DRP_UPPERFILTERS,
                    rest.Length == 0 ? null : restValue, rest.Length == 0 ? 0u : (uint)restValue.Length, 0);
                Debug.WriteLine($"UsbipDriverInstaller: {id} " +
                                $"{(vendorLoaded ? "runs usbip-win2's own filter" :
                                   vendorListed ? "lists usbip-win2's own filter" : "had GKMD's filter fail")}; " +
                                $"GKMD's left its UpperFilters (CR {cr}).");
            }
            return vendorLoaded ? HubFilterState.Loaded
                : vendorListed ? HubFilterState.Unavailable
                : HubFilterState.Failed;
        }

        // The filter goes only over the host controller release it ships
        // with. An older usbip2_ude reads the filter's markers in its own
        // form, and every installer that puts one there adds usbip-win2's
        // own filter, which the branch above keeps.
        if (!IsPinnedPackage(GetStringProperty(controller, DEVPKEY_Device_DriverInfPath) ?? ""))
        {
            if (listed)
            {
                string[] rest = Array.FindAll(upper, f => !IsOwnFilter(f));
                byte[] restValue = MultiSzToBytes(rest);
                int cr = CM_Set_DevNode_Registry_PropertyW(hub, CM_DRP_UPPERFILTERS,
                    rest.Length == 0 ? null : restValue, rest.Length == 0 ? 0u : (uint)restValue.Length, 0);
                Debug.WriteLine($"UsbipDriverInstaller: {id}'s host controller runs another usbip-win2 " +
                                $"release; GKMD's filter left its UpperFilters (CR {cr}).");
            }
            return HubFilterState.Unavailable;
        }

        var service = EnsureHubFilterService();
        if (service == HubFilterServiceState.Unavailable) return HubFilterState.Unavailable;
        if (ownLoaded && service == HubFilterServiceState.Current && listed) return HubFilterState.Loaded;

        if (!listed)
        {
            var with = new string[upper.Length + 1];
            Array.Copy(upper, with, upper.Length);
            with[upper.Length] = HubFilterService;
            byte[] value = MultiSzToBytes(with);
            int cr = CM_Set_DevNode_Registry_PropertyW(hub, CM_DRP_UPPERFILTERS, value, (uint)value.Length, 0);
            if (cr != CR_SUCCESS)
            {
                Debug.WriteLine($"UsbipDriverInstaller: {id} UpperFilters not written (CR {cr}).");
                return HubFilterState.NotChecked;
            }
            Debug.WriteLine($"UsbipDriverInstaller: {id} lists {HubFilterService} in its UpperFilters.");
        }

        // The filter loads when the hub starts. Only a hub that carries no
        // device restarts here: every device on it is an import, and a
        // restart would take each one away from the program that holds it.
        // The restart's own thread checks again under the gate.
        int imports = VhciClient.GetImportedDevices().Count;
        if (CM_Get_Child(out _, hub, 0) == CR_SUCCESS || imports > 0)
        {
            progress?.Invoke("The USB root hub filter loads at the hub's next start.");
            Debug.WriteLine($"UsbipDriverInstaller: {id} has devices attached ({imports} import(s)); " +
                            "the root hub filter loads at the hub's next start.");
            return HubFilterState.Waiting;
        }
        if (HubRestartTried(id))
        {
            progress?.Invoke("The USB root hub filter loads at the hub's next start.");
            Debug.WriteLine($"UsbipDriverInstaller: {id} had its restart tried this Windows session; " +
                            "the root hub filter loads at the hub's next start.");
            return HubFilterState.Waiting;
        }

        progress?.Invoke("Attaching the USB root hub filter...");
        switch (Restart(hub, removeFirst: true, withFilter: true))
        {
            case HubRestart.Back:
                DeleteOlderHubFilterImages();
                return HubFilterState.Loaded;
            case HubRestart.Refused:
                // Windows refused the removal, and the hub runs as it was.
                return HubFilterState.Waiting;
            case HubRestart.NotBack:
                // A hub down with a driver failure loses the filter. One that
                // runs without it loads it at its next start.
                if (Down() is { } state) return state;
                return HubFilterState.Waiting;
            default:
                // A device or an attach came first, or the restart still
                // runs: the gate keeps attaches off the hub until it ends. A
                // later pass reads the outcome.
                return HubFilterState.NotChecked;
        }
    }

    private static bool IsOwnFilter(string service) =>
        service.Equals(HubFilterService, StringComparison.OrdinalIgnoreCase);

    private static bool IsOwnFilterDriver(string driver) =>
        driver.Equals(OwnHubFilterDriver, StringComparison.OrdinalIgnoreCase);

    /// <summary>The problem codes a hub shows when a driver in its stack
    /// failed: its image did not load, was blocked or is unsigned, its
    /// DriverEntry or AddDevice failed, its service is disabled or
    /// unreadable or its configuration in the registry is bad, or the stack
    /// failed the start or after it (cfg.h). A hub that is disabled, held for
    /// eject, waiting on a driver's earlier unload or on its own removal
    /// shows another.</summary>
    private static bool FilterFailure(uint problem) => problem is
        CM_PROB_FAILED_START or CM_PROB_REGISTRY or CM_PROB_FAILED_ADD or CM_PROB_DISABLED_SERVICE
        or CM_PROB_FAILED_DRIVER_ENTRY or CM_PROB_DRIVER_FAILED_LOAD or CM_PROB_DRIVER_SERVICE_KEY_INVALID
        or CM_PROB_FAILED_POST_START or CM_PROB_DRIVER_BLOCKED or CM_PROB_UNSIGNED_DRIVER;

    /// <summary>True when the filter's service exists and is not marked for
    /// deletion, and the image it names is on disk.</summary>
    private static bool HubFilterServiceIntact()
    {
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(
                $@"SYSTEM\CurrentControlSet\Services\{HubFilterService}");
            if (k == null || (k.GetValue("DeleteFlag") is int flag && flag != 0)) return false;
            if (k.GetValue("ImagePath", null, RegistryValueOptions.DoNotExpandEnvironmentNames)
                is not string image) return false;
            const string root = @"\SystemRoot\";
            string path = image.StartsWith(root, StringComparison.OrdinalIgnoreCase)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), image[root.Length..])
                : image;
            return File.Exists(path);
        }
        catch { return false; }
    }

    /// <summary>True when the devnode is started with no problem.</summary>
    private static bool IsStarted(uint devInst) =>
        CM_Get_DevNode_Status(out uint status, out uint problem, devInst, 0) == CR_SUCCESS
        && (status & DN_STARTED) != 0 && problem == 0;

    /// <summary>True when the controller's root hub is in the tree and
    /// started, waiting up to five seconds for it to start.</summary>
    private static bool HubRunning(uint controller)
    {
        var sw = Stopwatch.StartNew();
        int budget = TimeoutScale.Apply(5_000);
        while (true)
        {
            if (CM_Get_Child(out uint hub, controller, 0) == CR_SUCCESS && IsStarted(hub)) return true;
            if (sw.ElapsedMilliseconds >= budget) return false;
            Thread.Sleep(100);
        }
    }

    private enum HubFilterServiceState { Current, Changed, Unavailable }

    /// <summary>The filter's image and service: Current when the image file
    /// is present at its pinned hash and the service points at it as an
    /// on-demand kernel driver, Changed when this call pointed the service at
    /// it, so a hub that loaded an earlier image runs that one until its next
    /// start, and Unavailable when the service is marked for deletion, which
    /// Windows finishes at its next start. Writes what is missing or
    /// different. Throws when the image cannot be written or the service
    /// cannot be created.</summary>
    private static HubFilterServiceState EnsureHubFilterService()
    {
        string image = HubFilterImagePath;
        if (!File.Exists(image) || !Sha256Of(image).Equals(PinnedHubFilterHash(), StringComparison.OrdinalIgnoreCase))
            WriteHubFilterImage(image);

        IntPtr scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT | SC_MANAGER_CREATE_SERVICE);
        if (scm == IntPtr.Zero)
            throw new InvalidOperationException(
                $"The service control manager could not be opened (Win32 {Marshal.GetLastWin32Error()}).");
        try
        {
            IntPtr svc = CreateServiceW(scm, HubFilterService, "GKMD USB/IP root hub filter",
                SERVICE_QUERY_CONFIG | SERVICE_CHANGE_CONFIG, SERVICE_KERNEL_DRIVER, SERVICE_DEMAND_START,
                SERVICE_ERROR_NORMAL, HubFilterServiceBinary, null, IntPtr.Zero, null, null, null);
            if (svc != IntPtr.Zero)
            {
                CloseServiceHandle(svc);
                Debug.WriteLine($"UsbipDriverInstaller: service {HubFilterService} created for {HubFilterImageName}.");
                return HubFilterServiceState.Current;
            }
            int err = Marshal.GetLastWin32Error();
            if (err == ERROR_SERVICE_MARKED_FOR_DELETE)
            {
                // A removal deleted it while a hub held it. Windows finishes
                // the deletion when it next starts, and a pass after that
                // creates it again.
                Debug.WriteLine($"UsbipDriverInstaller: service {HubFilterService} is marked for deletion " +
                                "until Windows next starts; the root hub filter waits.");
                return HubFilterServiceState.Unavailable;
            }
            if (err != ERROR_SERVICE_EXISTS)
                throw new InvalidOperationException(
                    $"The {HubFilterService} service could not be created (Win32 {err}).");

            // It exists: point it at the pinned image as an on-demand kernel
            // driver, whatever an earlier pin set.
            if (string.Equals(ServiceImagePath(HubFilterService), HubFilterServiceBinary,
                    StringComparison.OrdinalIgnoreCase))
                return HubFilterServiceState.Current;
            svc = OpenServiceW(scm, HubFilterService, SERVICE_QUERY_CONFIG | SERVICE_CHANGE_CONFIG);
            if (svc == IntPtr.Zero)
                throw new InvalidOperationException(
                    $"The {HubFilterService} service could not be opened (Win32 {Marshal.GetLastWin32Error()}).");
            try
            {
                if (!ChangeServiceConfigW(svc, SERVICE_KERNEL_DRIVER, SERVICE_DEMAND_START, SERVICE_ERROR_NORMAL,
                        HubFilterServiceBinary, null, IntPtr.Zero, null, null, null, null))
                    throw new InvalidOperationException(
                        $"The {HubFilterService} service could not be changed (Win32 {Marshal.GetLastWin32Error()}).");
            }
            finally { CloseServiceHandle(svc); }
            Debug.WriteLine($"UsbipDriverInstaller: service {HubFilterService} now loads {HubFilterImageName}.");
            // A hub that loaded the earlier image runs it until its next
            // start.
            return HubFilterServiceState.Changed;
        }
        finally { CloseServiceHandle(scm); }
    }

    /// <summary>Write the embedded filter for this machine's architecture to
    /// <paramref name="image"/> through a file beside it, checked against the
    /// pinned hash before it takes the name.</summary>
    private static void WriteHubFilterImage(string image)
    {
        string arch = ArchitectureName;
        string logical = $"GKMD.Usbip.{arch}.{HubFilterFile}";
        string partial = image + ".new";
        using (var src = typeof(UsbipDriverInstaller).Assembly.GetManifestResourceStream(logical)
                         ?? throw new InvalidOperationException(
                             $"Embedded resource '{logical}' is missing from the GKMD assembly."))
        using (var dst = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None))
            src.CopyTo(dst);
        try
        {
            string got = Sha256Of(partial);
            if (!got.Equals(PinnedHubFilterHash(), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    $"The embedded {HubFilterFile} hashes {got}, not the pinned {PinnedHubFilterHash()}.");
            File.Move(partial, image, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(partial)) File.Delete(partial); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        Debug.WriteLine($"UsbipDriverInstaller: wrote {image}.");
    }

    /// <summary>Images an earlier pin wrote, once a hub runs the current one.
    /// One a hub still holds stays for a later pass.</summary>
    private static void DeleteOlderHubFilterImages()
    {
        try
        {
            string dir = Path.GetDirectoryName(HubFilterImagePath)!;
            foreach (string f in Directory.EnumerateFiles(dir, HubFilterService + "_*.sys"))
            {
                if (string.Equals(Path.GetFileName(f), HubFilterImageName, StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    File.Delete(f);
                    Debug.WriteLine($"UsbipDriverInstaller: deleted the earlier filter image {f}.");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    // ── For a later removal ──────────────────────────────────────────────

    /// <summary>The USB 3 root hubs, present or not, whose UpperFilters list
    /// GKMD's filter.</summary>
    internal static List<string> HubsListingFilter()
    {
        var found = new List<string>();
        foreach (string id in DeviceIdList("USB"))
        {
            if (!id.StartsWith(@"USB\ROOT_HUB30\", StringComparison.OrdinalIgnoreCase)) continue;
            if (CM_Locate_DevNodeW(out uint devInst, id, CM_LOCATE_DEVNODE_PHANTOM) != CR_SUCCESS) continue;
            if (Array.Exists(GetMultiSz(devInst, CM_DRP_UPPERFILTERS), IsOwnFilter))
                found.Add(id);
        }
        return found;
    }

    /// <summary>Take GKMD's filter out of a hub's UpperFilters, under the PnP
    /// lock. The hub runs without it from its next start. True when the list
    /// no longer names it.</summary>
    internal static bool UnlistHubFilter(string hubId)
    {
        using var pnp = TryHoldPnpLock(0);
        if (pnp == null) return false;
        if (CM_Locate_DevNodeW(out uint devInst, hubId, CM_LOCATE_DEVNODE_PHANTOM) != CR_SUCCESS) return false;
        string[] upper = GetMultiSz(devInst, CM_DRP_UPPERFILTERS);
        var rest = Array.FindAll(upper, f => !IsOwnFilter(f));
        if (rest.Length == upper.Length) return true;
        byte[] value = MultiSzToBytes(rest);
        int cr = CM_Set_DevNode_Registry_PropertyW(devInst, CM_DRP_UPPERFILTERS,
            rest.Length == 0 ? null : value, rest.Length == 0 ? 0u : (uint)value.Length, 0);
        return cr == CR_SUCCESS
            && !Array.Exists(GetMultiSz(devInst, CM_DRP_UPPERFILTERS), IsOwnFilter);
    }

    /// <summary>Every filter image GKMD wrote, of any pin, and a partial
    /// write's file.</summary>
    internal static List<string> HubFilterImages()
    {
        var found = new List<string>();
        try
        {
            string dir = Path.GetDirectoryName(HubFilterImagePath)!;
            foreach (string pattern in new[] { HubFilterService + "_*.sys", HubFilterService + "_*.sys.new" })
                found.AddRange(Directory.EnumerateFiles(dir, pattern));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return found;
    }

    /// <summary>The service's ImagePath, or null.</summary>
    internal static string? ServiceImagePath(string service)
    {
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(
                $@"SYSTEM\CurrentControlSet\Services\{service}");
            return k?.GetValue("ImagePath", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
        }
        catch { return null; }
    }

    /// <summary>Where the root-hub filter stands, for the status query. A
    /// read-only pass: it does not create the service, write UpperFilters or
    /// restart a hub.</summary>
    internal static GKUsbipFilterState GetFilterState()
    {
        bool waiting = false;
        foreach (uint controller in DrivenHostControllerNodes())
        {
            // The filter ships with the pinned host controller release only.
            string? inf = GetStringProperty(controller, DEVPKEY_Device_DriverInfPath);
            if (inf != null && !IsPinnedPackage(inf)) return GKUsbipFilterState.Unavailable;

            if (CM_Get_Child(out uint hub, controller, 0) != CR_SUCCESS) continue;
            string[] stack = GetStackProperty(hub);
            if (Array.Exists(stack, d =>
                    d.Equals(VendorHubFilterDriver, StringComparison.OrdinalIgnoreCase) ||
                    IsOwnFilterDriver(d)))
                return GKUsbipFilterState.Loaded;

            string[] upper = GetMultiSz(hub, CM_DRP_UPPERFILTERS);
            if (Array.Exists(upper, IsOwnFilter) ||
                Array.Exists(upper, f => f.Equals(VendorHubFilterService, StringComparison.OrdinalIgnoreCase)))
                waiting = true;
        }
        if (HubFilterFailed()) return GKUsbipFilterState.Failed;
        if (waiting) return GKUsbipFilterState.Waiting;
        return GKUsbipFilterState.None;
    }

    /// <summary>A multi-line snapshot for the install probe: each driven host
    /// controller's root hub, its UpperFilters and driver stack, and the
    /// filter service and image.</summary>
    internal static string DescribeHubFilter()
    {
        var sb = new StringBuilder();
        foreach (uint controller in DrivenHostControllerNodes())
        {
            sb.AppendLine($"controller {DeviceIdOf(controller)}");
            uint hub = WaitForRootHub(controller);
            if (hub == 0) { sb.AppendLine("  no root hub"); continue; }
            sb.AppendLine($"  root hub {DeviceIdOf(hub)}");
            sb.AppendLine($"  UpperFilters: {string.Join(",", GetMultiSz(hub, CM_DRP_UPPERFILTERS))}");
            sb.AppendLine($"  Stack: {string.Join(",", GetStackProperty(hub))}");
            sb.AppendLine($"  started: {IsStarted(hub)}");
        }
        sb.AppendLine($"service: {ServiceImagePath(HubFilterService) ?? "<none>"}");
        sb.AppendLine($"image: {HubFilterImagePath} exists={File.Exists(HubFilterImagePath)}");
        sb.AppendLine($"failed-note: {HubFilterFailed()}");
        return sb.ToString();
    }

    // ── The failed-filter note ────────────────────────────────────────────

    /// <summary>The registry value that holds the pinned filter's hash once
    /// that filter failed to come up on a hub. No pass adds that filter
    /// again: a hub that cannot start with it would leave the machine with no
    /// USB/IP device at all. A later pin is tried afresh.</summary>
    private const string HubFilterFailedValue = "HubFilterFailed";
    private const string HubFilterKey = @"SOFTWARE\GKMD\Usbip";

    private static bool HubFilterFailed()
    {
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(HubFilterKey);
            return string.Equals(k?.GetValue(HubFilterFailedValue) as string,
                PinnedHubFilterHash(), StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private static void NoteHubFilterFailed()
    {
        try
        {
            using var k = Registry.LocalMachine.CreateSubKey(HubFilterKey);
            k.SetValue(HubFilterFailedValue, PinnedHubFilterHash(), RegistryValueKind.String);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"UsbipDriverInstaller: the filter's failure not noted: {ex.GetType().Name}: {ex.Message}");
        }
    }

    // ── One hub restart a Windows session ─────────────────────────────────

    /// <summary>A volatile key, which Windows drops when it next starts: a
    /// value for each root hub a restart was tried on since then. A hub that
    /// Windows refused to restart, or whose restart still runs, is not
    /// restarted for the filter again until then.</summary>
    private const string HubRestartKey = @"SOFTWARE\GKMD\UsbipHubRestart";

    private static bool HubRestartTried(string hubId)
    {
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(HubRestartKey);
            return k?.GetValue(hubId) != null;
        }
        catch { return false; }
    }

    private static void NoteHubRestartTried(string hubId)
    {
        try
        {
            using var k = Registry.LocalMachine.CreateSubKey(HubRestartKey,
                RegistryKeyPermissionCheck.Default, RegistryOptions.Volatile);
            k.SetValue(hubId, DateTime.UtcNow.ToString("o", System.Globalization.CultureInfo.InvariantCulture),
                RegistryValueKind.String);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"UsbipDriverInstaller: the hub restart not noted: {ex.GetType().Name}: {ex.Message}");
        }
    }

    // ── The PnP lock ─────────────────────────────────────────────────────

    /// <summary>The machine-wide lock over GKMD's devnode property writes.
    /// Held with no wait by the filter pass, as every transport deploy holds
    /// it; another program's write leaves the pass for a later create.</summary>
    private const string PnpMutexObject = "GKMD-USBIP-PNP";

    private static IDisposable? TryHoldPnpLock(int timeoutMs)
    {
        Mutex m;
        try { m = new Mutex(false, @"Global\" + PnpMutexObject); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return null;
        }
        bool held;
        try { held = m.WaitOne(timeoutMs); }
        catch (AbandonedMutexException) { held = true; }
        if (!held) { m.Dispose(); return null; }
        return new MutexHold(m);
    }

    // ── Host controllers and hubs ─────────────────────────────────────────

    /// <summary>Each present host controller of the transport that has a
    /// driver: the devnodes whose root hubs carry the imports.</summary>
    private static List<uint> DrivenHostControllerNodes()
    {
        var found = new List<uint>();
        foreach (HostController controller in HostControllers())
        {
            if (!controller.Present || !controller.HasDriver) continue;
            if (CM_Locate_DevNodeW(out uint devInst, controller.InstanceId, CM_LOCATE_DEVNODE_NORMAL) == CR_SUCCESS)
                found.Add(devInst);
        }
        return found;
    }

    /// <summary>The host controller's root hub, its one child. A host
    /// controller that just started publishes it a moment later, so this
    /// waits up to five seconds for it. 0 when none appears.</summary>
    private static uint WaitForRootHub(uint controller)
    {
        var sw = Stopwatch.StartNew();
        int budget = TimeoutScale.Apply(5_000);
        while (true)
        {
            if (CM_Get_Child(out uint hub, controller, 0) == CR_SUCCESS) return hub;
            if (sw.ElapsedMilliseconds >= budget) return 0;
            Thread.Sleep(100);
        }
    }

    /// <summary>True once the controller's root hub, the same devnode or a
    /// new one, is back within <paramref name="budgetMs"/>: with GKMD's
    /// filter in its stack when <paramref name="withFilter"/>, started
    /// otherwise. Checked at least once.</summary>
    private static bool HubBack(uint controller, bool withFilter, int budgetMs)
    {
        var sw = Stopwatch.StartNew();
        while (true)
        {
            if (CM_Get_Child(out uint hub, controller, 0) == CR_SUCCESS
                && (withFilter
                    ? Array.Exists(GetStackProperty(hub), IsOwnFilterDriver)
                    : IsStarted(hub)))
                return true;
            if (sw.ElapsedMilliseconds >= budgetMs) return false;
            Thread.Sleep(100);
        }
    }

    /// <summary>The devnode's instance id, or "?".</summary>
    private static string DeviceIdOf(uint devInst)
    {
        var buf = new char[512];
        return CM_Get_Device_IDW(devInst, buf, buf.Length, 0) == CR_SUCCESS
            ? new string(buf).TrimEnd('\0')
            : "?";
    }

    /// <summary>The drivers of the devnode's stack, top first
    /// (DEVPKEY_Device_Stack), empty when the devnode is not started.</summary>
    internal static string[] GetStackProperty(uint devInst)
    {
        var key = DEVPKEY_Device_Stack;
        uint size = 0;
        CM_Get_DevNode_PropertyW(devInst, ref key, out _, null, ref size, 0);
        if (size == 0) return Array.Empty<string>();
        var buf = new byte[size];
        if (CM_Get_DevNode_PropertyW(devInst, ref key, out _, buf, ref size, 0) != CR_SUCCESS)
            return Array.Empty<string>();
        return Encoding.Unicode.GetString(buf, 0, (int)size).Split('\0', StringSplitOptions.RemoveEmptyEntries);
    }

    private static string Sha256Of(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(fs)).ToLowerInvariant();
    }

    private static bool IsElevated()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    // ── Win32 ────────────────────────────────────────────────────────────

    // devpkey.h: DEVPKEY_Device_Stack {540b947e-8b40-45bc-a8a2-6a0b894cbda2}, 14.
    private static readonly DEVPROPKEY DEVPKEY_Device_Stack =
        new() { fmtid = new Guid("540b947e-8b40-45bc-a8a2-6a0b894cbda2"), pid = 14 };

    private const uint CM_DRP_UPPERFILTERS = 0x00000012; // cfgmgr32.h
    private const uint CM_REMOVE_UI_OK = 0x00000000;     // cfgmgr32.h

    private const uint SC_MANAGER_CONNECT = 0x0001;        // winsvc.h
    private const uint SC_MANAGER_CREATE_SERVICE = 0x0002; // winsvc.h
    private const uint SERVICE_QUERY_CONFIG = 0x0001;      // winsvc.h
    private const uint SERVICE_CHANGE_CONFIG = 0x0002;     // winsvc.h
    private const uint SERVICE_KERNEL_DRIVER = 0x00000001; // winnt.h
    private const uint SERVICE_DEMAND_START = 0x00000003;  // winnt.h
    private const uint SERVICE_ERROR_NORMAL = 0x00000001;  // winnt.h
    private const int ERROR_SERVICE_EXISTS = 1073;         // winerror.h
    private const int ERROR_SERVICE_MARKED_FOR_DELETE = 1072; // winerror.h
    private const uint DN_STARTED = 0x00000008;            // cfgmgr32.h

    // shared/cfg.h, the problem codes FilterFailure and Down read.
    private const uint CM_PROB_FAILED_START = 0x0000000A;
    private const uint CM_PROB_REGISTRY = 0x00000013;
    private const uint CM_PROB_DISABLED = 0x00000016;
    private const uint CM_PROB_FAILED_ADD = 0x0000001F;
    private const uint CM_PROB_DISABLED_SERVICE = 0x00000020;
    private const uint CM_PROB_FAILED_DRIVER_ENTRY = 0x00000025;
    private const uint CM_PROB_DRIVER_FAILED_LOAD = 0x00000027;
    private const uint CM_PROB_DRIVER_SERVICE_KEY_INVALID = 0x00000028;
    private const uint CM_PROB_FAILED_POST_START = 0x0000002B;
    private const uint CM_PROB_DRIVER_BLOCKED = 0x00000030;
    private const uint CM_PROB_UNSIGNED_DRIVER = 0x00000034;

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Set_DevNode_Registry_PropertyW(uint dnDevInst, uint ulProperty,
        byte[]? Buffer, uint ulLength, uint ulFlags);

    [DllImport("cfgmgr32.dll")]
    private static extern int CM_Get_DevNode_Status(out uint pulStatus, out uint pulProblemNumber,
        uint dnDevInst, uint ulFlags);

    [DllImport("cfgmgr32.dll")]
    private static extern int CM_Get_Child(out uint child, uint parent, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_Device_IDW(uint dnDevInst, [Out] char[] buffer, int bufferLen, uint flags);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManagerW(string? machineName, string? databaseName, uint desiredAccess);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateServiceW(IntPtr scm, string serviceName, string? displayName,
        uint desiredAccess, uint serviceType, uint startType, uint errorControl, string binaryPathName,
        string? loadOrderGroup, IntPtr tagId, string? dependencies, string? serviceStartName, string? password);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenServiceW(IntPtr scm, string serviceName, uint desiredAccess);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ChangeServiceConfigW(IntPtr service, uint serviceType, uint startType,
        uint errorControl, string? binaryPathName, string? loadOrderGroup, IntPtr tagId, string? dependencies,
        string? serviceStartName, string? password, string? displayName);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(IntPtr service);
}

#endif
