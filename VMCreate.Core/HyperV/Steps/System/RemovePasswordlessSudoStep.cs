using Microsoft.Extensions.Logging;
using System.Threading;
using System.Threading.Tasks;

namespace VMCreate
{
    /// <summary>
    /// Deletes the temporary NOPASSWD sudoers drop-in installed by
    /// <see cref="EnablePasswordlessSudoStep"/> (order 45) so the guest is
    /// left with its stock passworded sudo policy once provisioning is done.
    /// Order 880 keeps the drop-in alive for every provisioning step and the
    /// automation-user teardown (850), while still running inside the SSH
    /// window before DisableSshStep (900).
    /// <para>
    /// Omarchy's bar shows a red warning while passwordless sudo is active,
    /// but checks only when its shell starts and when asked to refresh. The
    /// desktop starts (order 239) while the drop-in still exists, so after
    /// removing it the step asks the shell to look again; otherwise the
    /// warning stays until the next login although sudo asks for a password.
    /// </para>
    /// </summary>
    public class RemovePasswordlessSudoStep : ICustomizationStep, IStepDisplayInfo
    {
        public string Name => "Remove passwordless sudo drop-in";
        public CustomizationPhase Phase => CustomizationPhase.PostBoot;
        public StepPlatform Platform => StepPlatform.Linux;
        public int Order => 880;
        public string? ProgressPhaseId => null;

        public string DeployTitle => "Remove Passwordless Sudo";
        public string DeployDescription => "Removing the temporary NOPASSWD sudo drop-in";
        public string DeployIconName => "Key24";

        public bool IsApplicable(GalleryItem? item, VmCustomizations? customizations)
            => item != null && item.HasTag(EnablePasswordlessSudoStep.OmarchyTag);

        /// <summary>
        /// Asks a running Omarchy shell to re-check its indicators. Runs as the
        /// desktop user (the automation user is gone by order 850), so the
        /// shell's IPC socket under XDG_RUNTIME_DIR is reachable.
        /// <para>
        /// omarchy-shell needs OMARCHY_PATH, which a non-interactive ssh
        /// session does not have on 4.6 (Omarchy moved to /usr/share/omarchy).
        /// Without it the call gives up, and <c>-q</c> reports success anyway,
        /// so this sets the path and calls without <c>-q</c> to see failures.
        /// </para>
        /// </summary>
        internal const string RefreshIndicatorsCommand =
            "if command -v omarchy-shell >/dev/null 2>&1; then "
            + "if [ -z \"${OMARCHY_PATH:-}\" ]; then "
            + "for p in /usr/share/omarchy \"$HOME/.local/share/omarchy\"; do "
            + "[ -f \"$p/shell/shell.qml\" ] && export OMARCHY_PATH=\"$p\" && break; done; fi; "
            + "XDG_RUNTIME_DIR=/run/user/$(id -u) omarchy-shell omarchy.indicators refresh >/dev/null 2>&1 "
            + "&& echo REFRESHED || echo NOT_REFRESHED; fi; true";

        public async Task ExecuteAsync(
            IGuestShell shell, GalleryItem item, VmCustomizations customizations,
            ILogger logger, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();

            // Best-effort: a leftover drop-in weakens sudo but never breaks
            // the deployment, and the user can remove it manually. No
            // password needed — the drop-in itself grants NOPASSWD sudo.
            string result = await shell.RunCommandAsync(
                $"sudo -n rm -f {EnablePasswordlessSudoStep.DropInPath} && echo REMOVED || echo LEFT", ct);

            if (result.Contains("REMOVED"))
            {
                logger.LogInformation("Removed NOPASSWD sudo drop-in on VM {VMName} — stock passworded sudo policy restored.", shell.VmName);

                string refresh = await shell.RunCommandAsync(RefreshIndicatorsCommand, ct);
                if (refresh.Contains("NOT_REFRESHED"))
                    logger.LogWarning("Could not refresh the Omarchy bar on VM {VMName}; its passwordless-sudo warning stays until the next login.", shell.VmName);
                else if (refresh.Contains("REFRESHED"))
                    logger.LogInformation("Refreshed the Omarchy bar indicators on VM {VMName}.", shell.VmName);
            }
            else
                logger.LogWarning("Could not remove the NOPASSWD sudo drop-in on VM {VMName}; remove {DropInPath} manually.", shell.VmName, EnablePasswordlessSudoStep.DropInPath);
        }
    }
}
