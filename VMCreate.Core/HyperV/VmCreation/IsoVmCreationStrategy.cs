using Microsoft.Extensions.Logging;
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using VMCreate.Cidata;
using VMCreate.MediaHandlers;

namespace VMCreate.HyperV.VmCreation
{
    /// <summary>
    /// Creates a VM from an ISO installer image. Attaches an empty VHDX, mounts the ISO,
    /// and boots the VM so the installer can run. For Windows ISOs an unattend.xml ISO is
    /// also attached so setup runs unattended, followed by optional post-boot customization
    /// steps over PowerShell Direct. For ISOs tagged <c>omarchy</c> a cidata seed ISO is
    /// attached so the Omarchy installer runs fully unattended; deployment then waits for
    /// the installed system's SSH to come up. Other Arch-based ISOs (Athena OS, BlackArch,
    /// plain Arch live ISOs) are manual installs and must NOT take this path.
    /// </summary>
    public class IsoVmCreationStrategy : IVmCreationStrategy
    {
        /// <summary>
        /// Whether a deployment of <paramref name="item"/> ends with
        /// <see cref="VmDeploymentSubStep.ArmEnhancedSession"/>: the unattended
        /// Omarchy install with integration services on. The GUI builds the
        /// card from this, so the card and the work can't diverge.
        /// </summary>
        public static bool ArmsEnhancedSession(GalleryItem? item, VmCustomizations? customizations)
            => item != null && !item.IsWindows
               && item.HasTag(EnablePasswordlessSudoStep.OmarchyTag)
               && customizations?.EnableIntegrationServices == true;

        private readonly IVmLifecycleManager _lifecycleManager;
        private readonly IVmDiskManager _diskManager;
        private readonly IVmBootManager _bootManager;
        private readonly IVmNetworkManager _networkManager;
        private readonly IVmConfigManager _configManager;
        private readonly IGuestShellFactory _guestShellFactory;
        private readonly ISshKeyManager _sshKeyManager;
        private readonly IPostBootCustomizationService _postBootService;
        private readonly ILogger<IsoVmCreationStrategy> _logger;
        private readonly IVmPathService _pathService;
        private readonly IVmConsole _vmConsole;

        public IsoVmCreationStrategy(
            IVmLifecycleManager lifecycleManager,
            IVmDiskManager diskManager,
            IVmBootManager bootManager,
            IVmNetworkManager networkManager,
            IVmConfigManager configManager,
            IGuestShellFactory guestShellFactory,
            ISshKeyManager sshKeyManager,
            IPostBootCustomizationService postBootService,
            ILogger<IsoVmCreationStrategy> logger,
            IVmPathService pathService,
            IVmConsole vmConsole)
        {
            _lifecycleManager = lifecycleManager ?? throw new ArgumentNullException(nameof(lifecycleManager));
            _diskManager = diskManager ?? throw new ArgumentNullException(nameof(diskManager));
            _bootManager = bootManager ?? throw new ArgumentNullException(nameof(bootManager));
            _networkManager = networkManager ?? throw new ArgumentNullException(nameof(networkManager));
            _configManager = configManager ?? throw new ArgumentNullException(nameof(configManager));
            _guestShellFactory = guestShellFactory ?? throw new ArgumentNullException(nameof(guestShellFactory));
            _sshKeyManager = sshKeyManager ?? throw new ArgumentNullException(nameof(sshKeyManager));
            _postBootService = postBootService ?? throw new ArgumentNullException(nameof(postBootService));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _pathService = pathService ?? throw new ArgumentNullException(nameof(pathService));
            _vmConsole = vmConsole ?? throw new ArgumentNullException(nameof(vmConsole));
        }

        public bool CanHandle(GalleryItem item, DiskImageFormat actualFileType)
            => actualFileType == DiskImageFormat.Iso;

