using Microsoft.Extensions.Logging;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace VMCreate
{
    /// <summary>
    /// Optional for Windows images: turns Microsoft Defender off. The change is
    /// made offline, in the elevated unattend injection before first boot
    /// (<see cref="IOfflineWindowsPreparation"/>), where the protected Defender
    /// keys can still be written; after boot this step confirms it, and
    /// remediates live, with the same <see cref="WindowsDefenderVerifier"/>
    /// FLARE VM uses. Off by default.
    /// <para>FLARE VM is excluded: it has its own required step.</para>
    /// </summary>
    public class DisableDefenderStep : IConfigurableCustomizationStep, IDistributionOptionMetadata, IOfflineWindowsPreparation
    {
        public string Name => "Disable Microsoft Defender";
        public CustomizationPhase Phase => CustomizationPhase.PostBoot;
        public StepPlatform Platform => StepPlatform.Windows;
        public int Order => 100;
        public string? ProgressPhaseId => (this as IDistributionOptionMetadata)?.DeployPhaseId;

        public bool IsApplicable(GalleryItem? item, VmCustomizations? customizations)
            => IsVisibleFor(item)
               && customizations?.DistributionOptions.Any(o =>
                      string.Equals(o.Name, Name, StringComparison.OrdinalIgnoreCase) && o.IsEnabled) == true;

        // ── IOfflineWindowsPreparation ──────────────────────────────────
        public bool DisablesDefenderOffline => true;
        public bool DisablesWindowsUpdateOffline => false;

        public async Task ExecuteAsync(IGuestShell shell, GalleryItem item, VmCustomizations customizations,
            ILogger logger, CancellationToken ct)
        {
            logger.LogInformation("Verifying Microsoft Defender is disabled on VM {VMName}", shell.VmName);
            await WindowsDefenderVerifier.VerifyDisabledAsync(shell, logger, ct);
        }

        // ── IConfigurableCustomizationStep (UI metadata) ────────────────
        public string CardTitle => "Microsoft Defender";
        public string CardDescription => "Turn off Microsoft Defender antivirus, real-time protection, Tamper Protection and SmartScreen before first boot. For lab and analysis VMs; leaves the VM unprotected.";
        public string Label => "Disable Microsoft Defender";
        public string Tooltip => "Edits the offline registry before the VM first boots (needs administrator approval), then verifies over PowerShell Direct and fixes anything that did not stick.";
        public bool DefaultEnabled => false;
        public bool IsOptional => true;

        // ── IDistributionOptionMetadata (deploy-phase UI) ───────────────
        public string DeployTitle => "Disable Microsoft Defender";
        public string DeployDescription => "Verifying Microsoft Defender is off";
        public string DeployPhaseId => "Sub_DisableDefender";
        public string DeployIconName => "Shield24";
        public string? DeployCompletionInfo => null;

        public bool IsVisibleFor(GalleryItem? item)
            => item?.IsWindows == true
               && !item.HasTag("flare-vm")
               && !string.Equals(item.Name, "FLARE VM", StringComparison.OrdinalIgnoreCase);
    }
}
