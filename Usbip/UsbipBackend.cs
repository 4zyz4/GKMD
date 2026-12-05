using System;
using System.Threading;

namespace GKMD.Internal.Usbip;

/// <summary>Orchestrates one usbip-backend controller's lifecycle
/// (issue #39): prepare the platform's USB/IP transport (install the bundled
/// usbip-win2 on Windows, load the in-kernel <c>vhci_hcd</c> on Linux), start
/// the in-process server, register the emulated device, sweep any stale state
/// a crashed prior process left in the vhci driver, then attach and hand back
/// a handle whose disposal detaches and tears everything down in order.
///
/// <para>Composite personas just work. On Windows the usbip-win2 transport is
/// embedded in this assembly and deployed on request; on Linux mainline's
/// <c>vhci_hcd</c> is loaded with one <c>modprobe</c>. Either way there is no
/// separate package and no second download. See
/// <see cref="UsbipDriverInstaller"/>.</para></summary>
internal static class UsbipBackend
{
    /// <summary>True when the transport is already installed and a
    /// composite create needs no install step. Creating a composite
    /// controller does NOT require this to be true: it installs on
    /// demand. Consumers use this only to decide whether to warn about
    /// the one-time install.</summary>
    public static bool IsAvailable => VhciClient.IsAvailable();

    private static int s_staleSweepDone;

    public static UsbipBackendHandle CreateDevice(ControllerProfile profile, int index,
                                                  Action<string>? progress = null)
    {
        // Deploy on demand. Idempotent, and a no-op on every machine that
        // already has it.
        UsbipDriverInstaller.EnsureInstalled(progress);
#if GKMD_WINDOWS
        // A create past the host controller's USB 2.0 ports is refused by
        // name before anything else machine-wide happens. Another program
        // can take the last port between this count and the attach, so the
        // attach asks again when it fails.
        ThrowIfPortsFull();

        // Best effort, and only in an elevated process: the root-hub filter
        // is what lets usbaudio read the virtual hub's bus time, so a
        // shared-mode render does not take the speaker stream in 20 ms
        // pairs. A non-elevated create leaves the transport as it is.
        UsbipDriverInstaller.EnsureHubFilter(progress);
#endif

        var server = UsbipServer.GetOrStart();
        SweepStaleOnce(server);

        var device = new UsbipEmulatedDevice(profile, index);
        server.Register(device);
        try
        {
            // Low-latency (WSK event callbacks) is the default receive mode;
            // pass UsbipReceiveMode.ZeroCopy to fall back to the pre-0.9.8.0
            // MDL path if a persona's isochronous audio misbehaves.
            int vhciPort;
#if GKMD_WINDOWS
            try
            {
                vhciPort = VhciClient.Attach("127.0.0.1", server.Port, device.BusId,
                                             UsbipReceiveMode.LowLatency);
            }
            catch (System.ComponentModel.Win32Exception) when (PortsFull(out _, out _))
            {
                // Another program took the last port between the count and
                // the attach.
                ThrowIfPortsFull();
                throw;
            }
#else
            vhciPort = VhciClient.Attach("127.0.0.1", server.Port, device.BusId,
                                         UsbipReceiveMode.LowLatency);
#endif
            return new UsbipBackendHandle(server, device, vhciPort);
        }
        catch
        {
            // The device was exported from Register on, so a re-attach
            // attempt the host controller still runs for this location can
            // have imported it ahead of this attach, which then failed
            // ST_DEV_BUSY. Remove that import with the device, the way the
            // handle's Dispose does, or it stays plugged in on a device
            // that no longer answers.
            try { VhciClient.DetachLocation("127.0.0.1", server.Port, device.BusId); } catch { }
            VhciClient.StopAttachAttempts("127.0.0.1", server.Port, device.BusId);
            server.Unregister(device);
            device.Dispose();
            throw;
        }
    }