        public async Task CreateVMAsync(VmCreationContext ctx)
        {
            ctx.Logger.Log($"Starting ISO VM creation for {ctx.Plan.VmName}");

            VmDeploymentPlan plan = ctx.Plan;
            VmCustomizations vmCustomizations = ctx.Customizations;
            GalleryItem item = ctx.GalleryItem;
            string mediaPath = ctx.MediaResult.FinalMediaPath;
            int detectedGeneration = ctx.MediaResult.VmGeneration;
            var cancellationToken = ctx.CancellationToken;
            var progress = ctx.Progress;

            string defaultVmPath = _pathService.DefaultVmPath;

            // Static addressing (CLI --static-ip) rides the Omarchy cidata
            // seed. Every OTHER ISO deploy is a manual install — no seed, no
            // deployment SSH at all — so the address would never be applied
            // and the flags would be silently ignored. Fail loudly before the
            // VM skeleton is created.
            if (vmCustomizations.HasStaticNetwork && !item.HasTag(EnablePasswordlessSudoStep.OmarchyTag))
            {
                throw new InvalidOperationException(
                    $"--static-ip requires the unattended Omarchy install (a NoCloud seed drives it). '{item.Name}' " +
                    "is a manual ISO install — VMCreate never configures its network, so a static address cannot be " +
                    "delivered; deploy it with DHCP and configure the address inside the installer.");
            }

            progress.Report(CreateVMProgressInfo.ForPhase(VmDeploymentPhase.CreateVM, VmDeploymentSubStep.CreateVMSkeleton));
            await _lifecycleManager.CreateVMAsync(plan, defaultVmPath, detectedGeneration, cancellationToken);

            progress.Report(CreateVMProgressInfo.ForPhase(VmDeploymentPhase.CreateVM, VmDeploymentSubStep.ConnectNic));
            await _networkManager.ConnectNetworkAdapter(plan, cancellationToken);

            progress.Report(CreateVMProgressInfo.ForPhase(VmDeploymentPhase.CreateVM, VmDeploymentSubStep.ConfigureHardware));
            await _configManager.SetCpuCount(plan, cancellationToken);
            await _configManager.DisableDynamicMemory(plan, cancellationToken);

            string secureBootTemplate = item.SecureBootTemplate ?? plan.SecureBootTemplate;
            await _bootManager.SetSecureBoot(plan, secureBootTemplate, cancellationToken);

            if (vmCustomizations.EnableIntegrationServices)
                await _configManager.EnableGuestServices(plan, cancellationToken);

            progress.Report(CreateVMProgressInfo.ForPhase(VmDeploymentPhase.CreateVM, VmDeploymentSubStep.AttachDisk));
            await _diskManager.AddNewHardDrive(plan, _pathService.DefaultVhdxPath, cancellationToken);

            progress.Report(CreateVMProgressInfo.ForPhase(VmDeploymentPhase.CreateVM, VmDeploymentSubStep.AttachBootDvd));
            await _bootManager.AddBootDvd(plan, mediaPath, cancellationToken);

            string? unattendIsoPath = null;
            string? cidataIsoPath = null;
            if (item.IsWindows)
            {
                _logger.LogInformation("Creating unattend.xml ISO for automated Windows installation on VM {VMName}", plan.VmName);
                unattendIsoPath = Path.Combine(_pathService.DefaultVhdxPath, $"{plan.VmName}_unattend.iso");
                try
                {
                    UnattendFloppyBuilder.BuildUnattendIsoFromContent(
                        unattendIsoPath,
                        File.ReadAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Unattend", "autounattend.xml")),
                        _logger);
                    await _bootManager.AttachIsoToNewDvdDrive(plan, unattendIsoPath, cancellationToken);
                    _logger.LogInformation("Attached unattend.xml ISO to VM {VMName}", plan.VmName);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to create unattend.xml ISO for VM {VMName} — Windows installation will require manual input", plan.VmName);
                    unattendIsoPath = null;
                }
            }
            else if (item.HasTag(EnablePasswordlessSudoStep.OmarchyTag))
            {
                // Tag-gated, not distro-gated: LinuxDistro.Arch covers Athena OS
                // and plain Arch ISOs too, and only Omarchy ships an unattended
                // installer. An un-tagged Arch ISO on this path would get an
                // Omarchy seed ISO, a 20 GB disk floor, and a 40-minute wait for
                // an "omarchy" user that manual installs never create.
                _logger.LogInformation("Creating cidata seed ISO for unattended Omarchy installation on VM {VMName}", plan.VmName);
                cidataIsoPath = Path.Combine(_pathService.DefaultVhdxPath, $"{plan.VmName}_cidata.iso");
                // Validate the plan's drive size up front: a misconfigured plan
                // (zero, or below Omarchy's ~20 GB floor) cannot be fixed by the
                // warn-and-continue fallback below, which would just boot a live
                // ISO that fails at partition time.
                if (plan.NewDriveSizeInGB * 1024L * 1024 * 1024 < CidataSeedBuilder.MinimumDiskSizeBytes)
                    throw new ArgumentException(
                        $"Deployment plan drive size {plan.NewDriveSizeInGB} GB is below the Omarchy minimum of {CidataSeedBuilder.MinimumDiskSizeBytes / (1024L * 1024 * 1024)} GB.",
                        nameof(plan));
                try
                {
                    CidataSeedOptions seedOptions = await BuildCidataSeedOptionsAsync(plan, item, vmCustomizations, cancellationToken);
                    CidataSeedBuilder.BuildCidataIso(cidataIsoPath, seedOptions, _logger);
                    await _bootManager.AttachIsoToNewDvdDrive(plan, cidataIsoPath, cancellationToken);
                    _logger.LogInformation("Attached cidata seed ISO to VM {VMName} on a dedicated drive — installer ISO stays bootable", plan.VmName);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to create cidata seed ISO for VM {VMName} — falling back to DVD boot; Omarchy will require a fully manual install", plan.VmName);
                    cidataIsoPath = null;
                }
            }

            progress.Report(CreateVMProgressInfo.ForPhase(VmDeploymentPhase.CreateVM, VmDeploymentSubStep.SetBootOrder));
            if (cidataIsoPath != null)
            {
                // The target disk is still blank, so firmware falls through to
                // the installer DVD on the first boot. Omarchy's installer
                // reboots into the installed system by itself — with DVD-first
                // boot order that reboot would loop straight back into the
                // installer, so the hard drive must stay first.
                await _bootManager.SetFirstBootToHardDrive(plan, cancellationToken);
                await _configManager.RecordLoginCredentials(plan, item.InitialUsername, item.InitialPassword, cancellationToken);
            }
            else
            {
                await _bootManager.SetFirstBootToDvd(plan, cancellationToken);
            }

            if (plan.VirtualizationEnabled)
            {
                progress.Report(CreateVMProgressInfo.ForPhase(VmDeploymentPhase.CreateVM, VmDeploymentSubStep.EnableNestedVirt));
                await _configManager.EnableVirtualization(plan, cancellationToken);
            }

            // Set the Enhanced Session transport BEFORE the first start: Hyper-V
            // only polls the guest's vsock listener on a worker started with
            // HvSocket. Switching transport on a running VM does not arm the
            // poller, so Enhanced Session stays unavailable until a host restart.
            if (vmCustomizations.EnableIntegrationServices)
                await _configManager.SetEnhancedSession(plan, cancellationToken);

            progress.Report(CreateVMProgressInfo.ForPhase(VmDeploymentPhase.StartVM));
            await _lifecycleManager.StartVM(plan, cancellationToken);

            // Manual-install ISOs stay not-ready: the VM is sitting in the
            // installer, which is no state to checkpoint.
            if (item.IsWindows)
            {
                await RunWindowsPostBootAsync(ctx);
                ctx.GuestReady = true;
            }

            if (cidataIsoPath != null)
            {
                await WaitForOmarchyInstallAsync(ctx, cidataIsoPath);
                ctx.GuestReady = true;
            }
            else if (unattendIsoPath != null && File.Exists(unattendIsoPath))
            {
                try
                {
                    await _bootManager.RemoveBootDvd(plan, unattendIsoPath, cancellationToken);
                    File.Delete(unattendIsoPath);
                    _logger.LogInformation("Cleaned up unattend ISO for VM {VMName}", plan.VmName);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to clean up unattend ISO for VM {VMName}", plan.VmName);
                }
            }
        }

