using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace VMCreate.Gallery
{
    /// <summary>
    /// Verifies that Windows Defender was disabled offline before the VM's first boot.
    ///
    /// The actual disable happens in the elevated unattend injection, which loads
    /// the offline SOFTWARE and SYSTEM registry hives while the VHDX is mounted on
    /// the host, before WdFilter/WdBoot can block the changes. This step asks for
    /// that change (<see cref="IOfflineWindowsPreparation"/>) and confirms it took
    /// effect with <see cref="WindowsDefenderVerifier"/>.
    ///
    /// This step is required before installing FLARE VM because Windows Defender
    /// interferes with malware analysis tools and FLARE VM installation. Other
    /// Windows images get the optional "Disable Microsoft Defender" step instead.
    /// </summary>
    public class FlareVmDisableDefenderStep : IConfigurableCustomizationStep, IDistributionOptionMetadata, IOfflineWindowsPreparation
    {
        // ── ICustomizationStep ──────────────────────────────────────────
        public string Name => "Remove Windows Defender";
        public CustomizationPhase Phase => CustomizationPhase.PostBoot;
        public StepPlatform Platform => StepPlatform.Windows;
        public int Order => 100;

        public string? ProgressPhaseId => (this as IDistributionOptionMetadata)?.DeployPhaseId;

        public bool IsApplicable(GalleryItem? item, VmCustomizations? customizations)
            => IsVisibleFor(item);

        // ── IOfflineWindowsPreparation ──────────────────────────────────
        public bool DisablesDefenderOffline => true;
        public bool DisablesWindowsUpdateOffline => false;

        public async Task ExecuteAsync(
            IGuestShell shell, GalleryItem item, VmCustomizations customizations,
            ILogger logger, CancellationToken ct)
        {
            logger.LogInformation("Verifying Windows Defender is disabled on VM {VMName}", shell.VmName);

            await WindowsDefenderVerifier.VerifyDisabledAsync(shell, logger, ct);

            // Windows Update can re-enable Defender; FLARE VM keeps it off.
            await WindowsDefenderVerifier.EnsureServiceDisabledAsync(shell, "wuauserv", logger, ct);

            logger.LogInformation("Windows Defender verification completed on VM {VMName}", shell.VmName);
        }

        // ── IConfigurableCustomizationStep (UI metadata) ────────────────
        public string CardTitle => "Remove Windows Defender";
        public string CardDescription => "Remove Windows Defender by modifying the offline registry before first boot. Required for FLARE VM installation.";
        public string Label => "Remove Windows Defender (required)";
        public string Tooltip => "Disables Windows Defender, Tamper Protection, and related security services offline before the VM boots. Verified after first boot.";
        public bool DefaultEnabled => true;
        public bool IsOptional => false;

        // ── IDistributionOptionMetadata (deploy-phase UI) ───────────────
        public string DeployTitle => "Remove Windows Defender";
        public string DeployDescription => "Removing Windows Defender and related security components";
        public string DeployPhaseId => "Sub_RemoveDefender";
        public string DeployIconName => "Shield24";
        public string? DeployCompletionInfo => null;

        public bool IsVisibleFor(GalleryItem? item)
            => item.HasTag("flare-vm")
               || string.Equals(item?.Name, "FLARE VM", StringComparison.OrdinalIgnoreCase);
    }
}
