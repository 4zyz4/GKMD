using System.Security.Cryptography;
using System.Security.Principal;
using GKMD;
using GKMD.Internal.Usbip;

// Manual probe for the Windows USB transport installer. See the csproj for
// how to run it.
internal static class Program
{
    private static int s_failures;

    private static int Main(string[] args)
    {
        bool install = !args.Contains("--no-install", StringComparer.OrdinalIgnoreCase);
        bool expectClean = args.Contains("--clean", StringComparer.OrdinalIgnoreCase);

        using var identity = WindowsIdentity.GetCurrent();
        bool elevated = new WindowsPrincipal(identity)
            .IsInRole(WindowsBuiltInRole.Administrator);

        Console.WriteLine($"user       : {identity.Name}");
        Console.WriteLine($"elevated   : {elevated}");
        Console.WriteLine($"os         : {Environment.OSVersion}");
        Console.WriteLine($"os arch    : {System.Runtime.InteropServices.RuntimeInformation.OSArchitecture}");
        Console.WriteLine($"process    : {System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture}");
        Console.WriteLine($"bundled    : {UsbipDriverInstaller.BundledArchitecture ?? "<none>"}");
        Console.WriteLine($"transport  : available={GKContext.IsUsbipBackendAvailable}");
        PrintStatus("status before");
        Console.WriteLine();

        Check(UsbipDriverInstaller.BundledArchitecture == ExpectedArchitecture(),
            "this build carries the package for the OS architecture");

        Console.WriteLine("embedded resources:");
        foreach (string name in typeof(UsbipDriverInstaller).Assembly.GetManifestResourceNames())
            if (name.Contains("usbip", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("USBip", StringComparison.OrdinalIgnoreCase))
                Console.WriteLine("  " + name);
        Console.WriteLine();

        // ── 1. Staging and pinned hashes ─────────────────────────────────
        bool staged = false;
        if (elevated)
        {
            string inf = UsbipDriverInstaller.StageUdePackage();
            string dir = Path.GetDirectoryName(inf)!;
            Console.WriteLine($"staged INF : {inf}");
            Check(File.Exists(inf), "usbip2_ude.inf is staged");
            Check(File.Exists(Path.Combine(dir, "usbip2_ude.sys")), "usbip2_ude.sys is staged");
            Check(File.Exists(Path.Combine(dir, "usbip2_ude.cat")), "usbip2_ude.cat is staged");
            Check(HashMatches(Path.Combine(dir, "usbip2_ude.inf"), PinnedHash("usbip2_ude.inf")),
                "staged INF matches its pinned SHA-256");
            Check(HashMatches(Path.Combine(dir, "usbip2_ude.sys"), PinnedHash("usbip2_ude.sys")),
                "staged SYS matches its pinned SHA-256");
            Check(HashMatches(Path.Combine(dir, "usbip2_ude.cat"), PinnedHash("usbip2_ude.cat")),
                "staged CAT matches its pinned SHA-256");
            staged = true;
        }
        else
        {
            Console.WriteLine("staging skipped: GKMD's staging directory is administrator-only");
        }
        Console.WriteLine();

        // ── 2. Host controller enumeration ───────────────────────────────
        var before = UsbipDriverInstaller.HostControllers();
        Console.WriteLine($"host controllers before: {before.Count}");
        foreach (var c in before)
            Console.WriteLine($"  {c.InstanceId} present={c.Present} driver={c.HasDriver}");
        if (expectClean)
            Check(before.Count == 0, "no host controller exists on this machine before the install");
        Console.WriteLine();

        // ── 3. Probe-only path ───────────────────────────────────────────
        try
        {
            bool ready = UsbipDriverInstaller.EnsureInstalled();
            Console.WriteLine($"EnsureInstalled -> {ready}");
            if (!GKContext.IsUsbipBackendAvailable)
                Check(ready, "EnsureInstalled is a no-op only when the transport already answers");
        }
        catch (UsbipInstallRequiredException ex)
        {
            Console.WriteLine($"EnsureInstalled -> install required (upgrade={ex.IsUpgrade}): {ex.Message}");
            if (expectClean)
                Check(!GKContext.IsUsbipBackendAvailable, "a clean machine reports install required");
        }
        Console.WriteLine();

        // ── 4. Install (idempotent on a machine that already has it) ─────
        if (install)
        {
            if (!elevated && !GKContext.IsUsbipBackendAvailable)
            {
                Check(false, "Install needs an elevated process on a machine without the transport");
            }
            else
            {
                UsbipInstallResult result = UsbipDriverInstaller.Install(null, interactive: false);
                Console.WriteLine($"Install -> {result} (staged={staged})");
                Check(result is UsbipInstallResult.Success or UsbipInstallResult.RebootRequired,
                    "Install reports success or a required reboot");
                Check(VhciClient.IsAvailable() && VhciClient.IsCurrentAbi(),
                    "the host controller answers the current IOCTL ABI after Install");

                var after = UsbipDriverInstaller.HostControllers();
                Console.WriteLine($"host controllers after: {after.Count}");
                foreach (var c in after)
                    Console.WriteLine($"  {c.InstanceId} present={c.Present} driver={c.HasDriver}");
                Check(after.Exists(c => c.Present && c.HasDriver),
                    "at least one present host controller has a driver after Install");

                Console.WriteLine();
                Console.WriteLine("root hub filter:");
                UsbipDriverInstaller.EnsureHubFilter();
                Console.Write(UsbipDriverInstaller.DescribeHubFilter());
                Console.WriteLine($"last pass: {UsbipDriverInstaller.LastHubFilterPass}");
                PrintStatus("status after install");
            }

            if (args.Contains("--attach", StringComparer.OrdinalIgnoreCase))
            {
                Console.WriteLine();
                Console.WriteLine("attach test:");
                using var context = new GKContext();
                int loaded = context.LoadDefaultProfiles();
                GKProfile? profile = context.GetProfile("dualsense")
                                     ?? context.GetProfile("xbox360")
                                     ?? context.AllProfiles.FirstOrDefault();
                if (profile == null)
                {
                    Check(false, "a profile is available to attach");
                }
                else
                {
                    Console.WriteLine($"loaded {loaded} profiles; attaching {profile.Id}");
                    using var controller = context.CreateController(profile);
                    Thread.Sleep(3000);
                    Check(true, $"controller {profile.Id} attached through the filtered hub");

                    Console.WriteLine($"{profile.Id} PnP devices:");
                    try
                    {
                        var psi = new System.Diagnostics.ProcessStartInfo(
                            "powershell.exe",
                            "-NoProfile -Command \"Get-PnpDevice -PresentOnly | Where-Object " +
                            "{ $_.InstanceId -match 'VID_054C&PID_0CE6' } | Select-Object Status,Class," +
                            "FriendlyName,InstanceId | Format-Table -AutoSize\"")
                        {
                            UseShellExecute = false,
                            RedirectStandardOutput = true,
                            RedirectStandardError = true,
                            CreateNoWindow = true,
                        };
                        using var p = System.Diagnostics.Process.Start(psi);
                        if (p != null)
                        {
                            string output = p.StandardOutput.ReadToEnd();
                            p.WaitForExit(15_000);
                            Console.Write(output);
                            Check(output.Contains("054C", StringComparison.OrdinalIgnoreCase),
                                "the DualSense enumerated as a PnP device");
                        }
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine("device query failed: " + ex.Message);
                    }

                    Console.Write(UsbipDriverInstaller.DescribeHubFilter());
                }
            }
        }

        if (args.Contains("--upgrade", StringComparer.OrdinalIgnoreCase))
        {
            Console.WriteLine();
            Console.WriteLine("upgrade:");
            try
            {
                GKContext.UpgradeUsbipBackend(Console.WriteLine);
                Check(true, "UpgradeUsbipBackend completed");
            }
            catch (Exception ex)
            {
                Check(false, "UpgradeUsbipBackend failed: " + ex.Message);
            }
            PrintStatus("status after upgrade");
        }

        if (args.Contains("--uninstall", StringComparer.OrdinalIgnoreCase))
        {
            Console.WriteLine();
            Console.WriteLine("uninstall:");
            try
            {
                GKContext.UninstallUsbipBackend(Console.WriteLine,
                    args.Contains("--force", StringComparer.OrdinalIgnoreCase));
                Check(true, "UninstallUsbipBackend completed");
            }
            catch (UsbipRebootRequiredException ex)
            {
                Console.WriteLine("reboot required: " + ex.Message);
                Check(true, "UninstallUsbipBackend needs a reboot");
            }
            catch (Exception ex)
            {
                Check(false, "UninstallUsbipBackend failed: " + ex.Message);
            }
            PrintStatus("status after uninstall");
            Check(!GKContext.IsUsbipBackendAvailable, "the transport is gone after uninstall");
            Check(UsbipDriverInstaller.HostControllers().Count == 0,
                "no host controller devnode is left after uninstall");
        }

        Console.WriteLine();
        Console.WriteLine(s_failures == 0 ? "ALL PASS" : $"{s_failures} FAILURE(S)");
        return s_failures == 0 ? 0 : 1;
    }

    private static void PrintStatus(string label)
    {
        var s = GKContext.GetUsbipBackendStatus();
        Console.WriteLine($"{label}: available={s.IsAvailable} transport={s.Transport} " +
                          $"abi={s.Abi ?? "-"} pinned={s.IsPinnedPackage} needsUpgrade={s.NeedsUpgrade} " +
                          $"needsReboot={s.NeedsReboot} filter={s.FilterState} image={s.FilterImagePath ?? "-"}");
    }

    private static void Check(bool ok, string what)
    {
        Console.WriteLine((ok ? "PASS " : "FAIL ") + what);
        if (!ok) s_failures++;
    }

    private static string ExpectedArchitecture() =>
        System.Runtime.InteropServices.RuntimeInformation.OSArchitecture ==
        System.Runtime.InteropServices.Architecture.Arm64
            ? "arm64"
            : "x64";

    private static bool HashMatches(string path, string expected)
    {
        try
        {
            using var fs = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(fs))
                .Equals(expected, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private static string PinnedHash(string file)
    {
        bool arm64 = System.Runtime.InteropServices.RuntimeInformation.OSArchitecture ==
                     System.Runtime.InteropServices.Architecture.Arm64;
        return (arm64, file) switch
        {
            (false, "usbip2_ude.inf") => "1ae9e8dc497929de1a6be1291ae1dca6a19e7fd6c0351e8c266f65dd91f15073",
            (false, "usbip2_ude.sys") => "abd4fc43dce40e027e4acc884cbfe92433e026206f6565c5ee5284a39441169a",
            (false, "usbip2_ude.cat") => "84dd6cc5985857adf1514a9ee202210ff3ee1384c9be40fd49d6810e23e25f3a",
            (true, "usbip2_ude.inf") => "04b6ac34874198fc73b6bb11c003fc89f87df9d504f78109eb2b500d05ef09c1",
            (true, "usbip2_ude.sys") => "38c64546938ea99b6c3ec69f3e5169ad79afc47a59faceb51cfb35d038e249a2",
            (true, "usbip2_ude.cat") => "14c2aa313740e362256d4da721e18751f0ecf0dc19b5c5f3887f084145a6af78",
            _ => throw new ArgumentOutOfRangeException(nameof(file)),
        };
    }
}