        /// <summary>
        /// Builds the seed options for an unattended Omarchy install. The installer
        /// only enables sshd on the installed system when the seed carries an
        /// authorized_keys file, so the deployment SSH key is always injected.
        /// </summary>
        private async Task<CidataSeedOptions> BuildCidataSeedOptionsAsync(
            VmDeploymentPlan plan, GalleryItem item, VmCustomizations customizations, CancellationToken ct)
        {
            string publicKey = customizations.CustomSshPublicKeyPath != null
                ? await _sshKeyManager.ReadPublicKeyAsync(customizations.CustomSshPublicKeyPath, ct)
                : await _sshKeyManager.EnsureKeyPairAsync(ct);

            // Static addressing matches the live session's single NIC by MAC;
            // the adapter exists from skeleton time (New-VM assigned it).
            string? primaryMac = customizations.HasStaticNetwork
                ? await _networkManager.GetPrimaryAdapterMacAddressAsync(plan, ct)
                : null;

            return new CidataSeedOptions
            {
                Username = item.InitialUsername ?? "omarchy",
                Password = SeedPassword(item),
                Hostname = plan.VmName,
                AuthorizedKeys = publicKey,
                DiskSizeBytes = (long)plan.NewDriveSizeInGB * 1024 * 1024 * 1024,
                // CLI --static-ip/--gateway/--dns: static addressing rides the
                // seed (cloud-init applies it to the live session; the
                // installer copies it into the installed system). Null under
                // DHCP keeps the seed free of a network-config file. Validated
                // and normalized in one place — StaticNetworkConfig.Create.
                StaticNetwork = customizations.HasStaticNetwork
                    ? StaticNetworkConfig.Create(customizations.StaticIp, customizations.StaticGateway, customizations.StaticDns, primaryMac)
                    : null,
                // 4.6+ installers only install encrypted; the deploy password
                // doubles as the disk passphrase (see UnlockOmarchyDiskAsync).
                EncryptDisk = CidataSeedBuilder.RequiresEncryption(item.Version),
            };
        }

