using CreateVM;
using Microsoft.Extensions.Logging;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using VMCreate.HyperV;

namespace VMCreate
{
    /// <summary>
    /// PowerShell-backed implementation of <see cref="IVmBootManager"/>.
    /// </summary>
    public class PowerShellVmBootManager : IVmBootManager
    {
        private readonly IPowerShellExecutor _executor;
        private readonly ILogger<PowerShellVmBootManager> _logger;

        public PowerShellVmBootManager(IPowerShellExecutor executor, ILogger<PowerShellVmBootManager> logger)
        {
            _executor = executor ?? throw new ArgumentNullException(nameof(executor));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        }

        public async Task AddBootDvd(VmDeploymentPlan plan, string mediaPath, CancellationToken cancellationToken)
        {
            _logger.LogInformation("Checking for DVD drive on VM: {VMName}", plan.VmName);

            var existing = await _executor.RunCommandAsync("Get-VMDvdDrive",
                new System.Collections.Generic.Dictionary<string, object?> { ["VMName"] = plan.VmName },
                cancellationToken);

            if (existing.Output.Count == 0)
            {
                var addResult = await _executor.RunCommandAsync("Add-VMDvdDrive",
                    new System.Collections.Generic.Dictionary<string, object?> { ["VMName"] = plan.VmName },
                    cancellationToken);
                if (addResult.HadErrors)
                    throw new Exception($"Failed to add DVD drive: {addResult.ErrorSummary}");
                _logger.LogInformation("Added DVD drive to VM: {VMName}", plan.VmName);
            }
            else
            {
                _logger.LogInformation("DVD drive already exists on VM: {VMName}", plan.VmName);
            }

            var setResult = await _executor.RunCommandAsync("Set-VMDvdDrive",
                new System.Collections.Generic.Dictionary<string, object?>
                {
                    ["VMName"] = plan.VmName,
                    ["Path"] = mediaPath,
                }, cancellationToken);
            if (setResult.HadErrors)
                throw new Exception($"Failed to attach ISO to DVD drive: {setResult.ErrorSummary}");

            _logger.LogInformation("Attached ISO to DVD drive: {MediaPath}", mediaPath);
        }

        public async Task AttachIsoToNewDvdDrive(VmDeploymentPlan plan, string mediaPath, CancellationToken cancellationToken)
        {
            // Always add a fresh drive instead of reusing one: Set-VMDvdDrive without a
            // controller/location acts on the FIRST drive, so retargeting here would
            // silently swap the installer ISO for this (non-bootable seed) media —
            // which is exactly how VMs ended up PXE-booting past an empty DVD.
            var result = await _executor.RunCommandAsync("Add-VMDvdDrive",
                new System.Collections.Generic.Dictionary<string, object?>
                {
                    ["VMName"] = plan.VmName,
                    ["Path"] = mediaPath,
                }, cancellationToken);
            if (result.HadErrors)
                throw new Exception($"Failed to attach ISO to a new DVD drive: {result.ErrorSummary}");

            _logger.LogInformation("Attached ISO on a new DVD drive: {MediaPath}", mediaPath);
        }

        public async Task RemoveBootDvd(VmDeploymentPlan plan, string mediaPath, CancellationToken cancellationToken)
        {
            // Multiple DVD drives may be attached (installer + aux seed), so detaching
            // must target the drive that actually holds this media — Set-VMDvdDrive
            // without a controller/location would error on ambiguity or clear the
            // wrong (installer) drive.
            var dvds = await _executor.RunCommandAsync("Get-VMDvdDrive",
                new System.Collections.Generic.Dictionary<string, object?> { ["VMName"] = plan.VmName },
                cancellationToken);
            if (dvds.HadErrors)
                throw new Exception($"Failed to query DVD drives: {dvds.ErrorSummary}");

            var match = dvds.Output
                .Select(d => (
                    Path: d.Properties["Path"]?.Value as string,
                    ControllerNumber: System.Convert.ToInt32(d.Properties["ControllerNumber"]?.Value ?? 0),
                    ControllerLocation: System.Convert.ToInt32(d.Properties["ControllerLocation"]?.Value ?? 0)))
                .FirstOrDefault(t => t.Path != null && string.Equals(t.Path, mediaPath, StringComparison.OrdinalIgnoreCase));
            if (match.Path == null)
            {
                _logger.LogWarning("No DVD drive holding {MediaPath} on VM {VMName} — nothing to detach", mediaPath, plan.VmName);
                return;
            }

            var result = await _executor.RunCommandAsync("Set-VMDvdDrive",
                new System.Collections.Generic.Dictionary<string, object?>
                {
                    ["VMName"] = plan.VmName,
                    ["ControllerNumber"] = match.ControllerNumber,
                    ["ControllerLocation"] = match.ControllerLocation,
                    ["Path"] = null,
                }, cancellationToken);
            if (result.HadErrors)
                throw new Exception($"Failed to detach ISO from DVD drive: {result.ErrorSummary}");

            _logger.LogInformation("Detached ISO from DVD drive: {MediaPath}", mediaPath);
        }