    /// <summary>Once per process: plug out imports whose server is gone and
    /// cancel their re-attach attempts. The vhci driver starts re-attach
    /// attempts whenever a connection drops without a plugout (usbip-win2
    /// device.cpp detach path), and those would spin against dead ports
    /// forever. An import on this process's own port that none of its
    /// controllers made was left by the program that had the port before.
    /// Another running program's imports, on a port its server still
    /// listens on, are never touched.</summary>
    private static void SweepStaleOnce(UsbipServer server)
    {
        if (Interlocked.Exchange(ref s_staleSweepDone, 1) != 0) return;
        SweepStale(server);
    }

    /// <summary>The sweep <see cref="SweepStaleOnce"/> runs. Creates on
    /// other threads pass the once-flag at once, so one can register and
    /// attach while this runs. Registrations wait for the whole sweep
    /// (<see cref="UsbipServer.HoldingRegistrations"/>), so a new device
    /// that takes a gone device's bus id is never attached at a location
    /// the sweep then detaches.</summary>
    internal static void SweepStale(UsbipServer server)
    {
        try
        {
            server.HoldingRegistrations(() =>
            {
                var rows = VhciClient.GetImportedDevices();
                var own = new System.Collections.Generic.HashSet<string>();
                foreach (var device in server.SnapshotDevices()) own.Add(device.BusId);
                // Every port whose answer decides a detach or a cancel is
                // asked together, by a connect: the listener table can miss
                // a live loopback listener of another process, and a sweep
                // that trusted it plugged out a live program's devices.
                var view = new SweepView();
                var ask = new System.Collections.Generic.HashSet<int>();
                foreach (var row in rows)
                    if (row.Host == "127.0.0.1" && TryServicePort(row.Service, out int port)
                        && port != server.Port && IsOurPort(port))
                        ask.Add(port);
                for (int port = UsbipServer.BasePort; port < UsbipServer.BasePort + UsbipServer.PortRange; port++)
                    if (port != server.Port) ask.Add(port);
                view.Probe(ask);
                foreach (var row in rows)
                {
                    if (row.Host != "127.0.0.1" || !TryServicePort(row.Service, out int port)) continue;
                    bool ownPort = port == server.Port;
                    if (!ownPort && !IsOurPort(port)) continue;
                    if (ownPort)
                    {
                        // This process's own server exports these; anything
                        // else on its port was left by the program that held
                        // the port before.
                        if (!own.Contains(row.BusId))
                            VhciClient.DetachLocation(row.Host, port, row.BusId);
                    }
                    else if (!view.IsListening(port))
                    {
                        // Nothing listens on the port: its server is gone.
                        VhciClient.DetachLocation(row.Host, port, row.BusId);
                    }
                }
                CancelAttemptsForDeadPorts(server.Port, own, view);
            });
        }
        catch { /* best-effort recovery */ }
    }

    /// <summary>Cancel re-attach attempts for servers that are gone. A port
    /// with a live listener may be another GKMD program's server, and
    /// canceling its attempts would cancel that program's own controller
    /// coming back. On this process's own port, only the bus ids it does
    /// not export are canceled, which covers attempts a crashed prior GKMD
    /// process left there. The whole list goes in one request per
    /// handle.</summary>
    private static void CancelAttemptsForDeadPorts(int ownPort,
        System.Collections.Generic.HashSet<string> own, SweepView view)
    {
        var locations = new System.Collections.Generic.List<(int Port, string BusId)>();
        for (int port = UsbipServer.BasePort; port < UsbipServer.BasePort + UsbipServer.PortRange; port++)
        {
            if (port == ownPort || view.IsListening(port)) continue;
            for (int devnum = 1; devnum <= 8; devnum++)
                locations.Add((port, $"1-{devnum}"));
        }
        for (int devnum = 1; devnum <= 8; devnum++)
        {
            string busId = $"1-{devnum}";
            if (!own.Contains(busId)) locations.Add((ownPort, busId));
        }
        VhciClient.StopAttachAttempts("127.0.0.1", locations);
    }

    /// <summary>One sweep's view of the SDK's ports: whether each has a
    /// listener, asked once per port however many locations the sweep
    /// checks there.</summary>
    internal sealed class SweepView
    {
        private readonly System.Collections.Generic.Dictionary<int, bool> _answered = new();

