using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using VMCreate.MediaHandlers;

namespace VMCreate.HyperV.VmCreation
{
    /// <summary>
    /// Creates a VM from a native Hyper-V image (pre-built VHDX). These images require
    /// no conversion. For Windows native images, unattend.xml is injected into the VHDX
    /// via an elevated child process before first boot, then optional post-boot
    /// customization steps run over PowerShell Direct.
    /// </summary>
    public class NativeHyperVVmCreationStrategy : IVmCreationStrategy
    {
        /// <summary>Enhanced Session transport for Windows guests; see CreateVMAsync.</summary>
        internal const string WindowsEnhancedSessionTransport = "VMBus";

        private readonly IVmLifecycleManager _lifecycleManager;
        private readonly IVmDiskManager _diskManager;
        private readonly IVmBootManager _bootManager;
        private readonly IVmNetworkManager _networkManager;
        private readonly IVmConfigManager _configManager;
        private readonly IGuestShellFactory _guestShellFactory;
        private readonly IUnattendInjector _unattendInjector;
        private readonly IPostBootCustomizationService _postBootService;
        private readonly ILogger<NativeHyperVVmCreationStrategy> _logger;
        private readonly IVmPathService _pathService;
        private readonly IPostBootStepPlanner _stepPlanner;

        public NativeHyperVVmCreationStrategy(
            IVmLifecycleManager lifecycleManager,
            IVmDiskManager diskManager,
            IVmBootManager bootManager,
            IVmNetworkManager networkManager,
            IVmConfigManager configManager,
            IGuestShellFactory guestShellFactory,
            IUnattendInjector unattendInjector,
            IPostBootCustomizationService postBootService,
            ILogger<NativeHyperVVmCreationStrategy> logger,
            IVmPathService pathService,
            IPostBootStepPlanner stepPlanner)
        {
            _lifecycleManager = lifecycleManager ?? throw new ArgumentNullException(nameof(lifecycleManager));
            _diskManager = diskManager ?? throw new ArgumentNullException(nameof(diskManager));
            _bootManager = bootManager ?? throw new ArgumentNullException(nameof(bootManager));
            _networkManager = networkManager ?? throw new ArgumentNullException(nameof(networkManager));
            _configManager = configManager ?? throw new ArgumentNullException(nameof(configManager));
            _guestShellFactory = guestShellFactory ?? throw new ArgumentNullException(nameof(guestShellFactory));
            _unattendInjector = unattendInjector ?? throw new ArgumentNullException(nameof(unattendInjector));
            _postBootService = postBootService ?? throw new ArgumentNullException(nameof(postBootService));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _pathService = pathService ?? throw new ArgumentNullException(nameof(pathService));
            _stepPlanner = stepPlanner ?? throw new ArgumentNullException(nameof(stepPlanner));
        }

        public bool CanHandle(GalleryItem item, DiskImageFormat actualFileType)
            => item.IsNativeHyperV;