        public async Task SetFirstBootToDvd(VmDeploymentPlan plan, CancellationToken cancellationToken)
        {
            // Boot-device ordering via Set-VMFirmware is a Generation 2 cmdlet.
            // Generation 1 VMs use the VMBios cmdlets, so skip the firmware update
            // and rely on the default BIOS boot order (or let the caller configure
            // it explicitly with Set-VMBios if required).
            if (await IsGeneration1Async(plan, cancellationToken))
            {
                _logger.LogInformation(
                    "Skipping DVD-first boot configuration for Generation 1 VM {VMName}; Set-VMFirmware is not available.",
                    plan.VmName);
                return;
            }

            var dvd = await _executor.RunCommandAsync("Get-VMDvdDrive",
                new System.Collections.Generic.Dictionary<string, object?> { ["VMName"] = plan.VmName },
                cancellationToken);
            var dvdDrive = dvd.Output.FirstOrDefault();
            if (dvdDrive == null)
                throw new Exception("No DVD drive found for VM. Ensure the cloning ISO is attached.");

            var result = await _executor.RunCommandAsync("Set-VMFirmware",
                new System.Collections.Generic.Dictionary<string, object?>
                {
                    ["VMName"] = plan.VmName,
                    ["FirstBootDevice"] = dvdDrive,
                }, cancellationToken);
            if (result.HadErrors)
                throw new Exception($"Failed to set DVD as first boot device: {result.ErrorSummary}");
        }

        public async Task SetFirstBootToHardDrive(VmDeploymentPlan plan, CancellationToken cancellationToken)
        {
            // Boot-order configuration is a Generation 2 feature (Set-VMFirmware).
            // Generation 1 VMs do not support the cmdlet, so skip it. The BIOS
            // boot order defaults to the first hard disk when one is attached.
            if (await IsGeneration1Async(plan, cancellationToken))
            {
                _logger.LogInformation(
                    "Skipping boot-order configuration for Generation 1 VM {VMName}; Set-VMFirmware is not available.",
                    plan.VmName);
                return;
            }

            var drives = await _executor.RunCommandAsync("Get-VMHardDiskDrive",
                new System.Collections.Generic.Dictionary<string, object?> { ["VMName"] = plan.VmName },
                cancellationToken);
            var firstDrive = drives.Output.FirstOrDefault();
            if (firstDrive == null)
                throw new Exception("No hard disk drive found for VM. Ensure a VHDX is attached.");

            // -FirstBootDevice only pins slot 1; the remaining entries keep their
            // prior relative order. New VMs enumerate the network adapter first,
            // which left the boot list as HDD -> PXE -> DVD: a still-blank disk
            // (e.g. the unattended Omarchy install) fell through to a seemingly
            // endless PXE wait instead of booting the installer DVD. Set the full
            // list explicitly so any fallthrough reaches the DVD before the NIC.
            var dvds = await _executor.RunCommandAsync("Get-VMDvdDrive",
                new System.Collections.Generic.Dictionary<string, object?> { ["VMName"] = plan.VmName },
                cancellationToken);
            var adapters = await _executor.RunCommandAsync("Get-VMNetworkAdapter",
                new System.Collections.Generic.Dictionary<string, object?> { ["VMName"] = plan.VmName },
                cancellationToken);
            var bootOrder = new object[] { firstDrive }
                .Concat(dvds.Output.Cast<object>())
                .Concat(adapters.Output.Cast<object>())
                .ToArray();

            var result = await _executor.RunCommandAsync("Set-VMFirmware",
                new System.Collections.Generic.Dictionary<string, object?>
                {
                    ["VMName"] = plan.VmName,
                    ["BootOrder"] = bootOrder,
                }, cancellationToken);
            if (result.HadErrors)
                throw new Exception($"Failed to set boot order to hard drive, DVD, network: {result.ErrorSummary}");

            _logger.LogInformation("Set boot order to hard drive, DVD, network for VM: {VMName}", plan.VmName);
        }

        public async Task SetSecureBoot(VmDeploymentPlan plan, string secureBootTemplate, CancellationToken cancellationToken)
        {
            // Secure Boot is a UEFI/Generation 2 feature. Hyper-V's Set-VMFirmware
            // cmdlet does not exist for Generation 1 VMs, so calling it there
            // fails even when the plan requests SecureBoot=false. Query the VM's
            // actual generation and skip the firmware configuration for Gen 1.
            if (await IsGeneration1Async(plan, cancellationToken))
            {
                _logger.LogInformation(
                    "Skipping secure boot configuration for Generation 1 VM {VMName}; Secure Boot is a UEFI feature.",
                    plan.VmName);
                return;
            }

            var result = await _executor.RunCommandAsync("Set-VMFirmware",
                new System.Collections.Generic.Dictionary<string, object?>
                {
                    ["VMName"] = plan.VmName,
                    ["EnableSecureBoot"] = plan.SecureBoot.ToOnOff(),
                    ["SecureBootTemplate"] = secureBootTemplate ?? plan.SecureBootTemplate,
                }, cancellationToken);
            if (result.HadErrors)
                throw new Exception($"Failed to set secure boot: {result.ErrorSummary}");
        }

        /// <summary>
        /// Queries the VM's Hyper-V generation. Returns <c>true</c> for Generation 1,
        /// which does not support the Generation 2-only <c>Set-VMFirmware</c> cmdlet.
        /// </summary>
        private async Task<bool> IsGeneration1Async(VmDeploymentPlan plan, CancellationToken cancellationToken)
        {
            var vmInfo = await _executor.RunCommandAsync("Get-VM",
                new System.Collections.Generic.Dictionary<string, object?> { ["Name"] = plan.VmName },
                cancellationToken);
            if (vmInfo.HadErrors || vmInfo.Output.Count == 0)
                throw new Exception($"Failed to query VM generation: {vmInfo.ErrorSummary}");

            int generation = System.Convert.ToInt32(vmInfo.Output[0].Properties["Generation"]?.Value ?? 0);
            return generation == 1;
        }
    }
}