        /// <summary>Whether a server listens on the loopback port: a connect
        /// to it succeeds. The TCP listener table is not read: on one test
        /// machine it listed no live loopback listener of another process
        /// while netstat showed the port listening, and a sweep that trusted
        /// it plugged out a live program's devices as a dead server's.
        /// Asked once per port per view.</summary>
        public bool IsListening(int port)
        {
            if (!_answered.TryGetValue(port, out bool live))
            {
                Probe(new[] { port });
                live = _answered[port];
            }
            return live;
        }

        /// <summary>Ask every port in <paramref name="ports"/> this view has
        /// not asked yet, all at once. A connect to a closed port fails as
        /// soon as its reset comes back (<see cref="NewProbeSocket"/>), so a
        /// probe of a range of closed ports takes a few milliseconds. The
        /// whole probe is held to the deadline.</summary>
        public void Probe(System.Collections.Generic.IEnumerable<int> ports)
        {
            var pending = new System.Collections.Generic.List<(int Port, System.Net.Sockets.Socket Socket, System.Threading.Tasks.Task Connect)>();
            try
            {
                foreach (int port in ports)
                {
                    if (port <= 0 || _answered.ContainsKey(port) || pending.Exists(p => p.Port == port)) continue;
                    var socket = NewProbeSocket();
                    System.Threading.Tasks.Task connect;
                    try { connect = socket.ConnectAsync(System.Net.IPAddress.Loopback, port); }
                    catch (Exception e) { connect = System.Threading.Tasks.Task.FromException(e); }
                    pending.Add((port, socket, connect));
                }
                if (pending.Count == 0) return;
                try { System.Threading.Tasks.Task.WaitAll(pending.ConvertAll(p => p.Connect).ToArray(), ExportsDeadlineMs); }
                catch (AggregateException) { /* a refused port: its task says so below */ }
                foreach (var (port, socket, connect) in pending)
                    _answered[port] = connect.IsCompletedSuccessfully && socket.Connected;
            }
            finally
            {
                foreach (var (port, socket, _) in pending)
                {
                    _answered.TryAdd(port, false);
                    socket.Dispose();
                }
            }
        }
    }

    // The whole probe, from connect to the last answer.
    private const int ExportsDeadlineMs = 1000;

    // SIO_TCP_INITIAL_RTO (mstcpip.h, _WSAIOW(IOC_VENDOR, 17)) with its
    // TCP_INITIAL_RTO_PARAMETERS: Rtt TCP_INITIAL_RTO_UNSPECIFIED_RTT
    // (0xFFFF, the stack's own), MaxSynRetransmissions
    // TCP_INITIAL_RTO_NO_SYN_RETRANSMISSIONS (0xFE).
    private const int SioTcpInitialRto = unchecked((int)0x98000011);
    private static readonly byte[] s_noSynRetransmissions = { 0xFF, 0xFF, 0xFE, 0x00 };

