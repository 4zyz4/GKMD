# GKMD

**English** | [简体中文](README.zh-CN.md)

GKMD is the **USB/IP-only edition of [HIDMaestro](https://github.com/hifihedgehog/HIDMaestro)** — and it also runs on Linux. It keeps a single transport backend (USB/IP) and ships as a NativeAOT shared library that emulates USB devices in user mode through a virtual host controller (vHCI): [usbip-win2](https://github.com/vadimgrn/usbip-win2) on Windows, and mainline Linux's in-kernel `vhci_hcd` on Linux. Either way it presents a real hardware identity to the kernel-facing HID / XInput / DirectInput / SDL / Gamepad APIs.

## Platforms

| Platform | Host controller | Preparation |
| --- | --- | --- |
| Windows 10 / 11 (x64, ARM64) | usbip-win2 0.9.8.1 vHCI | `net10.0-windows` NativeAOT build; usbip-win2's signed host controller package (`usbip2_ude` inf/sys/cat) is embedded in the native library and installed on request (probe-only policy) |
| Linux (mainline, 4.x+) | in-kernel `vhci_hcd` | `net10.0` NativeAOT build; `sudo modprobe vhci_hcd` (or `GKContext.InstallUsbipBackend`), plus root for attach |

Linux needs no driver of GKMD's own and no downloaded installer: mainline ships both halves of USB/IP, and `vhci_hcd` is the virtual host controller that enumerates an imported device as a real one. GKMD performs the USB/IP import handshake itself and hands the connected socket to the kernel through `/sys/devices/platform/vhci_hcd.0/attach` (`port sockfd devid speed`), so it does not shell out to the `usbip` tool. A user who attaches by hand with `usbip --tcp-port <server port> attach -r 127.0.0.1 -b 1-N` also works: the server admits an import from any root process on its loopback port.

Behaviour differences from the Windows build:

- **Admission is by uid, not by System PID.** A Linux import is user-space initiated (there is no kernel client), and handing a socket to `vhci_hcd` requires root. The server reads the peer's uid from `/proc/net/tcp` and admits root or this process itself.
- **Detach is asynchronous.** The kernel's hub thread runs the disconnect, so `UsbipBackendHandle.Dispose` polls the port until it reports `VDEV_ST_NULL` (4) instead of expecting a synchronous ioctl.
- **There are no re-attach attempts to cancel.** When a connection drops, `vhci_hcd` disconnects the device and frees the port; `StopAttachAttempts` is a no-op.
- **`UsbipReceiveMode` is ignored.** The kernel owns both ends of the transfer.
- **`GKOemNameOverride` is a no-op.** Linux has no joy.cpl / DirectInput OEM-name registry to write.

## Attribution

GKMD **is modified from [hifihedgehog/HIDMaestro](https://github.com/hifihedgehog/HIDMaestro) 1.5.1** (tag `v1.5.1`, MIT License). It was extracted from HIDMaestro's `sdk/HIDMaestro.Core` and extensively trimmed, rewritten, and extended toward a "pure USB/IP backend + fixed built-in profiles" design.

- Upstream project: https://github.com/hifihedgehog/HIDMaestro
- Origin version: `v1.5.1`
- **Latest upstream compared: `v2.4.2`** (2026-11-30), the baseline for the API and behavior comparison. It moved device behavior into JSON profiles with compiled programs in 2.0, and ships identity keys, automatic transport installation, uninstall, VR and ARM64 payloads; 2.1.0 reworks frame delivery (each frame once, in order, under load), makes the Xbox 360 family survive a system sleep, raises the driver-host and device-clock priorities, returns profile objects as snapshots, and cuts the work done per frame in the SDK, the driver and the USB/IP transport. 2.2.0–2.4.2 extend the USB/IP backend (since 2.3.0 every profile runs on it on Windows on ARM64, and x64 can choose it per profile) and add XUSB / GIP device functions, the PID block and a USB record ledger, usbip-win2's root-hub filter, feature answers past 64 bytes and a 1024-byte wide-frame lane; 2.4.2 decodes the DualSense's Bluetooth output in both `0x31` framings and in the `0x32`–`0x39` carrier reports (adding `CrcChecked`), and gives UMDF2 Bluetooth controllers the device paths a real Bluetooth device has. The public API changed in 2.0, so 1.x programs must migrate to 2.0.
- Upstream license: MIT License (see `LICENSE`; GKMD retains the original copyright notice)
- Namespaces: `HIDMaestro` / `HIDMaestro.Internal` / `HIDMaestro.Internal.Usbip`
  → `GKMD` / `GKMD.Internal` / `GKMD.Internal.Usbip`
- Type / file prefix: `HM` (short for HIDMaestro) → `GK`, e.g. `HMContext` → `GKContext`,
  `HMController` → `GKController`, `HMContext.cs` → `GKContext.cs`, `HMLayout.cs` → `GKLayout.cs`
- Runtime identifiers: `Global\HIDMaestro*`, `HIDMAESTRO_TIMEOUT_SCALE`, `HKLM\SOFTWARE\HIDMaestro*`
  → `Global\GKMD*`, `GKMD_TIMEOUT_SCALE`, `HKLM\SOFTWARE\GKMD*`

> Note: GKMD is the standalone product of a driver branch that evolved over the long term within the GKME project. It is **not** a line-by-line simplified single-file copy of HIDMaestro 1.5.1. The architecture tables and the sync list both take **the latest upstream, v2.4.2** (2026-11-30), as the comparison baseline; GKMD's branch point is still 2.1.0, but the upstream behavior in the tables is updated to 2.4.2. Because GKMD stays on the 1.5.1-derived API, it lacks the upstream work from 1.6.0 through 2.4.2 that builds on the 2.0 data model, the UMDF2 driver or new profiles; its USB/IP runtime fixes have been synced where they apply, and section 7 lists what has not.

## Differences from HIDMaestro 2.4.2

### 1. Transport / driver architecture

| Dimension | HIDMaestro 2.4.2 | GKMD |
| --- | --- | --- |
| Controller creation path | `HMBackend.Auto` picks a backend per profile and machine: a profile marked `usbip` goes to USB/IP, and every other profile defaults to UMDF2 on x64 and to USB/IP on Windows on ARM64; a context or a single create can force `Umdf2` / `Usbip`. `HIDMAESTRO_BACKEND` changes only what Auto resolves to | **No branching; everything goes through USB/IP** (`CreateController` / `CreateControllerAt` both call `CreateUsbipController`) |
| Driver model | Two backends: the UMDF2 user-mode driver `HIDMaestro.dll` + XUSB companion / `xinputhid` (the x64 default), and usbip-win2's virtual host controller (the ARM64 default, optional on x64). No kernel-mode driver. The 2.1.0 driver gives up power policy before the device is created, so the ten Xbox 360 profiles survive a system sleep; since 2.4.0 the USB/IP backend runs a filter on its own root hub | Pure USB/IP: usbip-win2 virtual host controller + vHCI on Windows, mainline's in-kernel `vhci_hcd` on Linux; **no UMDF2 driver, no INF, no PnP device node** |
| Device node | The UMDF2 path registers a root-enumerated / SWD PnP devnode and writes friendly name / ControllerIndex; since 2.4.2 a Bluetooth controller uses the segment a real Bluetooth device has (classic `{00001124-...}` / LE `{00001812-...}`, with `&IG_00` on an XInput device), so its HID child's path matches a real device; the USB/IP path is a vhci USB device whose HID path is `HID\VID_...` | No PnP devnode; device strings come directly from USB descriptors |
| Transport installation | Since 2.0.1 the SDK embeds the unmodified `usbip2_ude.inf` / `.sys` / `.cat` for x64 and ARM64 and registers the host controller devnode itself (`InstallHostController`); since 2.4.0 it runs `usbip2_filter.sys` as `HIDMaestroUsbipFilter` on its own host controller root hub only (restarting the hub once, only while empty), and records what it installed; it never runs usbip-win2's installer and never installs the vendor extension INF | `UsbipDriverInstaller` embeds the same signed `usbip2_ude` inf/sys/cat and `usbip2_filter.sys` for the build's architecture under `Resources/usbip/`, registers `ROOT\USBIP_WIN2\UDE` with SetupDi and installs the package through `UpdateDriverForPlugAndPlayDevices`. It never runs usbip-win2's installer; it runs the filter as `GKMDUsbipFilter` on its own root hub only, so no other USB hub is touched. It records what it installed in `HKLM\SOFTWARE\GKMD\Usbip`, so `UninstallUsbipBackend` can remove only GKMD's own controller, package and filter |
| usbip-win2 version | 0.9.8.1, x64 + ARM64 payloads | 0.9.8.1 host controller package, one per build (x64 / ARM64); `VhciClient` speaks the **0.9.8.1 / 0.9.8.0 / 0.9.7.x** request layouts and probes the installed driver for the one it has |
| USB/IP receive mode | Always the IRP receive path (`wsk_events` left false); no selectable mode | Adds `UsbipReceiveMode.LowLatency` (default) / `ZeroCopy` on 0.9.8.x; 0.9.7.x always uses the MDL path |
| Installation policy | Silently installs the bundled transport on first use; since 2.3.0 `InstallDriver()` / `IsDriverInstalled` follow the machine's backend (installing USB/IP on ARM64), and `HMContext.InstallUsbipBackend` installs it explicitly | **Probe only**; throws `UsbipInstallRequiredException` / `UsbipRebootRequiredException` when missing/outdated, leaving installation to the host app |
| Audio engine | Composite personas carry USB Audio over USB/IP; the SDK installs the transport for them; since 2.3.0 a USB/IP controller with no audio endpoint has a null `UsbAudio`; since 2.4.0 the filter keeps shared-mode playback at 10 ms periods | `UsbAudioEngine?`, created only when the profile declares a USB Audio streaming interface |
| Controller index / identity release | Lease + reservation system, identity keys, multi-program coexistence (a keyless 1.12.0 program lands at transport index 64+); since 2.3.0 a USB/IP serial comes from the identity key, and UMDF2's is `HM-CTL-NNNN` | Tears down the USB/IP device first, then releases the index (avoids port reuse races during fast switching) |
| Uninstall | `HMUninstall` / `HIDMaestroUninstall.exe` removes controllers, driver packages, certificate, registry keys and files; it can also remove usbip-win2 and its root-hub filter (since 2.4.0 by removing the hub entry, service and image without restarting a hub), and deletes a device's records only after the device has left the tree | `UninstallUsbipBackend(force)` detaches GKMD's imports, removes GKMD's filter, registered devnode and the package it added, then deletes staging and the install record. A controller or package another program installed is left alone; a removal Windows only finishes at the next boot reports a reboot. No separate uninstaller executable |
| Architecture | One AnyCPU DLL carrying driver and transport payloads for x64 and ARM64 | Four NativeAOT builds: Windows x64 / ARM64 (each embedding only its own usbip-win2 host controller package) and Linux x64 / ARM64 (no driver payload) |
| Diagnostic log | `DeviceOrchestrator.LogDiag` | Replaced with `Debug.WriteLine` |

### 2. Profiles and device behavior

| Dimension | HIDMaestro 2.4.2 | GKMD |
| --- | --- | --- |
| Profile source | 356 JSON files under `profiles/`; the 2.4.2 catalog exposes 344 built-in profiles (103 keyboards and mice), linked from `profiles/**/*.json`; custom and extracted profiles load at runtime; strict source-generated JSON | 13 personas constructed in code by `StaticProfileRegistry.cs`; **no JSON catalog, no profile extraction** |
| Profile validation | Strict schema; a refused file is reported in `HMContext.ProfileLoadIssues` with its JSON path; code-built profiles throw `HMProfileException` with `ProfileId` / `JsonPath` | C# compile-time construction; no schema or JSON-path diagnostics |
| Device behavior | Devices are data: report fields, feature answers, protocols and report programs are profile keys, with `deviceModelFrom` supplying defaults; since 2.4.1 keys such as `hidPid` / `hidVersionNumber` / `hidProductString` describe the HID identity and names, and since 2.4.2 `extendedOutputReport.framings` / `packets` describe a Bluetooth output's other framings and carrier reports; catalog programs compile to code, other profiles run the same programs on an interpreter | Fixed C# builders (`HidDescriptorBuilder`, `HidReportBuilder`, `VendorBlobCodec`) and hand-written responders |
| Multi-controller devices | `HMPort` / `HMPortSet` for adapters, multitaps and receivers that carry several controllers in one report | None |
| Device identity | `identityKey` + leases keep parent / child / interface path / DirectInput GUID / SDL path / container id / serial across dispose, restart, reboot and driver upgrade; since 2.3.0 a USB/IP serial also comes from the identity key | A serial varies by controller index; profiles without one get a stable synthetic serial |
| Persona coverage | 344 profiles: Xbox 360 family, Xbox One / Series (UMDF2 or USB/IP), DualShock 3 / 4, DualSense (USB and Bluetooth), Switch Pro / Joy-Con / Switch 2 Pro, Valve Steam Controller / Steam Deck, SInput, VR controllers, wheels, keyboards and mice, touchscreens / precision touchpads / pens, Wii U GameCube adapter, PS Move, etc. | 13 personas: Xbox 360, Xbox One, Xbox Series X\|S, DualShock 4 v2, DualSense, Switch Pro, Joy-Con L/R, keyboard, mouse, precision touchpad, touchscreen, pen |
| Xbox One / Series transport | Presented through UMDF2 with the Windows `xinputhid` view; since 2.3.0 a wired Xbox One / Series pad is presented on USB/IP as a GIP device bound by Windows' own Xbox driver stack; since 2.4.1 a wired Xbox One / Series HID device on UMDF2 carries `045E:02FF`, as a real wired pad's does | Implemented as a **GIP vendor-class device** over USB/IP (`045E:02EA` / `045E:0B12`), including the `[MS-GIPUSB]` envelope |
| Switch | Switch Pro / Joy-Con / Switch 2 Pro over Bluetooth and USB descriptors, protocol data in the profile | Switch Pro / Joy-Con over USB with a code-side responder |
| Keyboards / mice | `SubmitKeyboard` / `SubmitMouse` / `SubmitConsumer`, LED state, absolute mice, 103 real-device profiles; since 2.3.0 the USB/IP backend acknowledges every report in order and sends release frames on `Dispose` (a killed process does not guarantee them) | Two simple built-in personas used by GKME |
| VR | `HMVR` / `HMVRController` and an OpenVR driver package | None |
| Sony device answers / reports | Served from profile data (firmware info, pairing info, calibration), with Bluetooth CRC-32; since 2.4.1 the DualShock 3 sends its whole 49-byte native report (D-pad, analog L2/R2, pressure, battery and motion), and since 2.4.2 DualSense Bluetooth output decodes both `0x31` framings and the `0x32`–`0x39` carrier state packets | Code-side DS4 authentication / serial reports and DualSense test-command handler |

### 3. GKMD implementations and enhancements

| Capability | Related files | Description |
| --- | --- | --- |
| GIP over USB/IP | `Usbip/GipProtocol.cs`, `Usbip/GipResponder.cs`, `Usbip/GipLog.cs` | Xbox One (`045E:02EA`) and Xbox Series X\|S (`045E:0B12`) are vendor-class USB devices answering the full GIP handshake (HELLO / announce / identify / status), 14-byte `gip_gamepad_pkt_input`, guide virtual key, and host commands (power / LED / rumble / identify). Xbox One starts from the real 214-byte gamepad metadata and appends the PC security opt-out as a fourth interface (keeping `INavigationController`), producing a 230-byte blob; the previous 182-byte sample metadata made `xboxgip` bugcheck on create. Upstream 2.3.0 also presents GIP over USB/IP, from the profile's `gipFunction` model; this row describes GKMD's own implementation and metadata |
| Selectable USB/IP receive mode (Windows) | `Usbip/VhciClient.cs`, `Usbip/UsbipBackend.cs` | `UsbipReceiveMode.LowLatency` (default, `wsk_events`) / `ZeroCopy` (MDL) on 0.9.8.x |
| USB root-hub filter (Windows) | `Usbip/UsbipDriverInstaller.HubFilter.cs`, `Resources/usbip/` | Runs `usbip2_filter.sys` as `GKMDUsbipFilter` on GKMD's own root hub only. It answers `QueryBusTime` for `usbaudio.sys` (shared-mode speaker streams keep their 10 ms periods) and forwards select-configuration / select-interface / pipe-reset to the host controller. The hub is restarted only while empty, under a cross-process gate shared with `VhciClient.Attach`. Upstream 2.4.0 also has such a filter (`HIDMaestroUsbipFilter`); GKMD's service name, install record and uninstall path are its own |
| Probe-only installation | `Usbip/UsbipInstallRequiredException.cs`, `Usbip/UsbipRebootRequiredException.cs` | The library never installs a driver behind the host's back; the host UI turns "needs install / needs reboot" into a prompt |
| Transport management API | `GKContext.cs`, `GKUsbipBackendStatus.cs`, `Usbip/UsbipDriverInstaller*.cs` | `GetUsbipBackendStatus()` reports presence, IOCTL ABI (`0.9.8.1` / `0.9.8.0` / `0.9.7.x` / `in-kernel`), pinned package, `NeedsUpgrade`, reboot and filter state. `InstallUsbipBackend()` installs or repairs; `UpgradeUsbipBackend()` moves a supported older usbip-win2 to the pinned 0.9.8.1; `UninstallUsbipBackend(force)` removes only what GKMD installed (filter, GKMD's devnode, package it added, staging, record). Older releases stay usable and are still auto-detected; the upgrade is optional and only needed for the pinned driver and filter |
| Windows on Arm | `Usbip/UsbipDriverInstaller.cs`, `Resources/usbip/arm64/` | A separate ARM64 NativeAOT build carries the ARM64 `usbip2_ude` package and `usbip2_filter.sys` and exports the same C ABI. The payload is still chosen by the **OS** architecture, so an x64 host process under emulation installs the ARM64 driver — the only kind ARM64 Windows can load — and a build carrying the wrong payload reports that instead of installing a driver that cannot work. Upstream 2.3.0 also runs every profile on ARM64 through USB/IP; GKMD's difference is its own payload selection and C ABI |
| Linux (in-kernel `vhci_hcd`) | `Usbip/VhciClient.Linux.cs`, `Usbip/TcpConnectionOwner.Linux.cs`, `Usbip/UsbipDriverInstaller.Linux.cs` | The same engine with no extra kernel driver: the `OP_REQ_IMPORT` handshake runs in managed code and the socket is handed to mainline `vhci_hcd` through its sysfs `attach` file. `modprobe vhci_hcd` replaces the installer, `/proc/net/tcp` admission replaces the System-PID rule, and detach waits for the kernel's asynchronous disconnect |
| Code-defined profile registry | `StaticProfileRegistry.cs` | Built-in personas are ordinary C# and carry no JSON or reflection dependency |
| Code-side Sony handlers | `Usbip/SonyTestCommandHandler.cs`, `Usbip/UsbipEmulatedDevice.cs` | DualSense test commands (torch/telemetry, Type2 tracability, BT MAC/patch, battery voltage) and DualShock 4 `0x20` / `0x81` feature reports (`0x03030301` challenge response) |
| High-resolution wheel | `UsbConfigurationSpec.ResolutionMultiplier` | Answers `GET/SET_REPORT(Feature, 0)` and enumerates at high resolution |
| Pure-audio USB device (UAC1) | `GKAudioStreamOptions.cs`, `UsbAudioDescriptorBuilder.cs`, `GKProfileBuilder.cs`, `Usbip/UsbAudioEngine.cs`, `Usbip/UsbipEmulatedDevice.cs` | `AudioOutput()` / `AudioInput()` generate the full UAC1 Audio Control topology, Audio Streaming interfaces, Type I PCM format and isochronous endpoints (no HID descriptor required), with configurable channel count, sample rate, bit depth, channel roles, Feature Unit mute/volume and bus speed/power; non-integral-kHz rates distribute whole frames per packet with a fractional accumulator and endpoint `SAMPLING_FREQ` requests return the configured rate |
| NativeAOT / C ABI | `GKMD.csproj`, `Native/GKMDNative.cs`, `Native/gkmd.h` | `PublishAot=true`; every artifact is a native shared library exporting `gkmd_*`; only the reflection-based layout JSON path is locally suppressed |
| GKME integration | `GKME.csproj` | GKME compiles the GKMD sources into its own AOT image; the released artifact is a native C ABI library |

#### Pure-audio USB devices (UAC1)

`GKProfileBuilder.AudioOutput(...)` and `AudioInput(...)` turn a profile into a pure-audio USB device: they generate the device descriptor, an Audio Control interface (topology, terminals and optional Feature Units) and, per configured direction, an Audio Streaming interface (alt 0 zero bandwidth / alt 1 isochronous endpoint). No HID report descriptor is required, and the builder rejects combining them with `.Descriptor(...)`. `GKAudioStreamOptions` supports `.Channels(1-255)`, `.SampleRate(...)`, `.Bits(8/16/24/32)`, `.Roles(...)`, `.ChannelConfig(...)`, `.Controls(false)`, `.Mute(...)` and `.Volume(minRaw, maxRaw, resolutionRaw, currentRaw)`; `.AudioBusSpeed("high" | "full")` (default `"high"`) and `.AudioPower(mA, selfPowered)` control the endpoint `bInterval` and configuration attributes. Shortcut overloads such as `.AudioOutput(channels, sampleRateHz, bitsPerSample, controls)` are also available. A format that needs more than 1023 bytes per 1 ms isochronous transaction is rejected at `Build()`.

```csharp
var audio = new GKProfileBuilder()
    .Id("my-usb-dac")
    .Name("My USB DAC")
    .Vid(0x1234)
    .Pid(0x5678)
    .ProductString("GK USB Audio")
    .ManufacturerString("GK Labs")
    .SerialNumberString("GK-AUDIO-0001")
    .AudioOutput(o => o.Channels(4).SampleRate(48000).Bits(16)
        .Roles("speakerLeft", "speakerRight", "hapticLeft", "hapticRight")
        .Volume(-25600, 0, 256, 0))
    .AudioInput(o => o.Channels(2).SampleRate(44100).Bits(16).Mute(false))
    .AudioBusSpeed("high")   // or "full"
    .AudioPower(100)         // defaults to 100 mA bus-powered
    .Build();

using var ctx = new GKContext();
using var ctrl = ctx.CreateController(audio);

ctrl.UsbAudio!.Output.FramesReceived += (_, pcm) => { /* interleaved PCM */ };
ctrl.UsbAudio.Microphone.Submit(micPcm);
```

A pure-audio profile has no HID descriptor (`IsDeployable == false`) but carries a `UsbConfiguration`, so `GKContext.CreateController` / `CreateControllerAt` deploy it; `FromProfile(...)` round-trips its audio formats, channel roles and Feature Unit state. `GKController.UsbAudio` is non-null on a pure-audio profile: `Output` exposes channels, sample rate, bit depth and `FramesReceived`, while `Microphone` accepts PCM through `Submit(...)`. For a sample rate that is not a whole number of samples per millisecond (such as 44.1 kHz), IN isochronous packets distribute whole frames with a fractional accumulator (44/45 frames) and report each packet's actual length in the URB. A pure-audio device with no interrupt-IN endpoint does not start the shared-memory input pump.

### 4. Upstream work GKMD has not adopted (1.6.0 → 2.4.2)

The following upstream work is not present in GKMD; the USB/IP runtime fixes that apply are listed in section 7:

- **1.6.0 – 1.7.3**: virtual VR controllers and the OpenVR driver, Valve personas (Steam Controller, Steam Deck), the Steam Controller 2 raw report, WGI gamepad presentation for the Xbox 360 family, legacy `GetControllerState`, native binary stamping.
- **1.8.0 – 1.12.0**: the identity / audio / DualShock 4 fixes (the USB/IP-relevant ones **are** synced; see below), the Switch 2 Pro with motion (1.11.0), 103 keyboard/mouse profiles and the keyboard/mouse API (1.12.0), and other catalog and persona work.
- **2.0.0**: devices-as-data report fields, feature answers, protocols and report programs; the `ProgramForm` compiler / interpreter; `deviceModelFrom` models; strict profile validation with JSON paths; `HMPort`; identity keys and leases; `HMBuildInfo`; NativeAOT support; ARM64 driver/transport payloads; the Wii U GameCube adapter; the PS Move and DualShock 3 data forms; the 337-profile catalog.
- **2.0.1 – 2.0.3**: the direct host-controller installation **is** synced in the narrow form GKMD needs (the signed `usbip2_ude` package, registered through SetupDi; section 3). `HMUninstall` / `HIDMaestroUninstall.exe`, removal of the usbip-win2 host controller and the vendor root-hub filter, and the Valve persona corrections are not.
- **2.1.0**: the new driver build (power policy released so the Xbox 360 family survives sleep), `UmdfHostPriority = PriorityHigh` for every driver host and highest-priority device clocks, the removal and cleanup rule that asks the device first and retries a refusal in the background, the longer `hmswd.exe` and `pnputil` waits, the xusb22-style rule for the Xbox 360 companion's readers, profile objects returned as snapshots, and the VR submit / haptic-slot locking. The zero-allocation USB/IP and submit-path work that applies to a pure USB/IP engine **is** synced (section 7); the 2.1.0 timing fixes that depend on the driver's frame cache or per-connection URB ownership are not.
- **2.2.0 – 2.4.2**: the SInput persona, `HMBackend` and every profile on USB/IP on Windows on ARM64, XUSB / GIP device functions on USB/IP, the USB record ledger, touchscreens / precision touchpads / pens and 1024-byte reports, Xbox controller names and the `045E:02FF` HID identity, the DualShock 3 native report, and DualSense Bluetooth output and Bluetooth device paths. These depend on the 2.0 data model, the UMDF2 driver or new profiles, so they do not port; the USB/IP runtime fixes among them **are** synced (section 7).

The **USB/IP runtime** fixes from 2.0.0 *are* synced (host-controller-only imports, handshake limits, dead-server sweeps, location-based detach, disposal and audio-event hardening; see the sync list in section 7), together with the 2.0.x and 2.1.0 zero-allocation frame, output, control and submit paths. What GKMD does not carry is the 2.0 data model, the identity/lease system, the full upstream `HMUninstall` record / certificate / file cleanup, and the remaining 2.1.0 driver-side and USB/IP timing fixes; the profile and two-driver work of 2.2.0–2.4.2 is also not ported (section 7).

GKMD instead keeps the probe-only policy, its own direct host-controller install from the embedded signed package (no vendor installer), the code-defined static registry and the 1.x-derived controller API.

### 5. Build / project differences

| Dimension | HIDMaestro 2.4.2 | GKMD |
| --- | --- | --- |
| Output | Class library `HIDMaestro.Core.dll` | NativeAOT shared library: `GKMD.dll` (Windows) / `libGKMD.so` (Linux) |
| TargetFramework | `net10.0-windows10.0.26100.0` | `net10.0-windows` (Windows) and `net10.0` (Linux), built from one project |
| Platform | AnyCPU | x64 and ARM64, one NativeAOT build per RID |
| Namespaces | `HIDMaestro` / `.Internal` / `.Internal.Usbip` | `GKMD` / `.Internal` / `.Internal.Usbip` |
| Directory structure | `sdk/HIDMaestro.Core/` + `Internal/` + `Internal/Usbip/` + `ProgramForm/` + `Internal/Uninstall/` | Flattened to the root + the `Usbip/` subdirectory |
| Driver resources | Embeds UMDF2 driver + XUSB companion + SWD helper + INFs + signing/catalog tools + OpenVR driver + `usbip2_ude` files + `usbip2_filter.sys`, for x64 and ARM64 | **Embeds no UMDF2 driver and no signing/catalog tools**; each build embeds one architecture's signed `usbip2_ude` inf/sys/cat and `usbip2_filter.sys` from `Resources/usbip/`, plus `THIRD-PARTY-NOTICES.txt` |
| usbip-win2 acquisition | Build-time `prepare_usbip.ps1` unpacks the pinned 0.9.8.1 installers into per-architecture host-controller files | The unpacked 0.9.8.1 files are committed under `Resources/usbip/`; hashes are recorded in `UsbipPackage.json` and verified again at runtime. No download target |
| Profile source | 356 JSON files under `profiles/`; the 2.4.2 catalog exposes 344 built-in profiles, compiled into the assembly with source-generated JSON | No JSON resources, constructed in code by `StaticProfileRegistry.cs` |
| Resource logical names | `HIDMaestro.*` | `GKMD.Resources.*` |
| Runtime identifiers | `Global\HIDMaestro*`, `HIDMAESTRO_TIMEOUT_SCALE`, `HKLM\SOFTWARE\HIDMaestro*` | `Global\GKMD*`, `GKMD_TIMEOUT_SCALE`, `HKLM\SOFTWARE\GKMD*` |
| Two-phase build | Required (build the native UMDF2 driver, companion, SWD helper and OpenVR driver for x64/ARM64 first, then the SDK) | Not required; resources are fixed files |
| Version | `2.4.2` | `4.13.0.0` (follows GKME) |
| AOT / trimming | `IsAotCompatible=true`; source-generated JSON, `LibraryImport`, AOT analyzers fail the build on warnings; ships NativeAOT-ready | `PublishAot=true`; every released artifact is native and exported through the `gkmd_*` C ABI; reflection-based `System.Text.Json` in `GKLayoutLoader.cs` is suppressed locally |
| ARM64 | Driver and usbip payloads for x64 and ARM64 in one DLL; since 2.3.0 every profile runs on ARM64 through the USB/IP backend | Four NativeAOT builds; the Windows ARM64 build embeds only the ARM64 host controller package, and the payload is selected by OS architecture |
| Host integration | Generic SDK | GKME compiles the sources into its own AOT image; consumers of the zip use the `gkmd_*` C ABI |

### 6. Removed from the 1.5.1 base (appendix)

These components exist in the 1.5.1 base. Upstream 2.4.2 still carries most of them (several have grown since; `SwitchProPacker` has been replaced by profile state blocks); GKMD carries none of them.

| File / feature (present upstream) | Original responsibility |
| --- | --- |
| `HMDeviceExtractor.cs` | Extracts a full profile from a connected physical HID device (enumeration + descriptor reconstruction) |
| `HMHidDeviceInfo.cs` | Lightweight HID device info DTO for `ListDevices()` |
| `HMPidState.cs` | PID FFB public types (`PidLoadStatus`, `PidStateFlags`, `HMPidBlockLoad`) |
| `Internal/DeviceManager.cs` | Event-driven PnP device management based on `CM_Register_Notification` |
| `Internal/DeviceNodeCreator.cs` | Creates root-enumerated virtual PnP device nodes (including the xinputhid / Xbox legacy / normal HID enumeration paths) |
| `Internal/DeviceOrchestrator.cs` | Controller setup/teardown orchestration from profile to live device, companion creation, orphan sweep, GameInputService warm-up |
| `Internal/DeviceProperties.cs` | Sets FriendlyName / DeviceDesc / BusReportedDeviceDesc via `CM_Set_DevNode_PropertyW` |
| `Internal/DriverBuilder.cs` | Self-contained UMDF2 driver installer (extract, self-sign cert, sign, catalog, pnputil deploy, same-version fast path) |
| `Internal/EmbeddedManifest.cs` | Stable SHA-256 of the embedded driver install payload for the `FullDeploy` fast path |
| `Internal/HidDescriptorReconstructor.cs` | Rebuilds a HID report descriptor from Windows preparsed data |
| `Internal/HidDeviceEnumerator.cs` | SetupAPI + `Hid_*` enumeration of connected HID devices |
| `Internal/HidPreparsedData.cs` | Binary layout mirror of Windows HID preparsed data |
| `Internal/PidReportIdExtractor.cs` | Walks the report descriptor to find the PID Pool/State/BlockLoad Report IDs |
| `Internal/PnputilHelper.cs` | Structured wrapper for `pnputil /enum-drivers`, `/delete-driver` |
| `Internal/SwdDeviceFactory.cs` | Creates an SWD device via `hmswd.exe` (`SwDeviceCreate`) to obtain a real ContainerId |
| `Internal/SwitchProPacker.cs` | SDK-side Switch Pro 0x30 body packing + HD rumble amplitude decoding (logic moved to the device-emulator side) |
| Feature: PID FFB shared section | The entire `GKMD_PidState<N>` section in `SharedMemoryIO`, `PublishPidPool/BlockLoad/State`, `GetCurrentPidBlockLoad`, `WritePidReportIds` |
| Feature: profile disk/embedded loading | `GKContext.LoadProfilesFromDirectory`, `ProfileDatabase.Load/LoadEmbedded` |
| Feature: UMDF2 lifecycle | `InstallDriver`'s ghost sweep / `FullDeploy`, `_batchDisposing`, `RemoveOrphanHidChildrenBatch`, background warm-up tasks |
| `HIDMaestro.Core.csproj` | Upstream SDK project file, superseded by `GKMD.csproj` |

### 7. File-level changes relative to the 1.5.1 base (appendix)

These are the changes GKMD made to the 1.5.1 files. Upstream 2.4.2 has since rewritten many of them, so this table documents GKMD's derivation, not the current 2.4.2 implementation.

| File | Main changes |
| --- | --- |
| `GKContext.cs` | Removes background warm-up from the constructor; `IsDriverInstalled` → `UsbipBackend.IsAvailable`; `InstallUsbipBackend` changed to `Install(interactive:false)` and throws on failure; `InstallDriver` → `EnsureInstalled()` (no longer auto-installs); `RemoveAllVirtualControllers` → `UsbipBackend.DetachAllOwned`; `LoadDefaultProfiles` now uses `StaticProfileRegistry`; removes `LoadProfilesFromDirectory`; `CreateController/CreateControllerAt` always go through USB/IP and allow a USB-only configuration (no HID descriptor); `FinalizeNames` becomes a no-op |
| `GKController.cs` | `_reportBuilder` is nullable, adds `_rawReportBuffer`; `SubmitState` returns immediately for vendor profiles without HID, except Switch personas, which pack the 48-byte Nintendo body (`_switchBodyBuffer`); removes all PID publishing APIs; Switch report shaping lives in the device emulator; `UsbAudio` is created only when there is an audio streaming interface |
| `ControllerProfile.cs` | Adds `SerialNumberString`; removes `Backend` / `RequiresUsbipBackend`; `UsbConfiguration` becomes the descriptor set carried by every profile; `GetOrBuildReportBuilder()` can return null; **removes the entire `ProfileDatabase` class**; `FieldSpec` gains `Divisor` / `FullValue` for the DualShock 4 fixes synced from 1.10.0 |
| `SharedMemoryIO.cs` | **Removes the whole PID state**: PID_STATE size/offset constants, `EnsurePidStateMapping`, `WritePidPool/BlockLoad/State`, `ReadPidBlockLoad`, `WritePidReportIds` and related handles and disposal logic |
| `UsbConfigurationSpec.cs` | Adds `InputReportSize`, `VendorRequests` (including the `VendorControlRequest` type), `Gip`, `ResolutionMultiplier`; comments changed to describe a USB/IP persona descriptor set |
| `UsbDescriptorSet.cs` | `ReportDescriptor` is nullable, adds `HasHidInterface` / `InputEndpoint`; parses the vendor 0x21 class descriptor; the HID interface becomes optional; adds `GetClassDescriptor`; iSerial returns the real serial number; varies a captured serial per controller index and serves a stable synthetic serial for profiles that carry none (upstream 1.8.0 identity fix) |
| `UsbipBackend.cs` | `Attach` passes `UsbipReceiveMode.LowLatency`; the stale sweep detaches only imports whose server is gone and cancels only dead locations' attempts; a failed attach detaches a raced import; `UsbipBackendHandle.Dispose` detaches by location, waits for it to leave the list (with one retry) and cancels its attempts |
| `UsbipDriverInstaller.cs` | Pins **0.9.8.1** and verifies the staged package's per-file SHA-256; `EnsureInstalled` is probe-only and throws "needs install / needs repair / needs reboot" exceptions; `Install` registers the host controller devnode and installs the embedded package through PnP (no vendor installer); keeps `NeedsRebootThisBoot`, `WaitForCurrentAbi`, `IsCurrentAbi`; calls `VhciClient.IsCurrentAbi()` so 0.9.8.1 / 0.9.8.0 / 0.9.7.x are all recognized; `StampOwnerHardwareId` enumerates `ROOT\USB\0000..000F` and stamps each |
| `Usbip/UsbipDriverInstaller.HostController.cs` | New: stages the signed `usbip2_ude` inf/sys/cat into an administrators-only `%ProgramData%\GKMD\usbip\<version>-<arch>` directory, verifies each hash, enumerates existing `ROOT\USB` controllers, registers `ROOT\USBIP_WIN2\UDE` with SetupDi, forces the package on it with `UpdateDriverForPlugAndPlayDevices(INSTALLFLAG_FORCE)`, and finishes an interrupted install; a `Global\GKMD-USBIP-INSTALL` mutex serialises it machine-wide |
| `Usbip/UsbipDriverInstaller.HubFilter.cs` | New: writes `usbip2_filter.sys` to `%SystemRoot%\System32\drivers\GKMDUsbipFilter_<hash8>.sys`, creates the on-demand kernel service `GKMDUsbipFilter`, lists it only in GKMD's own root hub's `UpperFilters`, and restarts that hub only while it is empty; a `Global\GKMD-USBIP-HUBRESTART` gate is shared with `VhciClient.Attach`, and a filter that fails to start is unlisted and noted so it is not retried until the next pin |
| `VhciClient.cs` | Speaks **three vHCI layouts** and probes for the installed one: 0.9.8.1 (`plugin_hardware` 1124, stop 1108, row 1132, `location_hash` after `port`), 0.9.8.0 (1120 / 1104 / 1128) and 0.9.7.x (1100 / 1104 / 1108, no `wsk_events`); `Attach` adds a `UsbipReceiveMode` parameter; `Detach` normalizes ≤0 to `PORT_ALL(-1)`; adds `WaitForPortDetached`, `DetachLocation`, `FindLocation`, `SamePort`, `WaitForLocationDetached`, batched `StopAttachAttempts`, `IsCurrentAbi`, `InstalledLayout`, `UsbipReceiveMode` |
| `UsbipServer.cs` | `Unregister` adds identity validation (prevents an old device from mistakenly deleting a new one); adds host-controller-only import admission, handshake deadline and cap, GKMD's own port range with an OS-assigned fallback, re-attach cancellation for an unknown bus id, claim cleanup on a failed reply, and an import that ends when its device is disposed; isochronous IN `RET_SUBMIT` takes and reports per-packet actual lengths plus the summed `actual_length` |
| `Usbip/TcpConnectionOwner.cs` | New: maps an accepted loopback connection to its owning PID through `GetExtendedTcpTable`, so only the kernel WSK connection (System, PID 4) may import |
| `UsbipEmulatedDevice.cs` | Adds the GIP / Switch input pump branches, vendor-class opaque reporting, `vendorRequests`, Resolution Multiplier, DS4 0x20/0x81, DualSense test commands; only answers `InputEndpoint`; `Audio` is nullable; reconnect/reset cleanup; GIP error logging; DualShock 4 0x01 offsets and 0x05 calibration from upstream 1.10.0; passes the interface / alternate setting to the audio engine; `IsDisposed` / claim checks, an idempotent `Dispose` that wakes the input pump, and a STALL for an input report ID the descriptor does not declare; endpoint `SAMPLING_FREQ` answers the configured sample rate instead of a hard-coded 48 kHz; a pure-audio device with no interrupt-IN endpoint starts no shared-memory input pump |
| `Usbip/GipResponder.cs` | Xbox One now builds a 230-byte metadata blob from the real 214-byte gamepad metadata by appending the PC security opt-out as a fourth interface (keeping `INavigationController`) and recomputing the device / total / client-command offsets; Xbox One `InputReportSize` corrected from 18 to 14. The previous 182-byte sample metadata made `xboxgip` bugcheck on create |
| `Usbip/UsbAudioEngine.cs` | Version semantics follow 0.9.8.x; `DeviceOrchestrator.LogDiag` → `Debug.WriteLine`; infers stream state from isochronous traffic when an older filter never forwards `SET_INTERFACE` (upstream 1.10.0 fix); uses bmRequestType 0x80 for the 0.9.8.1 filter; control and stream changes run on a dedicated event thread in host order, and handler exceptions are dropped; capture pacing allocates whole frames per 1 ms packet with a fractional accumulator and per-packet actual lengths (supporting 44.1 kHz and other non-integral-kHz rates); serves the configured sample rate per endpoint address for `SAMPLING_FREQ` requests |
| `GKAudioStreamOptions.cs` | New: public options for one audio direction (channel count 1–255, sample rate, 8/16/24/32-bit depth, `wChannelConfig`, channel roles, UAC1 Feature Unit enable/mute/volume raw values) |
| `UsbAudioDescriptorBuilder.cs` | New: builds the pure-audio UAC1 device descriptor, Audio Control topology and Feature Units, Audio Streaming interfaces / Type I format / isochronous endpoints and structured `UsbConfigurationSpec` from the `AudioOutput` / `AudioInput` options; rejects a format needing more than 1023 bytes per 1 ms transaction |
| `GKProfile.cs` | Removes `Backend` / `RequiresUsbipBackend`; `Connection` uses `IsNullOrEmpty` for null checks; docs changed from "profile JSON" to "catalog / built-in" |
| `GKLayoutLoader.cs` | Adds `IL3050` / `IL2026` suppressions and `System.Diagnostics.CodeAnalysis`, adapting to AOT / trimming |
| `OemNameOverrideStore.cs` | Adds the `CA1416` (Windows-only) platform compatibility suppression |
| `GKUsbAudio.cs` | Comment update; adds `!` to `device.Audio` now that it is nullable; raises public audio events per handler, dropping an exception instead of ending the audio thread or connection |
| `VendorBlobCodec.cs`, `VendorBlobProgram.cs` | DualShock 4 fixes synced from upstream 1.10.0: `uint16-le` sensor timestamp, touch packet counter, battery `fullValue`, cable bit, and exact 8-bit trigger digital bits |
| `HidReportBuilder.cs`, `HidDescriptorBuilder.cs`, `GKOutputDecodedEventArgs.cs`, `GKOutputEncoder.cs` | Wording / minor null-check syntax only, no functional change |
| `GKProfileBuilder.cs` | Adds `SerialNumberString(...)`, `AudioOutput(...)` / `AudioInput(...)` (callback and shortcut overloads), `AudioBusSpeed(...)` and `AudioPower(...)` to build pure-audio UAC1 profiles; rejects combining audio streams with a HID report descriptor; `FromProfile(...)` round-trips the audio stream formats, channel roles, Feature Unit state, bus speed and power |
| `GKGamepadState.cs`, `GKLayout.cs`, `GKOemNameOverride.cs`, `GKOutputPacket.cs`, `TimeoutScale.cs`, `UsbipProtocol.cs` | **No differences** other than the namespace |

#### Upstream fixes synced (1.5.1 → 1.12.0)

Only fixes that apply to the pure USB/IP design were taken:

- **Audio stream inference** (`9306fc3`): usbip-win2 0.9.8.1 with an older filter driver never forwards `SET_INTERFACE`; the engine now opens a stream on its first isochronous transfer and closes it about 200 ms after the transfers stop, while an interface that has received `SET_INTERFACE` still follows it alone.
- **Stable per-controller serials** (`46054b8`, `a396741`): the USB serial varies by controller index, and profiles without a captured serial get a stable synthetic one. Windows keys the USB instance id on it instead of the vhci port.
- **DualShock 4 reports** (`fd86c1a`): report `0x01` fields sit at SDL/Linux offsets, the sensor timestamp advances in 16/3 µs ticks, battery/full/cable and touch fields follow the real pad, `LT_DIGITAL` / `RT_DIGITAL` follow the 8-bit trigger value, and calibration is the identity (8192/g, 16/°/s) with the DS4 `0x05` ordering.

#### Upstream USB/IP fixes synced (1.12.0 → 2.1.0)

These are the 2.0.x and 2.1.0 changes that live entirely in the USB/IP transport and device layer, so they port without the 2.0 data model:

- **Host-controller-only imports** (`TcpConnectionOwner`): the server admits an `OP_REQ_IMPORT` only when the client end belongs to the System process (PID 4), which is how the kernel WSK connection appears. A local program can no longer import a persona from another process.
- **Handshake limits**: a connection must finish its import handshake within 5 s, and at most 16 handshakes run at once; connections beyond that are closed without a thread unless the host controller opened them.
- **Dead-server sweeps**: a sweep detaches only imports on a port with no listener (or on this process's own port whose bus id it does not export), and cancels re-attach attempts only for those dead locations. A live program's server and imports are left alone.
- **Location-based detach**: `DetachLocation` / `FindLocation` / `WaitForLocationDetached` detach and wait by `(host, server port, bus id)` rather than by a vhci port that may have been reused by another device.
- **Registration gate**: registrations wait while the stale sweep runs, so a new device cannot attach at a location the sweep is about to detach.
- **Attach/import cleanup**: a failed attach detaches a raced import and cancels its attempt; the server holds the device claim from before the import reply, so a failed reply cannot leave the bus id stuck `ST_DEV_BUSY`.
- **Disposal**: a disposed device ends its open import, the handle detaches by location and cancels the location's attempts, `Dispose` wakes the input pump instead of waiting out its 500 ms frame wait, and a second `Dispose` returns.
- **Audio event isolation**: control and stream changes are raised on a dedicated audio event thread in host order, so a slow handler cannot block the connection reader or the audio pump; an exception a handler throws is dropped instead of ending the connection or the process.
- **GET_REPORT(Input)**: a report ID the HID descriptor does not declare is answered with a STALL instead of the last report.
- **Allocation-free USB/IP transfers**: the command reader owns its receive buffer and reuses the arrays for a submit's OUT data, isochronous descriptors and packets; the input pump builds each frame in its own buffer and hands queued frames back to a pool once a read answers them or the queue drops them; Switch and GIP frames are built in place; control replies (descriptors, status, configuration, interface, UAC values, GET_REPORT and the Sony feature stubs) are sent from a device-owned buffer or the stack, with the vendor table's hex answers decoded once at construction; and audio URBs are pooled with their packet and PCM arrays reused.
- **Allocation-free submit path**: `WriteInputFrame` stores through the section's pointer, takes spans, orders the seqlock with one write barrier plus a release store, and keeps the `SetEvent` doorbells out of line; `SubmitRawReport` writes a frame with no fixed bytes straight from the caller's span; `SubmitState` resolves the six simple slots only for the extended codec and the XUSB GIP block, leaving the descriptor path to read the axes itself; and `HidReportBuilder.WriteBits` writes any 1–32-bit field with one masked read-modify-write instead of one pass per bit.
- **In-order output delivery (2.1.0)**: an output ring slot's sequence number is zeroed behind a barrier before the slot is refilled, so a reader 64 packets behind cannot pass both checks on fields mixed from two packets.

#### Upstream USB/IP fixes synced (2.2.0 → 2.4.2)

These 2.2.0–2.4.1 changes live entirely in the USB/IP transport, sweep and device-answer layers, so they port without the 2.0 data model, the UMDF2 driver or new profiles; 2.4.2 adds no portable fix at this layer (see below).

- **Connection-table retries** (`TcpConnectionOwner`): a lookup that finds no owner reads the table up to three times, and each reread's spare room doubles from 64 rows to 8192. Counters record the two ways a single read can fail, so a diagnostic miss says which it was.
- **Attaches held by exited programs** (`EndConnectionsToExitedServers`): before an attach, the host controller's connections to GKMD ports of exited processes are ended. A program killed inside the import handshake otherwise holds the controller's attach path forever; ending that connection fails the handshake, the request returns, and later attaches no longer hang. Only a connection owned by the System process at one end, on a GKMD port at the other, whose server process already has an exit code, is ended.
- **Liveness by connect**: the sweep no longer reads the TCP listener table (which can miss another process's loopback listener on some machines). It connects to every port whose answer decides a detach or a cancel, all at once, with `SIO_TCP_INITIAL_RTO` turning SYN retransmissions off. A dead port fails in under a millisecond inside the 1 s budget, so a process's first create no longer waits seconds.
- **USB 2.0 port count**: the count comes from the host controller's root hub (ports that support USB 2.0 and not USB 3), falling back to the driver's rule over `NumberOfUsb20Ports` / `NumberOfUsb30Ports` when the hub does not answer. Only imports below SuperSpeed count. A create is refused by name before the attach when every port is full, and the attach checks again when it fails.
- **Interrupt IN read length**: each parked interrupt IN URB keeps its `TransferBufferLength`; the input pump, protocol replies and queued-frame answers send no more bytes than it asked for.
- **Extended-frame length**: a device with an HID interface sends an extended frame only at the declared length of the input report it names. Any other frame is not sent, and the last report keeps serving reads and `GET_REPORT(Input)`.
- **No-ID output reports**: a descriptor without `0x85` items publishes report ID 0 and the whole data on interrupt OUT and `SET_REPORT`, instead of reading the first data byte as a report ID. Keyboards, mice and the raw Xbox 360 output therefore match what the UMDF2 driver puts in the ring.
- **Precision touchpad, touchscreen and pen**: three new built-in personas, `precision-touchpad`, `touchscreen` and `pen`. `HidDescriptorBuilder` emits each digitizer descriptor and the feature answers Windows reads and writes at start (including the touchpad's 257-byte certification report). `GKController.SubmitTouch` / `SubmitPen` pack contacts and pen state from the descriptor, and `TouchDeviceMode` exposes the Device Mode Windows writes.
- **1024-byte input lane**: GKMD has no UMDF2 driver, so it does not need upstream's separate wide-frames section; the input section's extended lane grows from 80 to 1024 bytes, carrying a 10-contact touchscreen's 104-byte report and a 257-byte feature answer whole. A multi-report touch submit hands each frame to the pump in turn through an in-process input-read event, so a later frame cannot overwrite an earlier one.
- **Root-hub filter on GKMD's own hub**: `usbip2_filter.sys` is embedded and run as `GKMDUsbipFilter`, listed only in GKMD's own host controller root hub's `UpperFilters`. It answers `QueryBusTime` for `usbaudio.sys`, so a shared-mode render no longer takes the speaker stream in 20 ms pairs, and it forwards select-configuration, select-interface and pipe-reset to the host controller. The hub is restarted for the filter only while it carries no device, under a cross-process gate that `VhciClient.Attach` holds too. The vendor's extension INF, which would add the filter to every USB 3 root hub, is never installed.

One GKMD-specific change accompanies these: the server listens on its own `37286..37301`, clear of HIDMaestro's `18509..18524` / `28509..28524` and FlexInput's `18008`, so the two can run side by side without either taking the other's imports. If the range is full, it falls back to an OS-assigned loopback port.

Not synced because they do not apply or are outside GKMD's pure USB/IP runtime: owner records and transport-index leases (identity/coexistence system), the full `HMUninstall`/removal system and its record ledger (GKMD has a narrow install record and `UninstallUsbipBackend`, but no certificate/file/identity cleanup), the 2.0 data model, and the 2.1.0 driver-side work (power policy, host and clock priorities, removal retries, helper/`pnputil` waits, the xusb22 reader rule). The 2.1.0 USB/IP timing fixes that depend on the driver's frame cache or per-connection URB ownership are also not ported: a gamepad's pump still keeps a short queue and serves the oldest frame instead of replacing the frame no read took; an old connection clears its reads only after releasing the device, so a new import can claim in that window; an unlink still removes a parked read and answers `-ECONNRESET` rather than dropping an already-taken read's answer and returning status 0 after it; audio URBs do not carry their connection; and the attach layout probe and the TCP-table size are not cached. Upstream's ARM64 *driver* payloads stay unsynced for the same reason, but GKMD ships the upstream ARM64 *host controller package* in a separate ARM64 build of the same assembly, so Windows on Arm is supported.

These 2.2.0–2.4.1 USB/IP-layer changes are also not in GKMD, because they depend on the 2.0 data model, the UMDF2 driver or profiles GKMD does not build:

- **XUSB / GIP device functions**: upstream presents `xusbCompanion` and `xinputhid` profiles on USB/IP from model data (`usbFunction` / `gipFunction`); GKMD's Xbox 360 / One / Series personas already carry their own descriptors and GIP responder and have no matching JSON model.
- **USB record ledger and node stamps**: `UsbRecords`, `UsbNodeStamp`, `UsbPresentation` and `UsbipRemoval` serve 2.0 owner records, `xinputhid` naming and uninstall; GKMD has a narrow install record and `UninstallUsbipBackend`, but no device ledger or identity/removal records.
- **PID block**: `UsbipEmulatedDevice.Pid` serves the FFB feature block for profiles with the PID usage page; GKMD's static profiles contain no PID device.
- **HID-collection and first-install waits after a create**: they depend on `DeviceOrchestrator`'s PnP observation; GKMD returns the controller once the attach returns.

#### Upstream 2.4.2 work and where it applies (not synced)

2.4.2 changes only Bluetooth device presentation and profile data in the two-driver system, not GKMD's pure USB/IP runtime:

- **DualSense Bluetooth output**: `dualsense-bt`, `dualsense-bt-full` and `dualsense-edge-bt` now decode both `0x31` framings — `31 <tag> 10` (state from byte 3) and `31 02` (state from byte 2) — and decode the state packet in the packet chain of carrier reports `0x32`–`0x39` (packet 0x10, tag 0x90). Two profile fields, `extendedOutputReport.framings` and `extendedOutputReport.packets`, describe them, and `HMOutputDecodedEventArgs.CrcChecked` is new: true when the report carried its CRC and the SDK compared it, while `CrcValid` stays false only for a compared CRC that differs. GKMD's built-in DualSense is the USB composite persona; it has no Bluetooth DualSense profile and no such profile fields, and its USB output report (0x02) declares no CRC, so this does not apply.
- **Bluetooth device paths**: on the UMDF2 driver a Bluetooth controller's devnode and HID device now use the segment a real Bluetooth device of its transport has (classic `{00001124-...}_VID&..._PID&...`, LE `{00001812-...}&Dev&VID_...&PID_...&REV_...`, with `&IG_00` on an XInput device), so a program that reads the bus from the path, such as DS4Windows' Switch Pro and Joy-Con drivers, sees Bluetooth rather than USB. GKMD has no UMDF2 driver or Bluetooth persona, so this does not apply; on USB/IP the HID path is already the USB device's `HID\VID_...`.
- **Driver version**: the UMDF2 driver's code is unchanged since 2.4.0; 2.4.2 only moves the driver, SDK and tools to version 2.4.2, which does not concern GKMD.

#### Upstream work after 1.12.0 not synced (1.12.0 → 2.1.0)

- **2.0.0** replaces the device layer with JSON data and compiled programs, adds strict profile validation with JSON paths, `HMPort`, identity keys/leases, NativeAOT, ARM64 payloads (GKMD now ships the upstream installers itself, in per-architecture builds), the Wii U GameCube adapter and 337 profiles. These are architectural changes, not fixes that can be ported into GKMD's static C# registry. Its USB/IP runtime fixes are listed above and are synced.
- **2.0.1 – 2.0.3** install usbip-win2's host controller files directly, add `HMUninstall` and removal of usbip-win2's host controller and root-hub filter, and correct the Valve personas. GKMD syncs the direct install and a narrow `UninstallUsbipBackend` (only what GKMD installed), keeps the probe-only install policy, and has no Valve personas to correct; the full `HMUninstall` record/certificate/file cleanup is not synced.
- **2.1.0** reworks frame delivery in the driver and the Xbox 360 companion, ends the Xbox 360 driver's power policy so the family survives sleep, raises the driver-host and clock priorities, hardens removal and cleanup, and trims per-frame work in the SDK and the USB/IP transport. GKMD has no UMDF2 driver, companion or device records, so those parts do not port; the applicable USB/IP and submit-path work is synced, and the parts that are not are listed above.
- 1.6.0 – 1.12.0 features such as VR, Valve personas, Switch 2 Pro, keyboard/mouse profiles, PS Move and DualShock 3 pressure are new personas or APIs rather than fixes; see section 4.

## Directory structure

```
GKMD/
├── GKMD.csproj                 # NativeAOT shared-library project (net10.0-windows; net10.0)
├── AssemblyInfo.cs             # AssemblyVersion / InternalsVisibleTo
├── Native/                     # C ABI surface (the only public native API)
│   ├── GKMDNative.cs           # [UnmanagedCallersOnly] gkmd_* exports
│   └── gkmd.h                  # C header shipped with every artifact
├── GKContext.cs                # Top-level entry: profile catalog + controller lifecycle
├── GKController.cs             # A single virtual controller
├── GKUsbipBackendStatus.cs     # Transport status snapshot + filter state
├── GKProfile.cs / GKProfileBuilder.cs / ControllerProfile.cs
├── GKAudioStreamOptions.cs / UsbAudioDescriptorBuilder.cs # pure-audio UAC1 options and descriptor builder
├── HidDescriptorBuilder.cs / HidReportBuilder.cs
├── SharedMemoryIO.cs           # In-process block + managed events (no named kernel objects)
├── StaticProfileRegistry.cs    # Built-in profiles (constructed in code)
├── TimeoutScale.cs / GKLayout.cs / GKLayoutLoader.cs / ...
├── Usbip/                      # USB/IP backend
│   ├── UsbipBackend.cs / UsbipServer.cs / VhciClient.cs / TcpConnectionOwner.cs
│   ├── VhciClient.Linux.cs     # Linux vhci-hcd attach/detach/status via sysfs
│   ├── TcpConnectionOwner.Linux.cs # /proc/net/tcp uid admission
│   ├── UsbipEmulatedDevice.cs  # Device-side behavior (HID / GIP / Switch / vendor)
│   ├── UsbDescriptorSet.cs / UsbConfigurationSpec.cs
│   ├── UsbipDriverInstaller.cs # Probe + install + upgrade the usbip-win2 transport (Windows)
│   ├── UsbipDriverInstaller.HostController.cs # Stage, register and PnP-install usbip2_ude (Windows)
│   ├── UsbipDriverInstaller.HubFilter.cs # GKMDUsbipFilter on GKMD's own root hub (Windows)
│   ├── UsbipDriverInstaller.Uninstall.cs # Remove GKMD's filter, devnode, package and record (Windows)
│   ├── UsbipInstallRecord.cs   # HKLM\SOFTWARE\GKMD\Usbip install record (Windows)
│   ├── UsbipDriverInstaller.Linux.cs # modprobe vhci_hcd (Linux)
│   ├── UsbipInstallRequiredException.cs / UsbipRebootRequiredException.cs
│   ├── GipProtocol.cs / GipResponder.cs / GipLog.cs
│   └── SonyTestCommandHandler.cs
└── Resources/
    ├── usbip/                    # signed usbip-win2 0.9.8.1 transport
    │   ├── UsbipPackage.json     # provenance and per-file SHA-256
    │   ├── x64/                  # usbip2_ude.inf / .sys / .cat and usbip2_filter.sys, embedded by the x64 build
    │   └── arm64/                # the same files for Windows on Arm
    └── THIRD-PARTY-NOTICES.txt
```

## Build

The project targets `net10.0-windows` (usbip-win2) and `net10.0` (Linux), but
**distribution is NativeAOT**: every released artifact is a native shared
library exporting the `gkmd_*` C ABI (`Native/GKMDNative.cs`,
`Native/gkmd.h`). `GKMD.dll` and `libGKMD.so` are native binaries, not managed
assemblies, and cannot be referenced with `ProjectReference`.

```powershell
# Compile IL only (analyzers / debugging); not the distribution form
dotnet build -c Release

# Native shared library
dotnet publish -c Release -f net10.0-windows -r win-x64
dotnet publish -c Release -f net10.0-windows -r win-arm64
dotnet publish -c Release -f net10.0 -r linux-x64
dotnet publish -c Release -f net10.0 -r linux-arm64

# Release zip (runs Publish, then stages the native binary + gkmd.h + notices)
dotnet build -c Release -f net10.0-windows -t:PackageRelease -r win-x64
dotnet build -c Release -f net10.0-windows -t:PackageRelease -r win-arm64
dotnet build -c Release -f net10.0 -t:PackageRelease -r linux-x64
dotnet build -c Release -f net10.0 -t:PackageRelease -r linux-arm64
```

Cross-compilation constraints:

- NativeAOT cannot cross operating systems. The two Linux RIDs must be built
  on Linux (for example inside WSL); Windows RIDs must be built on Windows.
- Windows ARM64 needs the **MSVC ARM64/ARM64EC build tools** component in
  Visual Studio. The component ID follows the toolset version on VS 2026 (for
  example `Microsoft.VisualStudio.Component.VC.14.44.17.14.ARM64`, not the
  older `...VC.Tools.ARM64`). If the ARM64 linker lives in an older toolset
  than the default one, point the build at it explicitly:

  ```powershell
  $msvc = "C:\Program Files\Microsoft Visual Studio\18\Community\VC\Tools\MSVC\14.44.35207"
  $sdk  = "C:\Program Files (x86)\Windows Kits\10"
  $env:PATH = "$msvc\bin\Hostx64\arm64;$env:PATH"
  $env:LIB  = "$msvc\lib\arm64;$sdk\Lib\10.0.26100.0\um\arm64;$sdk\Lib\10.0.26100.0\ucrt\arm64;$env:LIB"
  dotnet build -c Release -f net10.0-windows -t:PackageRelease -r win-arm64 -p:IlcUseEnvironmentalTools=true
  ```
- Linux ARM64 on an x64 Linux host needs `aarch64-linux-gnu-objcopy` (the
  binutils cross package) and `-p:ObjCopyName=aarch64-linux-gnu-objcopy`.

The Windows x64 build embeds the x64 usbip2_ude package and the ARM64 build
the ARM64 one; the RID selects `UsbipPayloadArch`, and a host that sets its RID
in its own project file can forward it explicitly with
`-p:UsbipPayloadArch=arm64`. Any value other than `x64` / `arm64` fails the
build.

On Linux the library attaches as root and imports from the server in-process.
The distro's `usbip` tool can attach to the same server by hand:

```bash
sudo modprobe vhci_hcd            # or GKContext.InstallUsbipBackend()
sudo usbip --tcp-port 37286 attach -r 127.0.0.1 -b 1-1
```

(`37286` is the first port of the server's range; a running server may hold a
later one in `37286..37301`.)

GKME integration: because the released library is native, GKME compiles the
GKMD sources into its own AOT image instead of using `ProjectReference`:

```xml
<Compile Include="..\GKMD\**\*.cs"
         Exclude="..\GKMD\bin\**;..\GKMD\obj\**;..\GKMD\tools\**;..\GKMD\Native\**;..\GKMD\AssemblyInfo.cs" />
<EmbeddedResource Include="..\GKMD\Resources\usbip\$(UsbipPayloadArch)\usbip2_ude.inf;..\GKMD\Resources\usbip\$(UsbipPayloadArch)\usbip2_ude.sys;..\GKMD\Resources\usbip\$(UsbipPayloadArch)\usbip2_ude.cat">
  <LogicalName>GKMD.Usbip.$(UsbipPayloadArch).%(Filename)%(Extension)</LogicalName>
</EmbeddedResource>
```

## Native AOT and the C ABI

`GKMD.csproj` sets `<PublishAot>true</PublishAot>`. Because the project is an
`OutputType=Library`, the SDK emits a shared library (`NativeLib=Shared`) and
exports every `[UnmanagedCallersOnly]` entry point. The managed API — classes,
events, dictionaries, `string` — is intentionally not exported; callers use the
opaque handles and blittable structures in `Native/gkmd.h`:

| Group | Functions |
| --- | --- |
| Version / error | `gkmd_version`, `gkmd_last_error` |
| Backend | `gkmd_context_is_backend_available`, `..._install_backend`, `..._upgrade_backend`, `..._uninstall_backend(force)`, `..._backend_status`, `..._backend_abi`, `..._backend_package_version` |
| Context | `gkmd_context_create/destroy`, `..._load_default_profiles`, `..._profile_count`, `..._profile_id/name/vid/pid/is_deployable` |
| Controller | `gkmd_context_create_controller`, `gkmd_controller_destroy`, `..._submit_gamepad`, `..._submit_raw`, `..._set_output_callback`, `..._clear_output_callback` |

Functions returning `int` use `0` for success and `-1` for failure;
`gkmd_last_error()` then returns a thread-local UTF-8 message. Profile strings
are written into a caller buffer (pass `NULL` / `0` to query the size).
Output callbacks run on the controller's reader thread and must be fast.

The embedded usbip-win2 package survives NativeAOT publishing: the x64
`GKMD.dll` still returns `usbip2_ude.inf/.sys/.cat` through
`Assembly.GetManifestResourceStream`, and the ARM64 build carries the ARM64
files. The only reflection-based JSON paths (`GKLayoutLoader.cs`,
`System.Text.Json` layout load/save) are annotated locally with
`#pragma warning disable IL2026, IL3050`; a host that serializes layouts at
runtime must keep the `GKLayout*` types alive (for example with a
`JsonSerializerContext` or a trimmer root descriptor). The built-in profile
catalog does not use reflection.

## Releases

Starting with v4.9.0, each [GitHub Release](../../releases) attaches one zip per
platform — `GKMD-v<version>-windows-x64.zip`,
`GKMD-v<version>-windows-arm64.zip`, `GKMD-v<version>-linux-x64.zip` and
`GKMD-v<version>-linux-arm64.zip`. Every zip contains the **NativeAOT shared
library** built for that platform, the C header `gkmd.h`, `LICENSE` and
`THIRD-PARTY-NOTICES.txt`:

| Platform | Binary |
| --- | --- |
| Windows x64 / ARM64 | `GKMD.dll` (native PE, embeds that architecture's usbip-win2 host controller package and root-hub filter) |
| Linux x64 / ARM64 | `libGKMD.so` (native ELF, no driver payload; mainline `vhci_hcd`) |

These are native libraries, not managed assemblies: use them through the
`gkmd_*` C ABI (`gkmd.h`) or compile the sources into a .NET host (GKME does
the latter). Releases up to v4.8.0 attached a managed `GKMD.dll` inside a
single RID-neutral zip. The release changelog lives in
[RELEASE_NOTES.md](RELEASE_NOTES.md).

## License

MIT License, see [LICENSE](LICENSE).

Copyright (c) 2026 GKMD Contributors
Copyright (c) 2026 HIDMaestro Contributors

GKMD is a modified work derived from [HIDMaestro](https://github.com/hifihedgehog/HIDMaestro) v1.5.1, which is distributed under the MIT License. The original copyright belongs to the HIDMaestro Contributors; GKMD retains that notice and marks its derivation. The bundled usbip-win2 (BSD-2-Clause) license is in [Resources/THIRD-PARTY-NOTICES.txt](Resources/THIRD-PARTY-NOTICES.txt).