        public async Task CreateVMAsync(VmCreationContext ctx)
        {
            VmDeploymentPlan plan = ctx.Plan;
            VmCustomizations vmCustomizations = ctx.Customizations;
            GalleryItem item = ctx.GalleryItem;
            string mediaPath = ctx.MediaResult.FinalMediaPath;

            // Static addressing (CLI --static-ip) rides a NoCloud seed, which
            // no native-Hyper-V (Windows) deploy carries: the flags would be
            // silently ignored. Fail loudly before any VM work.
            if (vmCustomizations.HasStaticNetwork)
                throw new InvalidOperationException(
                    $"--static-ip requires a Linux image whose first boot consumes a NoCloud seed. '{item.Name}' " +
                    "is a native Hyper-V image; VMCreate does not configure its addressing — deploy it with DHCP.");
            int detectedGeneration = ctx.MediaResult.VmGeneration;
            var cancellationToken = ctx.CancellationToken;
            var progress = ctx.Progress;

            string secureBootTemplate;
            if (!string.IsNullOrEmpty(item.SecureBootTemplate))
                secureBootTemplate = item.SecureBootTemplate;
            else if (!string.Equals(item.SecureBoot, "false", StringComparison.OrdinalIgnoreCase))
                secureBootTemplate = "MicrosoftWindows";
            else
                secureBootTemplate = plan.SecureBootTemplate;

            progress.Report(CreateVMProgressInfo.ForPhase(VmDeploymentPhase.CreateVM, VmDeploymentSubStep.CreateVMSkeleton));
            await _lifecycleManager.CreateVMAsync(plan, _pathService.DefaultVmPath, detectedGeneration, cancellationToken);
            await _configManager.RecordLoginCredentials(plan, item.InitialUsername, item.InitialPassword, cancellationToken);

            progress.Report(CreateVMProgressInfo.ForPhase(VmDeploymentPhase.CreateVM, VmDeploymentSubStep.ConnectNic));
            await _networkManager.ConnectNetworkAdapter(plan, cancellationToken);

            progress.Report(CreateVMProgressInfo.ForPhase(VmDeploymentPhase.CreateVM, VmDeploymentSubStep.ConfigureHardware));
            await _configManager.SetCpuCount(plan, cancellationToken);
            await _configManager.DisableDynamicMemory(plan, cancellationToken);
            await _bootManager.SetSecureBoot(plan, secureBootTemplate, cancellationToken);
            if (vmCustomizations.EnableIntegrationServices)
                await _configManager.EnableGuestServices(plan, cancellationToken);

            progress.Report(CreateVMProgressInfo.ForPhase(VmDeploymentPhase.CreateVM, VmDeploymentSubStep.AttachDisk));

            if (item.IsWindows)
            {
                var vhdxInfo = new FileInfo(mediaPath);
                if (vhdxInfo.IsReadOnly)
                {
                    _logger.LogInformation("Clearing read-only attribute on VHDX for VM {VMName}: {VhdxPath}", plan.VmName, mediaPath);
                    vhdxInfo.IsReadOnly = false;
                }

                if (vmCustomizations.SkipUnattend)
                {
                    _logger.LogWarning("Skipping unattend.xml injection for VM {VMName} as requested; the first boot will be interactive OOBE and PowerShell Direct post-boot steps may fail.", plan.VmName);
                }
                else
                {
                    var unattendOptions = UnattendOptions.For(
                        item, _stepPlanner.GetPlannedSteps(StepPlatform.Windows, item, vmCustomizations));
                    bool injected = await _unattendInjector.InjectAsync(mediaPath, unattendOptions, cancellationToken);
                    if (!injected)
                        throw new InvalidOperationException(
                            "Administrator approval is required to prepare the Windows image (unattend injection). Deployment cancelled.");
                }
            }

            // The boot disk goes first: SetFirstBootToHardDrive boots the
            // first attached drive.
            await _diskManager.AddExistingHardDrive(plan, mediaPath, cancellationToken);
            foreach (string dataDisk in FindDataDisks(plan, mediaPath))
            {
                _logger.LogInformation("Attaching data disk {DataDisk} to VM {VMName}", Path.GetFileName(dataDisk), plan.VmName);
                await _diskManager.AddExistingHardDrive(plan, dataDisk, cancellationToken);
            }

            progress.Report(CreateVMProgressInfo.ForPhase(VmDeploymentPhase.CreateVM, VmDeploymentSubStep.SetBootOrder));
            await _bootManager.SetFirstBootToHardDrive(plan, cancellationToken);

            if (plan.VirtualizationEnabled)
            {
                progress.Report(CreateVMProgressInfo.ForPhase(VmDeploymentPhase.CreateVM, VmDeploymentSubStep.EnableNestedVirt));
                await _configManager.EnableVirtualization(plan, cancellationToken);
            }

            // Before the first start: Hyper-V only polls for the Enhanced
            // Session listener on a worker started with the HvSocket transport.
            // Windows guests are the exception: they serve Enhanced Session
            // over VMBus and never answer on HvSocket (EnhancedSessionModeState
            // stays 6), which is why Microsoft's gallery leaves the transport
            // unset for its Windows images and sets HvSocket only for Ubuntu.
            if (vmCustomizations.EnableIntegrationServices)
            {
                var transportPlan = item.IsWindows
                    ? plan with { EnhancedSessionTransportType = WindowsEnhancedSessionTransport }
                    : plan;
                await _configManager.SetEnhancedSession(transportPlan, cancellationToken);
            }

            progress.Report(CreateVMProgressInfo.ForPhase(VmDeploymentPhase.StartVM));
            await _lifecycleManager.StartVM(plan, cancellationToken);

            if (item.IsWindows)
            {
                await RunWindowsPostBootAsync(ctx);
                ctx.GuestReady = true;
            }
        }

        /// <summary>
        /// The other VHDX files of a multi-disk appliance (the GNS3 VM ships a
        /// boot disk and a data disk). The media handler picks the boot disk
        /// as <paramref name="mediaPath"/>; the rest were extracted next to it.
        /// Only the VM's own disk folder (named after the VM, created fresh for
        /// each deploy) is searched, so unrelated files are never attached.
        /// </summary>
        internal static IReadOnlyList<string> FindDataDisks(VmDeploymentPlan plan, string mediaPath)
        {
            string? directory = Path.GetDirectoryName(mediaPath);
            if (string.IsNullOrEmpty(directory)
                || !string.Equals(Path.GetFileName(directory), plan.VmName, StringComparison.OrdinalIgnoreCase)
                || !Directory.Exists(directory))
                return Array.Empty<string>();

            return Directory.EnumerateFiles(directory, "*.vhdx", SearchOption.TopDirectoryOnly)
                .Where(p => !string.Equals(Path.GetFullPath(p), Path.GetFullPath(mediaPath), StringComparison.OrdinalIgnoreCase))
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private async Task RunWindowsPostBootAsync(VmCreationContext ctx)
        {
            var shell = _guestShellFactory.CreateForWindows(
                ctx.Plan.VmName,
                ctx.GalleryItem.InitialUsername ?? UnattendOptions.DefaultUsername,
                ctx.GalleryItem.InitialPassword ?? UnattendOptions.DefaultPassword);

            ctx.Progress.Report(CreateVMProgressInfo.ForPhase(VmDeploymentPhase.PostBoot, VmDeploymentSubStep.WaitForSsh));
            await shell.WaitForReadyAsync(ctx.CancellationToken);

            await _postBootService.RunWindowsPostBootAsync(
                shell, ctx.Plan, ctx.GalleryItem, ctx.Customizations, ctx.Progress, ctx.CancellationToken);
        }
    }
}
