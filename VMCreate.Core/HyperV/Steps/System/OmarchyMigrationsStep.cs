using Microsoft.Extensions.Logging;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace VMCreate
{
    /// <summary>
    /// Runs Omarchy's pending migrations, which its own <c>omarchy update</c>
    /// runs right after upgrading packages.
    /// <para>
    /// <see cref="UpdateSystemPackagesStep"/> upgrades with pacman directly,
    /// which can move a fresh install to a newer Omarchy (4.5.0 to 4.6.0
    /// added 208 migrations) without running its migrations. Omarchy then
    /// greets the user with a "pending migrations" notification and leaves
    /// the system between versions until someone clicks it.
    /// </para>
    /// <para>
    /// Order 800: after the desktop starts (239), because some migrations talk
    /// to the running shell (<c>omarchy-shell -q shell rescanPlugins</c>
    /// without a fallback), and before the temporary NOPASSWD sudo drop-in is
    /// removed (880), because many migrations call sudo and nobody is there to
    /// type a password. Runs as the deploy user, which is Omarchy's desktop
    /// user and owns the migration state in <c>~/.local/state</c>.
    /// Best-effort: a failed migration stays pending and Omarchy keeps
    /// offering it, which is where the user would have been anyway.
    /// </para>
    /// </summary>
    public class OmarchyMigrationsStep : ICustomizationStep, IStepDisplayInfo
    {
        internal static readonly TimeSpan Timeout = TimeSpan.FromMinutes(30);

        public string Name => "Run Omarchy migrations";
        public CustomizationPhase Phase => CustomizationPhase.PostBoot;
        public StepPlatform Platform => StepPlatform.Linux;
        public int Order => 800;
        public string? ProgressPhaseId => null;

        public string DeployTitle => "Run Omarchy Migrations";
        public string DeployDescription => "Applying the migrations of the Omarchy version the package update installed";
        public string DeployIconName => "ArrowSync24";

        public bool IsApplicable(GalleryItem? item, VmCustomizations? customizations)
            => item != null && item.HasTag(EnablePasswordlessSudoStep.OmarchyTag);

        /// <summary>
        /// Counts, runs and re-counts. omarchy-migrate --pending exits 1 when
        /// nothing is pending, so it is counted through wc. Stdin is closed so a
        /// prompt fails instead of hanging; every exit status is neutralised
        /// because the transport treats a non-zero exit as fatal. LF only,
        /// whatever line endings the checkout gave this file.
        /// </summary>
        internal static readonly string Script = """
            if ! command -v omarchy-migrate >/dev/null 2>&1; then echo "MIGRATIONS_SKIP=no-omarchy-migrate"; exit 0; fi
            export XDG_RUNTIME_DIR="/run/user/$(id -u)"
            before=$(omarchy-migrate --pending 2>/dev/null | grep -c .)
            echo "MIGRATIONS_PENDING=$before"
            if [ "$before" -gt 0 ]; then
                out=$(omarchy-migrate </dev/null 2>&1); rc=$?
                after=$(omarchy-migrate --pending 2>/dev/null | grep -c .)
                echo "MIGRATIONS_EXIT=$rc"
                echo "MIGRATIONS_REMAINING=$after"
                if [ "$rc" -ne 0 ] || [ "$after" -gt 0 ]; then
                    echo "--- omarchy-migrate output (last 30 lines) ---"
                    printf '%s\n' "$out" | tail -n 30
                fi
            fi
            true
            """.ReplaceLineEndings("\n");

        public async Task ExecuteAsync(
            IGuestShell shell, GalleryItem item, VmCustomizations customizations,
            ILogger logger, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();

            string output;
            try
            {
                output = await shell.RunCommandAsync(Script, Timeout, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex,
                    "Running Omarchy migrations failed on VM {VMName}; Omarchy will offer the pending ones after login: {Message}",
                    shell.VmName, ex.Message);
                return;
            }

            if (output.Contains("MIGRATIONS_SKIP", StringComparison.Ordinal))
            {
                logger.LogInformation("No omarchy-migrate on VM {VMName}; skipping migrations.", shell.VmName);
                return;
            }

            int pending = ReadInt(output, "MIGRATIONS_PENDING");
            if (pending <= 0)
            {
                logger.LogInformation("No pending Omarchy migrations on VM {VMName}.", shell.VmName);
                return;
            }

            int exit = ReadInt(output, "MIGRATIONS_EXIT");
            int remaining = ReadInt(output, "MIGRATIONS_REMAINING");
            if (exit == 0 && remaining == 0)
            {
                logger.LogInformation("Ran {Count} pending Omarchy migrations on VM {VMName}.", pending, shell.VmName);
            }
            else
            {
                logger.LogWarning(
                    "Omarchy migrations on VM {VMName} stopped (exit {Exit}); {Remaining} of {Count} remain pending and Omarchy will offer them after login. Output: {Output}",
                    shell.VmName, exit, remaining, pending, output.Trim());
            }
        }

        internal static int ReadInt(string output, string key)
        {
            foreach (var line in output.Split('\n'))
            {
                var trimmed = line.Trim();
                if (trimmed.StartsWith(key + "=", StringComparison.Ordinal)
                    && int.TryParse(trimmed[(key.Length + 1)..], out int value))
                    return value;
            }
            return -1;
        }
    }
}