        /// <summary>
        /// Waits for the unattended Omarchy install to finish, runs the shared
        /// Linux post-boot pipeline (opening with the passwordless-sudo
        /// bootstrap that authorizes itself once via <c>sudo -S</c> over ssh
        /// stdin), then detaches and deletes the seed ISO. Login only succeeds
        /// on the installed system (sshd enabled, authorized_keys from the
        /// seed), after the installer downloaded all packages and rebooted.
        /// The live ISO environment may answer SSH too (Omarchy 4.5 does,
        /// with its own host key): the shell drops that never-logged-in pin
        /// when the installed system's key replaces it. That can far
        /// exceed a single WaitForReadyAsync window, so the wait is retried
        /// with fresh IP discovery each round.
        /// </summary>
        private async Task WaitForOmarchyInstallAsync(VmCreationContext ctx, string cidataIsoPath)
        {
            try
            {
                string privateKeyPath = _sshKeyManager.GetPrivateKeyPath(ctx.Customizations.CustomSshPublicKeyPath);
                string username = ctx.GalleryItem.InitialUsername ?? "omarchy";
                // The installed system's address is known statically when the
                // deployment pinned one (CLI --static-ip): Hyper-V's DHCP-
                // lease-driven discovery may never see it, so the pinned
                // address is the SSH target. The host part only — the seed
                // carries the full CIDR.
                var shell = ctx.Customizations.HasStaticNetwork
                    ? _guestShellFactory.CreateWithPinnedIp(ctx.Plan.VmName, privateKeyPath, username, ctx.Customizations.StaticIpHost!)
                    : _guestShellFactory.Create(ctx.Plan.VmName, privateKeyPath, username);

                // Omarchy 4.6+ installs encrypted: the installed system's first
                // boot stops at the disk unlock prompt, which no SSH wait gets
                // past. The deploy password is the passphrase (see the seed).
                if (CidataSeedBuilder.RequiresEncryption(ctx.GalleryItem.Version))
                {
                    var unlocker = new LuksConsoleUnlocker(_vmConsole, _logger);
                    await unlocker.UnlockAfterInstallAsync(
                        ctx.Plan.VmName, SeedPassword(ctx.GalleryItem), UnlockTimeout, ctx.CancellationToken);
                }

                const int maxAttempts = 4; // 4 × 10 min covers a full cold-mirror package download on a reasonably fast link
                for (int attempt = 1; ; attempt++)
                {
                    ctx.Progress.Report(CreateVMProgressInfo.ForPhase(VmDeploymentPhase.PostBoot, VmDeploymentSubStep.WaitForSsh));
                    try
                    {
                        await shell.WaitForReadyAsync(ctx.CancellationToken);
                        _logger.LogInformation("Omarchy installation finished on VM {VMName} — installed system reachable over SSH", ctx.Plan.VmName);
                        break;
                    }
                    catch (TimeoutException) when (attempt < maxAttempts)
                    {
                        _logger.LogInformation(
                            "Installed system on VM {VMName} not reachable yet (attempt {Attempt}/{MaxAttempts}) — installer still working",
                            ctx.Plan.VmName, attempt, maxAttempts);
                    }
                }

                await _postBootService.RunLinuxPostBootAsync(
                    shell, ctx.Plan, ctx.GalleryItem, ctx.Customizations, ctx.Progress, ctx.CancellationToken);

                if (ArmsEnhancedSession(ctx.GalleryItem, ctx.Customizations))
                {
                    // Its own card: the save and resume takes seconds, and
                    // without a report the Restore SSH card stays active.
                    ctx.Progress.Report(CreateVMProgressInfo.ForPhase(
                        VmDeploymentPhase.PostBoot, VmDeploymentSubStep.ArmEnhancedSession));
                    await ArmEnhancedSessionAsync(ctx.Plan.VmName, ctx.CancellationToken);
                }
            }
            finally
            {
                // The seed is consumed at live-boot start (files are copied off,
                // then the volume unmounted), so it can be detached any time
                // after the VM has booted once.
                try
                {
                    if (File.Exists(cidataIsoPath))
                    {
                        await _bootManager.RemoveBootDvd(ctx.Plan, cidataIsoPath, ctx.CancellationToken);
                        File.Delete(cidataIsoPath);
                        _logger.LogInformation("Cleaned up cidata seed ISO for VM {VMName}", ctx.Plan.VmName);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to clean up cidata seed ISO for VM {VMName}", ctx.Plan.VmName);
                }
            }
        }

        /// <summary>
        /// Makes Hyper-V notice the RDP server the pipeline just installed.
        /// The seed no longer holds vsock:3389 in the live installer (that made
        /// an open vmconnect offer Enhanced Session during the install), so
        /// vmms saw no listener before the installer's reboot and stopped
        /// looking. A save and resume makes it look again; the guest does not
        /// reboot, so the disk needs no unlock. Best-effort: a VM without
        /// Enhanced Session still works through the basic console.
        /// </summary>
        private async Task ArmEnhancedSessionAsync(string vmName, CancellationToken ct)
        {
            try
            {
                if (await _vmConsole.GetEnhancedSessionStateAsync(vmName, ct) == EnhancedSessionAvailable)
                    return;

                _logger.LogInformation("Saving and resuming VM {VMName} so Hyper-V detects its RDP server for Enhanced Session", vmName);
                await _lifecycleManager.SaveAndResumeVMAsync(vmName, ct);

                var clock = System.Diagnostics.Stopwatch.StartNew();
                ushort? state = null;
                while (clock.Elapsed < EnhancedSessionWait)
                {
                    state = await _vmConsole.GetEnhancedSessionStateAsync(vmName, ct);
                    if (state == EnhancedSessionAvailable)
                    {
                        _logger.LogInformation("Enhanced Session available on VM {VMName} after {Seconds:F0}s", vmName, clock.Elapsed.TotalSeconds);
                        return;
                    }
                    await Task.Delay(EnhancedSessionPoll, ct);
                }
                _logger.LogWarning(
                    "Enhanced Session not available on VM {VMName} after resuming it (EnhancedSessionModeState {State}); vmconnect falls back to the basic console",
                    vmName, state);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Could not arm Enhanced Session on VM {VMName}", vmName);
            }
        }

        private const ushort EnhancedSessionAvailable = 2;
        internal TimeSpan EnhancedSessionWait { get; init; } = TimeSpan.FromSeconds(60);
        internal TimeSpan EnhancedSessionPoll { get; init; } = TimeSpan.FromSeconds(2);

        /// <summary>
        /// How long the unlocker waits for the installer's reboot. The 4.6 ISO
        /// installs offline in under a minute; online installs downloading
        /// every package take far longer, as the SSH wait below allows.
        /// </summary>
        private static readonly TimeSpan UnlockTimeout = TimeSpan.FromMinutes(45);

        /// <summary>The deploy password: the user's, sudo's and the disk's (4.6+).</summary>
        private static string SeedPassword(GalleryItem item) => item.InitialPassword ?? "omarchy";

        private async Task RunWindowsPostBootAsync(VmCreationContext ctx)
        {
            var shell = _guestShellFactory.CreateForWindows(
                ctx.Plan.VmName,
                ctx.GalleryItem.InitialUsername ?? "flare",
                ctx.GalleryItem.InitialPassword ?? "flare");

            ctx.Progress.Report(CreateVMProgressInfo.ForPhase(VmDeploymentPhase.PostBoot, VmDeploymentSubStep.WaitForSsh));
            await shell.WaitForReadyAsync(ctx.CancellationToken);

            await _postBootService.RunWindowsPostBootAsync(
                shell, ctx.Plan, ctx.GalleryItem, ctx.Customizations, ctx.Progress, ctx.CancellationToken);
        }
    }
}
