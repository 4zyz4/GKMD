#if GKMD_WINDOWS

using System;
using Microsoft.Win32;

// Compiled only for the Windows TFM; the analyzer does not see the guard.
#pragma warning disable CA1416

namespace GKMD.Internal.Usbip;

/// <summary>What GKMD installed of usbip-win2 on this machine:
/// <c>HKLM\SOFTWARE\GKMD\Usbip</c>. Written before the driver install and
/// completed after it, so a removal can tell GKMD's own host controller and
/// driver package from another program's. A machine holds one record, of the
/// last install or upgrade.</summary>
/// <param name="Instance">The host controller devnode GKMD registered, or the
/// existing one it finished or upgraded. Null when the record was written
/// before registration.</param>
/// <param name="Owned">True when GKMD registered that devnode (it carries
/// <c>ROOT\GKMD_OWNED_UDE</c>); false when GKMD only put its package or
/// filter on another program's controller.</param>
/// <param name="DriverVer">The whole DriverVer of the package GKMD put on,
/// date and version.</param>
/// <param name="OemInf">The published INF (oemNN.inf) the recorded devnode
/// runs, null until the driver install has returned.</param>
/// <param name="PackageAdded">True when that package was not in the driver
/// store before GKMD's install.</param>
/// <param name="PackagesBefore">The usbip2_ude packages the driver store
/// held before GKMD's install.</param>
internal sealed record UsbipInstallRecord(
    string? Instance,
    bool Owned,
    string? DriverVer,
    string? OemInf,
    bool PackageAdded,
    string[] PackagesBefore,
    DateTime InstalledUtc,
    string SdkVersion)
{
    internal const string Key = @"SOFTWARE\GKMD\Usbip";

    /// <summary>Write the record. Instance goes last, and a record of
    /// another instance loses its Instance first: a record that names an
    /// instance always carries its ownership, so a crash part way through
    /// leaves no record rather than a wrong one.</summary>
    internal static void Write(UsbipInstallRecord r)
    {
        try
        {
            using var k = Registry.LocalMachine.CreateSubKey(Key);
            if (!string.Equals(k.GetValue("Instance") as string, r.Instance, StringComparison.OrdinalIgnoreCase))
                k.DeleteValue("Instance", throwOnMissingValue: false);
            k.SetValue("Owned", r.Owned ? 1 : 0, RegistryValueKind.DWord);
            if (r.DriverVer != null) k.SetValue("DriverVer", r.DriverVer, RegistryValueKind.String);
            else k.DeleteValue("DriverVer", throwOnMissingValue: false);
            if (r.OemInf != null) k.SetValue("OemInf", r.OemInf, RegistryValueKind.String);
            else k.DeleteValue("OemInf", throwOnMissingValue: false);
            k.SetValue("PackageAdded", r.PackageAdded ? 1 : 0, RegistryValueKind.DWord);
            k.SetValue("PackagesBefore", r.PackagesBefore, RegistryValueKind.MultiString);
            k.SetValue("InstalledUtc", r.InstalledUtc.ToString("o", System.Globalization.CultureInfo.InvariantCulture),
                RegistryValueKind.String);
            k.SetValue("SdkVersion", r.SdkVersion, RegistryValueKind.String);
            if (r.Instance != null)
                k.SetValue("Instance", r.Instance, RegistryValueKind.String);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(
                $"UsbipInstallRecord: not written: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>The record, or null when there is none or it names no
    /// instance and no driver package.</summary>
    internal static UsbipInstallRecord? Read()
    {
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(Key);
            if (k == null) return null;
            string? instance = k.GetValue("Instance") as string;
            string? oemInf = k.GetValue("OemInf") as string;
            if (string.IsNullOrEmpty(instance) && string.IsNullOrEmpty(oemInf)) return null;
            DateTime.TryParse(k.GetValue("InstalledUtc") as string,
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.RoundtripKind, out DateTime when);
            return new UsbipInstallRecord(
                string.IsNullOrEmpty(instance) ? null : instance,
                k.GetValue("Owned") is int owned && owned != 0,
                k.GetValue("DriverVer") as string,
                string.IsNullOrEmpty(oemInf) ? null : oemInf,
                k.GetValue("PackageAdded") is int added && added != 0,
                k.GetValue("PackagesBefore") as string[] ?? Array.Empty<string>(),
                when,
                k.GetValue("SdkVersion") as string ?? "");
        }
        catch { return null; }
    }

    internal static bool Exists()
    {
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(Key);
            return k != null;
        }
        catch { return false; }
    }

    internal static void Delete()
    {
        try { Registry.LocalMachine.DeleteSubKeyTree(Key, throwOnMissingSubKey: false); }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(
                $"UsbipInstallRecord: not deleted: {ex.GetType().Name}: {ex.Message}");
        }
    }
}

#endif