    /// <summary>A TCP socket for a liveness connect. Windows sends the SYN
    /// to a closed port again after the reset, for about 2 s, before it
    /// fails the connect. With SYN retransmissions turned off the same
    /// connect fails in under a millisecond, and a connect to a server that
    /// accepts still succeeds. A server whose accept backlog is full resets
    /// the SYN as well, and reads as gone. The server accepts each
    /// connection as it comes.</summary>
    private static System.Net.Sockets.Socket NewProbeSocket()
    {
        var socket = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork,
            System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp);
        try { socket.IOControl(SioTcpInitialRto, s_noSynRetransmissions, null); }
        catch (Exception) { /* the plain connect, held to the deadline */ }
        return socket;
    }

    /// <summary>Detach every usbip device this SDK owns, including the
    /// calling session's own (issue #44).
    ///
    /// <para>A composite persona is a USB device behind the emulated host
    /// controller, and by design it carries no GKMD token anywhere
    /// on its own devnode (#42). The device sweep in
    /// <c>DeviceOrchestrator.RemoveAllVirtualControllers</c> walks the ROOT
    /// and SWD enumerators looking for exactly that token, so it can never
    /// see a composite: an SDK consumer that created one and exited left
    /// the device enumerated behind it.</para>
    ///
    /// <para>Distinct from <see cref="SweepStaleOnce"/>, which runs once per
    /// process at create time and deliberately SKIPS the current session's
    /// port so it cannot unplug the device it is about to use. Eviction
    /// wants the opposite, so this takes no such exclusion and is not
    /// gated to a single call. Best-effort: a machine without the transport
    /// installed has nothing to detach and must not throw.</para></summary>
    public static void DetachAllOwned()
    {
        try
        {
            // Stop this process's emulated devices FIRST. Their input pump
            // threads map the shared input section directly and read it in a
            // loop rather than draining a stop event. The sweep destroys
            // those sections moments later, so leaving a pump running here is
            // not a leak, it is an access violation on a background thread
            // that kills the whole process. Disposing joins the pumps before
            // anything is unmapped.
            var server = UsbipServer.Current;
            if (server != null)
            {
                foreach (var device in server.SnapshotDevices())
                {
                    try { server.Unregister(device); device.Dispose(); } catch { }
                }
            }

            if (!VhciClient.IsAvailable()) return;
            int ownPort = UsbipServer.Current?.Port ?? 0;
            foreach (var row in VhciClient.GetImportedDevices())
            {
                if (row.Host != "127.0.0.1" || !TryServicePort(row.Service, out int port)) continue;
                if (port != ownPort && !IsOurPort(port)) continue;
                // By location: the vhci port the import sits on may have
                // changed since the attach, and by now it may hold another
                // program's device.
                VhciClient.DetachLocation(row.Host, port, row.BusId);
            }
            var ports = new System.Collections.Generic.List<int>();
            for (int port = UsbipServer.BasePort; port < UsbipServer.BasePort + UsbipServer.PortRange; port++)
                ports.Add(port);
            if (ownPort > 0 && !ports.Contains(ownPort)) ports.Add(ownPort);
            var locations = new System.Collections.Generic.List<(int Port, string BusId)>();
            foreach (int port in ports)
                for (int devnum = 1; devnum <= 8; devnum++)
                    locations.Add((port, $"1-{devnum}"));
            VhciClient.StopAttachAttempts("127.0.0.1", locations);
        }
        catch { /* best-effort: eviction must never throw out of a sweep */ }
    }

    private static bool TryServicePort(string service, out int port) => int.TryParse(service, out port);

    /// <summary>A port of GKMD's range (<see cref="UsbipServer"/>).</summary>
    internal static bool IsOurPort(int port) =>
        port >= UsbipServer.BasePort && port < UsbipServer.BasePort + UsbipServer.PortRange;

#if GKMD_WINDOWS
    /// <summary>The USB 2.0 ports the host controller runs with: the count
    /// its root hub reports (<see cref="VhciClient.Usb20PortsFromRootHub"/>),
    /// which is the one the driver loaded. When the hub does not answer,
    /// the driver's own rule over its parameters
    /// (<see cref="Usb20PortsFromParameters"/>). Every device the SDK
    /// attaches is full or high speed and takes one of them.</summary>
    internal static int Usb20Ports() => VhciClient.Usb20PortsFromRootHub() ?? Usb20PortsFromParameters();

    /// <summary>usbip-win2 0.9.8.1's count of USB 2.0 ports from its
    /// <c>NumberOfUsb20Ports</c> and <c>NumberOfUsb30Ports</c> parameters
    /// (drivers/ude/vhci.cpp, query_usb_ports_cnt and set_usb_ports_cnt):
    /// each 30 when not set and held to 1 to 254, USB 3 first, and the
    /// USB 2.0 count then cut to the 255 ports the two may take together.
    /// The values read now, which a change since the driver loaded makes
    /// differ from the driver's own.</summary>
#pragma warning disable CA1416 // the registry is read only in the Windows build
    internal static int Usb20PortsFromParameters()
    {
        int usb2 = 30, usb3 = 30;
        try
        {
            using var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\usbip2_ude\Parameters");
            if (k?.GetValue("NumberOfUsb20Ports") is int n2) usb2 = n2;
            if (k?.GetValue("NumberOfUsb30Ports") is int n3) usb3 = n3;
        }
        catch { }
        return Usb20PortsRule(usb2, usb3);
    }
