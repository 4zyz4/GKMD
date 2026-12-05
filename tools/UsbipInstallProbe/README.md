# UsbipInstallProbe

Manual probe for the Windows USB transport installer. It is not part of the
library build.

It checks, in order:

1. the embedded `GKMD.Usbip.<arch>.usbip2_ude.*` and
   `usbip2_filter.sys` resources and their pinned SHA-256 values;
2. the existing `ROOT\USB` host controllers and whether a driver is bound;
3. `EnsureInstalled()` (probe-only) on the current machine;
4. `Install()` (idempotent on a machine that already has the transport);
5. the root-hub filter (`GKMDUsbipFilter`) service, image, `UpperFilters` and
   driver stack;
6. `GetUsbipBackendStatus()` before and after each step;
7. with `--attach`, a DualSense controller is created through the filtered
   hub and its PnP devices are printed, including the `MEDIA` audio interface;
8. with `--upgrade`, `UpgradeUsbipBackend()` is run (a no-op on the pinned
   package);
9. with `--uninstall`, `UninstallUsbipBackend()` is run at the end, and the
   probe checks that the transport, host controller devnode and filter are
   gone. Add `--force` to allow attached devices.

Run it from an **elevated** shell for the staging and install checks. Without
elevation it still lists the resources and controllers and skips staging.

## Build and run

```powershell
dotnet build tools/UsbipInstallProbe/UsbipInstallProbe.csproj -c Release

# Read-only checks; staging is skipped when not elevated
dotnet run --project tools/UsbipInstallProbe -- --no-install

# Full install (no-op when the transport is already present)
dotnet run --project tools/UsbipInstallProbe

# Also attach a DualSense through the filtered hub and print its PnP devices
dotnet run --project tools/UsbipInstallProbe -- --attach

# Status/upgrade, then a full install + uninstall cycle
dotnet run --project tools/UsbipInstallProbe -- --upgrade --uninstall
```

To launch an elevated run without changing the current shell:

```powershell
Start-Process dotnet -Verb RunAs -Wait -ArgumentList @(
  'run', '--project', 'tools/UsbipInstallProbe', '--', '--no-install')
```

## Clean-machine test in Windows Sandbox

Publish the probe self-contained, map the publish folder into Windows Sandbox,
and run it with `--clean` so the probe fails if a host controller already
exists. A `.wsb` logon command can run:

```cmd
UsbipInstallProbe.exe --clean > C:\share\result.txt 2>&1
```

`--clean` only adds the "no host controller before the install" assertion; the
default mode is the normal install test.
