using Microsoft.Extensions.Logging;
using System;
using System.Threading;
using System.Threading.Tasks;
using VMCreate.Cidata;

namespace VMCreate
{
    /// <summary>
    /// Turns on Omarchy's own "Passwordless login" on an encrypted install, so
    /// the VM boots to its desktop without the disk passphrase from now on.
    /// <para>
    /// Omarchy 4.6+ installs only encrypted (LUKS). The first boot's prompt is
    /// answered by <see cref="LuksConsoleUnlocker"/>; this step makes it the
    /// last. It runs Omarchy's <c>omarchy-setup-security-passwordless-login</c>
    /// in "always" mode, the setting Omarchy offers under Setup &gt; Security
    /// for unattended machines: a key file in the boot image unlocks the disk.
    /// The user can turn it off there again. Nothing of VMCreate stays behind.
    /// </para>
    /// <para>
    /// The interactive command asks for confirmation and the passphrase through
    /// gum, so this calls its root entry point (<c>__enable always</c>), which
    /// the interactive path itself runs under sudo with the passphrase on
    /// stdin. The passphrase travels on ssh stdin only, without a newline (the
    /// script reads stdin to EOF and uses all of it), never on a command line.
    /// </para>
    /// <para>
    /// Order 46: right after the passwordless-sudo bootstrap (45) and before
    /// anything that could reboot the guest. It skips an unencrypted root (4.5
    /// and older) and an Omarchy without the command. A failure is a warning:
    /// the VM works, but asks for the passphrase at every boot.
    /// </para>
    /// </summary>
    public class OmarchyPasswordlessBootStep : ICustomizationStep, IStepDisplayInfo
    {
        internal const string Command = "omarchy-setup-security-passwordless-login";

        internal static readonly string ProbeScript =
            $"if ! command -v {Command} >/dev/null 2>&1; then echo PASSWORDLESS_BOOT=nocommand; " +
            "elif ! lsblk -nsrpo TYPE \"$(findmnt -no SOURCE / | sed 's/\\[.*//')\" 2>/dev/null | grep -qx crypt; then echo PASSWORDLESS_BOOT=unencrypted; " +
            $"elif sudo -n {Command} --active >/dev/null 2>&1; then echo PASSWORDLESS_BOOT=active; " +
            "else echo PASSWORDLESS_BOOT=inactive; fi";

        internal const string EnableCommand =
            $"sudo -n {Command} __enable always >/dev/null 2>&1; echo PASSWORDLESS_BOOT_EXIT=$?; " +
            $"sudo -n {Command} --active >/dev/null 2>&1 && echo PASSWORDLESS_BOOT=active || echo PASSWORDLESS_BOOT=inactive";

        public string Name => "Enable Omarchy passwordless boot";
        public CustomizationPhase Phase => CustomizationPhase.PostBoot;
        public StepPlatform Platform => StepPlatform.Linux;
        public int Order => 46;
        public string? ProgressPhaseId => null;

        public string DeployTitle => "Passwordless Boot";
        public string DeployDescription => "Letting the encrypted disk unlock at boot without the passphrase";
        public string DeployIconName => "LockOpen24";

        public bool IsApplicable(GalleryItem? item, VmCustomizations? customizations)
            => item != null && item.HasTag(EnablePasswordlessSudoStep.OmarchyTag)
               && CidataSeedBuilder.RequiresEncryption(item.Version);

        public async Task ExecuteAsync(
            IGuestShell shell, GalleryItem item, VmCustomizations customizations,
            ILogger logger, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();

            string probe = State(await shell.RunCommandAsync(ProbeScript, ct));
            switch (probe)
            {
                case "active":
                    logger.LogInformation("Passwordless boot is already on for VM {VMName}", shell.VmName);
                    return;
                case "nocommand":
                    logger.LogInformation("Skipping passwordless boot on VM {VMName}: this Omarchy has no {Command}", shell.VmName, Command);
                    return;
                case "unencrypted":
                    logger.LogInformation("Skipping passwordless boot on VM {VMName}: the root disk is not encrypted", shell.VmName);
                    return;
            }

            string passphrase = item.InitialPassword ?? "omarchy";
            logger.LogInformation("Enabling Omarchy passwordless boot on VM {VMName} (passphrase on ssh stdin only)", shell.VmName);
            string result = await shell.RunCommandWithStdinAsync(EnableCommand, passphrase, ct);

            if (State(result) == "active")
            {
                logger.LogInformation("Passwordless boot enabled on VM {VMName}: the disk unlocks at boot without the passphrase", shell.VmName);
                return;
            }

            logger.LogWarning(
                "Could not enable passwordless boot on VM {VMName} ({Result}); the VM will ask for the disk passphrase at every boot. " +
                "Turn it on in Omarchy under Setup > Security > Passwordless Login.",
                shell.VmName, result.Trim());
        }

        private static string State(string output)
        {
            foreach (string line in output.Split('\n'))
            {
                string trimmed = line.Trim();
                if (trimmed.StartsWith("PASSWORDLESS_BOOT=", StringComparison.Ordinal))
                    return trimmed["PASSWORDLESS_BOOT=".Length..];
            }
            return "unknown";
        }
    }
}