#pragma warning restore CA1416

    /// <summary>set_usb_ports_cnt over the two parameter values.</summary>
    internal static int Usb20PortsRule(int usb2, int usb3)
    {
        usb3 = Math.Clamp(usb3, 1, 254);
        return Math.Min(Math.Clamp(usb2, 1, 254), 255 - usb3);
    }

    /// <summary>The imports on USB 2.0 ports among <paramref name="speeds"/>,
    /// the speed of every import the host controller lists, every
    /// program's. A SuperSpeed import sits on a USB 3 port (vhci.cpp
    /// get_port_range).</summary>
    internal static int Usb20PortsUsed(System.Collections.Generic.IEnumerable<int> speeds)
    {
        int used = 0;
        foreach (int speed in speeds)
            if (speed < VhciClient.UsbSpeedSuper) used++;
        return used;
    }

    /// <summary>True when every USB 2.0 port of the host controller holds
    /// an import, every program's counted.</summary>
    private static bool PortsFull(out int ports, out int used)
    {
        ports = Usb20Ports();
        used = 0;
        try { used = Usb20PortsUsed(VhciClient.GetImportedSpeeds()); } catch { return false; }
        return used >= ports;
    }

    /// <summary>The named refusal of a create past the host controller's
    /// USB 2.0 ports. Nothing is asked of a machine whose host controller
    /// is not installed: it has no import.</summary>
    internal static void ThrowIfPortsFull()
    {
        if (!VhciClient.IsAvailable()) return;
        if (!PortsFull(out int ports, out int used)) return;
        throw new InvalidOperationException(
            $"Every one of the USB/IP host controller's {ports} USB 2.0 ports holds a device " +
            $"({used} attached, this program's and others'). Dispose a controller first.");
    }
#endif
}

/// <summary>The live backing of one usbip-backend controller. Disposal
/// order: PLUGOUT first, which makes the driver close the socket before
/// unplugging the UDE device (usbip-win2 device.cpp detach runs
/// close_socket ahead of plugout_and_delete), so the reader thread sees
/// EOF and runs the detach path; then unregister; then tear the device
/// down, which joins its pump threads before the shared sections go
/// away.</summary>
internal sealed class UsbipBackendHandle : IDisposable
{
    private readonly UsbipServer _server;
    public UsbipEmulatedDevice Device { get; }
    public int VhciPort { get; }
    private int _disposed;

    internal UsbipBackendHandle(UsbipServer server, UsbipEmulatedDevice device, int vhciPort)
    {
        _server = server;
        Device = device;
        VhciPort = vhciPort;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        // By location: after a dropped connection the driver plugs the
        // device in again on a new port, and the port it had may hold
        // another program's device.
        try { VhciClient.DetachLocation("127.0.0.1", _server.Port, Device.BusId); } catch { }

        // PLUGOUT is synchronous but Windows' removal of the emulated
        // device's child functions (audio, HID) is not. Wait for the
        // location to actually leave the imported list before letting it be
        // reused; otherwise a fast mode switch re-attaches onto a port whose
        // old audio devnode is still alive and Windows keeps the audio
        // function on the new (audio-less) persona.
        if (!VhciClient.WaitForLocationDetached("127.0.0.1", _server.Port, Device.BusId, TimeoutScale.Apply(3_000)))
        {
            // One retry: the first plugout may have raced a pending PnP
            // operation. Best-effort, bounded, never throws.
            try { VhciClient.DetachLocation("127.0.0.1", _server.Port, Device.BusId); } catch { }
            VhciClient.WaitForLocationDetached("127.0.0.1", _server.Port, Device.BusId, TimeoutScale.Apply(2_000));
        }

        // An import that dropped while the controller lived left an attempt
        // for this location, and nothing names it once the device's entry
        // goes.
        VhciClient.StopAttachAttempts("127.0.0.1", _server.Port, Device.BusId);
        _server.Unregister(Device);
        Device.Dispose();
    }
}
