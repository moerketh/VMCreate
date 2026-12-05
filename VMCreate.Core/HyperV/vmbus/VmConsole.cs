using System;
using System.Linq;
using System.Management;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace VMCreate
{
    /// <summary>One look at a running VM from the host.</summary>
    /// <param name="OnTimeMs">Time since the guest last (re)started; drops on a guest reboot.</param>
    /// <param name="HeartbeatOk">Hyper-V heartbeat reports OK: a booted system with integration services. An initramfs prompt has none.</param>
    /// <param name="ScreenHash">Hash of a console thumbnail, to tell a still screen from a changing one; null when unavailable.</param>
    public sealed record VmConsoleSample(ulong OnTimeMs, bool HeartbeatOk, string? ScreenHash);

    /// <summary>
    /// The VM's console as the host sees it: its state and screen, and its
    /// virtual keyboard. Typing goes to the VM's own console through Hyper-V,
    /// never to the user's desktop.
    /// </summary>
    public interface IVmConsole
    {
        /// <summary>Null while the VM is not running or cannot be read.</summary>
        Task<VmConsoleSample?> SampleAsync(string vmName, CancellationToken ct);

        /// <summary>Types <paramref name="text"/> and presses Enter.</summary>
        Task TypeLineAsync(string vmName, string text, CancellationToken ct);

        /// <summary>
        /// Msvm_ComputerSystem.EnhancedSessionModeState: 2 available, 6 no
        /// listener seen, 3 off or transient. Null when the VM is not found.
        /// Get-VM's own property can be blank, so this reads WMI.
        /// </summary>
        Task<ushort?> GetEnhancedSessionStateAsync(string vmName, CancellationToken ct);
    }

    /// <summary>
    /// <see cref="IVmConsole"/> over Hyper-V WMI (root\virtualization\v2).
    /// </summary>
    public sealed class WmiVmConsole : IVmConsole
    {
        private const string Namespace = @"root\virtualization\v2";
        private const ushort StatusOk = 2;
        private const uint VkReturn = 0x0D;

        private const uint VkShift = 0x10;

        /// <summary>
        /// Pause between keys. Typing goes through Msvm_Keyboard.TypeKey with
        /// virtual-key codes: at Omarchy 4.6's unlock prompt TypeText was
        /// rejected every time (a whole word, and one character at a time at
        /// 150 and 300 ms), while TypeKey at 300 ms unlocked the disk twice.
        /// </summary>
        internal static readonly TimeSpan KeyInterval = TimeSpan.FromMilliseconds(300);

        private static readonly Regex InvalidVmNameChars = new(@"['\\]", RegexOptions.Compiled);

        public Task<VmConsoleSample?> SampleAsync(string vmName, CancellationToken ct)
            => Task.Run(() => Sample(vmName), ct);

        public async Task TypeLineAsync(string vmName, string text, CancellationToken ct)
        {
            var scope = Scope();
            using var keyboard = Single(scope, $"SELECT * FROM Msvm_Keyboard WHERE SystemName = '{VmGuid(scope, vmName)}'")
                ?? throw new InvalidOperationException($"VM {vmName} has no virtual keyboard.");

            var keys = UsKeys.Map(text);
            foreach (var (vk, shift) in keys)
            {
                ct.ThrowIfCancellationRequested();
                if (shift) Check(keyboard.InvokeMethod("PressKey", new object[] { VkShift }), "PressKey", vmName);
                try
                {
                    Check(keyboard.InvokeMethod("TypeKey", new object[] { vk }), "TypeKey", vmName);
                }
                finally
                {
                    if (shift) Check(keyboard.InvokeMethod("ReleaseKey", new object[] { VkShift }), "ReleaseKey", vmName);
                }
                await Task.Delay(KeyInterval, ct);
            }
            Check(keyboard.InvokeMethod("TypeKey", new object[] { VkReturn }), "TypeKey", vmName);
        }

        public Task<ushort?> GetEnhancedSessionStateAsync(string vmName, CancellationToken ct)
            => Task.Run<ushort?>(() =>
            {
                var scope = Scope();
                using var vm = Single(scope, $"SELECT * FROM Msvm_ComputerSystem WHERE ElementName = '{Validated(vmName)}'");
                return vm?["EnhancedSessionModeState"] is { } state ? Convert.ToUInt16(state) : null;
            }, ct);

        private static VmConsoleSample? Sample(string vmName)
        {
            var scope = Scope();
            using var vm = Single(scope, $"SELECT * FROM Msvm_ComputerSystem WHERE ElementName = '{Validated(vmName)}'");
            if (vm == null || Convert.ToUInt16(vm["EnabledState"]) != 2)
                return null;

            string guid = (string)vm["Name"];
            ulong onTime = Convert.ToUInt64(vm["OnTimeInMilliseconds"] ?? 0UL);

            bool heartbeat = false;
            using (var hb = Single(scope, $"SELECT * FROM Msvm_HeartbeatComponent WHERE SystemName = '{guid}'"))
            {
                if (hb?["OperationalStatus"] is ushort[] status && status.Length > 0)
                    heartbeat = status[0] == StatusOk;
            }

            return new VmConsoleSample(onTime, heartbeat, ScreenHash(scope, guid));
        }

        private static string? ScreenHash(ManagementScope scope, string guid)
        {
            try
            {
                using var settings = Single(scope,
                    $"SELECT * FROM Msvm_VirtualSystemSettingData WHERE VirtualSystemIdentifier = '{guid}' AND VirtualSystemType = 'Microsoft:Hyper-V:System:Realized'");
                using var service = Single(scope, "SELECT * FROM Msvm_VirtualSystemManagementService");
                if (settings == null || service == null)
                    return null;

                using var input = service.GetMethodParameters("GetVirtualSystemThumbnailImage");
                input["TargetSystem"] = settings.Path.Path;
                input["WidthPixels"] = (ushort)160;
                input["HeightPixels"] = (ushort)120;
                using var output = service.InvokeMethod("GetVirtualSystemThumbnailImage", input, null);
                return output?["ImageData"] is byte[] image && image.Length > 0
                    ? Convert.ToHexString(SHA1.HashData(image))
                    : null;
            }
            catch (ManagementException)
            {
                return null;
            }
        }

        private static ManagementScope Scope()
        {
            var scope = new ManagementScope(Namespace);
            scope.Connect();
            return scope;
        }

        private static ManagementObject? Single(ManagementScope scope, string wql)
        {
            using var searcher = new ManagementObjectSearcher(scope, new ObjectQuery(wql));
            using var results = searcher.Get();
            return results.Cast<ManagementObject>().FirstOrDefault();
        }

        private static string VmGuid(ManagementScope scope, string vmName)
        {
            using var vm = Single(scope, $"SELECT * FROM Msvm_ComputerSystem WHERE ElementName = '{Validated(vmName)}'")
                ?? throw new InvalidOperationException($"VM {vmName} not found.");
            return (string)vm["Name"];
        }

        private static string Validated(string vmName)
        {
            if (string.IsNullOrEmpty(vmName) || InvalidVmNameChars.IsMatch(vmName))
                throw new ArgumentException($"VM name '{vmName}' is not valid in a WQL query.", nameof(vmName));
            return vmName;
        }

        private static void Check(object? result, string method, string vmName)
        {
            uint rc = Convert.ToUInt32(result ?? 0u);
            if (rc != 0)
                throw new InvalidOperationException($"Msvm_Keyboard.{method} on VM {vmName} returned {rc}.");
        }
    }

    /// <summary>
    /// Printable ASCII to Windows virtual-key codes on a US layout, the layout
    /// the Omarchy seed installs with. Hyper-V sends key positions; the guest
    /// layout gives them meaning.
    /// </summary>
    internal static class UsKeys
    {
        private const string Unshifted = "`1234567890-=[]\\;',./";
        private const string Shifted = "~!@#$%^&*()_+{}|:\"<>?";
        private static readonly uint[] Codes =
        {
            0xC0, 0x31, 0x32, 0x33, 0x34, 0x35, 0x36, 0x37, 0x38, 0x39, 0x30, 0xBD, 0xBB,
            0xDB, 0xDD, 0xDC, 0xBA, 0xDE, 0xBC, 0xBE, 0xBF,
        };

        public static (uint Vk, bool Shift)[] Map(string text)
            => text.Select(Key).ToArray();

        private static (uint, bool) Key(char c)
        {
            if (c is >= 'a' and <= 'z') return (char.ToUpperInvariant(c), false);
            if (c is >= 'A' and <= 'Z') return (c, true);
            if (c == ' ') return (0x20, false);
            int i = Unshifted.IndexOf(c);
            if (i >= 0) return (Codes[i], false);
            i = Shifted.IndexOf(c);
            if (i >= 0) return (Codes[i], true);
            throw new ArgumentException("Only printable ASCII can be typed into a VM console.", nameof(c));
        }
    }
}
