using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace VMCreate
{
    /// <summary>
    /// Brings a pacman guest (Omarchy, BlackArch, Arch) up to date before any
    /// other step installs packages, and shows the progress while it does.
    /// <para>
    /// A fresh Omarchy install has no package databases (OpenVPN's
    /// <c>pacman -S</c> failed with "target not found"), and a month-old ISO
    /// is hundreds of packages and gigabytes behind. The upgrade cannot be
    /// skipped: installing single packages against refreshed databases is a
    /// partial upgrade, and today's freerdp needs OpenSSL 4 where the ISO
    /// ships OpenSSL 3. It used to happen silently inside the wayrdp install,
    /// which then looked hung for many minutes.
    /// </para>
    /// <para>
    /// The guest script syncs the databases, prints the plan, and starts
    /// <c>pacman -Su</c> detached from the SSH session; the step polls the
    /// download (pacman's cache growth) and the installs (pacman.log) and
    /// reports both through <see cref="IStepProgress"/>. Later steps keep
    /// their own <c>-Syu</c>, which now finishes in seconds.
    /// </para>
    /// <para>
    /// Post-boot only: the ISO stage's chroot shell cannot host a background
    /// transaction that outlives the command.
    /// </para>
    /// </summary>
    public class UpdateSystemPackagesStep : IProgressReportingStep, IStepDisplayInfo
    {
        /// <summary>After the sudo bootstrap (45) and guest-tools removal (50), before every package install.</summary>
        public const int StepOrder = 60;

        internal static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);
        internal static readonly TimeSpan LogInterval = TimeSpan.FromSeconds(30);
        internal static readonly TimeSpan MaxDuration = TimeSpan.FromMinutes(90);
        /// <summary>Consecutive failed polls (SSH errors) before the step gives up.</summary>
        internal const int MaxPollFailures = 12;

        /// <summary>Delay between polls; tests shorten it.</summary>
        internal TimeSpan PollDelay { get; init; } = PollInterval;

        public string Name => "Update System Packages";
        public CustomizationPhase Phase => CustomizationPhase.PostBoot;
        public StepPlatform Platform => StepPlatform.Linux;
        public int Order => StepOrder;
        public string? ProgressPhaseId => "Sub_UpdateSystemPackages";

        public string DeployTitle => "Update system packages";
        public string DeployDescription => "Bringing the guest's packages up to date (pacman -Syu) before installing anything";
        public string DeployIconName => "ArrowSync24";

        public bool IsApplicable(GalleryItem? item, VmCustomizations? customizations)
            => item?.LinuxDistro == LinuxDistro.Arch;

        public Task ExecuteAsync(IGuestShell shell, GalleryItem item, VmCustomizations customizations, ILogger logger, CancellationToken ct)
            => ExecuteAsync(shell, item, customizations, logger, NullStepProgress.Instance, ct);

        public async Task ExecuteAsync(IGuestShell shell, GalleryItem item, VmCustomizations customizations, ILogger logger, IStepProgress progress, CancellationToken ct)
        {
            string id = Guid.NewGuid().ToString("N");
            string script = $"/tmp/update_system_packages_{id}.sh";
            string stateDir = $"/tmp/system-update-{id}";
            string run = $"sudo bash {script}";

            progress.Report("Syncing package databases", 0);
            logger.LogInformation("Updating system packages on VM {VMName} (syncing package databases)", shell.VmName);

            await shell.CopyContentAsync(ScriptResourceLoader.Load("update_system_packages.sh"), script, ct);
            try
            {
                string startOutput = await shell.RunCommandAsync(
                    $"sudo chown root:root {script} && sudo chmod 0700 {script} && {run} start {stateDir}",
                    TimeSpan.FromMinutes(10), ct);

                if (startOutput.Contains("SYSTEM_UPDATE_SKIP", StringComparison.Ordinal))
                {
                    logger.LogWarning("System package update skipped on VM {VMName}: {Output}", shell.VmName, startOutput.Trim());
                    progress.Report("Skipped (no pacman on this guest)", 100);
                    return;
                }

                var plan = ParsePlan(startOutput) ?? throw new InvalidOperationException(
                    $"System package update on VM {shell.VmName} printed no SYSTEM_UPDATE_PLAN line: {startOutput.Trim()}");
                foreach (var line in startOutput.Split('\n'))
                {
                    if (line.TrimStart().StartsWith("WARNING:", StringComparison.Ordinal))
                        logger.LogWarning("System package update on VM {VMName}: {Line}", shell.VmName, line.Trim());
                }

                if (plan.Packages == 0)
                {
                    logger.LogInformation("System packages on VM {VMName} are up to date.", shell.VmName);
                    progress.Report("Already up to date", 100);
                    return;
                }

                logger.LogInformation(
                    "Updating {Packages} packages on VM {VMName} ({Size} to download)",
                    plan.Packages, shell.VmName, FormatBytes(plan.DownloadBytes));
                progress.Report(Describe(plan, null), 0);

                await PollUntilDoneAsync(shell, run, stateDir, plan, logger, progress, ct);
            }
            finally
            {
                // Best-effort: never mask the step's own outcome.
                try
                {
                    await shell.RunCommandAsync($"{run} cleanup {stateDir} >/dev/null 2>&1; sudo rm -f {script}; true", CancellationToken.None);
                }
                catch (Exception ex)
                {
                    logger.LogDebug(ex, "System package update cleanup failed on VM {VMName}", shell.VmName);
                }
            }
        }

        private async Task PollUntilDoneAsync(
            IGuestShell shell, string run, string stateDir, UpdatePlan plan,
            ILogger logger, IStepProgress progress, CancellationToken ct)
        {
            var clock = Stopwatch.StartNew();
            var lastLog = TimeSpan.Zero;
            bool loggedInstalling = false;
            int failures = 0;

            while (true)
            {
                await Task.Delay(PollDelay, ct);
                if (clock.Elapsed > MaxDuration)
                {
                    throw new TimeoutException(
                        $"System package update on VM {shell.VmName} did not finish within {MaxDuration.TotalMinutes:F0} minutes.");
                }

                string output;
                try
                {
                    output = await shell.RunCommandAsync($"{run} poll {stateDir}", TimeSpan.FromMinutes(2), ct);
                    failures = 0;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (++failures < MaxPollFailures)
                {
                    logger.LogWarning("Polling the system package update on VM {VMName} failed ({Failures}/{Max}): {Error}",
                        shell.VmName, failures, MaxPollFailures, ex.Message);
                    continue;
                }

                var poll = ParsePoll(output);
                if (poll == null)
                {
                    logger.LogWarning("System package update poll on VM {VMName} printed no SYSTEM_UPDATE_POLL line: {Output}",
                        shell.VmName, output.Trim());
                    continue;
                }

                progress.Report(Describe(plan, poll), Percent(plan, poll));

                if (poll.Done)
                {
                    if (poll.ExitCode != 0)
                    {
                        throw new InvalidOperationException(
                            $"System package update on VM {shell.VmName} failed (pacman exit {poll.ExitCode}): {output.Trim()}");
                    }
                    logger.LogInformation("Updated {Packages} packages on VM {VMName} in {Elapsed:mm\\:ss}.",
                        plan.Packages, shell.VmName, clock.Elapsed);
                    progress.Report($"Updated {plan.Packages} packages in {clock.Elapsed:mm\\:ss}", 100);
                    return;
                }

                bool installing = poll.Installed > 0;
                if (clock.Elapsed - lastLog >= LogInterval || (installing && !loggedInstalling))
                {
                    lastLog = clock.Elapsed;
                    loggedInstalling |= installing;
                    logger.LogInformation("System package update on VM {VMName}: {Detail}", shell.VmName, Describe(plan, poll));
                }
            }
        }

        internal sealed record UpdatePlan(int Packages, long DownloadBytes);

        internal sealed record UpdatePoll(bool Done, int? ExitCode, long DownloadedBytes, int Installed);

        internal static UpdatePlan? ParsePlan(string output)
        {
            var f = LastContractLine(output, "SYSTEM_UPDATE_PLAN");
            if (f == null) return null;
            return new UpdatePlan(ParseInt(f, "packages"), ParseLong(f, "download_bytes"));
        }

        internal static UpdatePoll? ParsePoll(string output)
        {
            var f = LastContractLine(output, "SYSTEM_UPDATE_POLL");
            if (f == null) return null;
            bool done = f.TryGetValue("state", out var state) && state == "done";
            int? exit = f.TryGetValue("exit", out var e) && int.TryParse(e, NumberStyles.Integer, CultureInfo.InvariantCulture, out int rc) ? rc : null;
            return new UpdatePoll(done, exit, ParseLong(f, "downloaded_bytes"), ParseInt(f, "installed"));
        }

        /// <summary>The card and log text: downloading, then installing.</summary>
        internal static string Describe(UpdatePlan plan, UpdatePoll? poll)
        {
            if (poll == null || (poll.Installed == 0 && !poll.Done))
            {
                if (plan.DownloadBytes <= 0)
                    return $"Updating {plan.Packages} packages";
                long downloaded = Math.Min(poll?.DownloadedBytes ?? 0, plan.DownloadBytes);
                return $"Downloading {FormatBytes(downloaded)} of {FormatBytes(plan.DownloadBytes)} ({plan.Packages} packages)";
            }
            int installed = Math.Min(poll.Installed, plan.Packages);
            return $"Installing {installed} of {plan.Packages} packages";
        }

        /// <summary>Downloading is the first 60%, installing the last 40%.</summary>
        internal static int Percent(UpdatePlan plan, UpdatePoll poll)
        {
            if (poll.Done) return 100;
            double download = plan.DownloadBytes > 0
                ? Math.Min(1.0, (double)poll.DownloadedBytes / plan.DownloadBytes)
                : 1.0;
            if (poll.Installed > 0) download = 1.0;
            double install = plan.Packages > 0 ? Math.Min(1.0, (double)poll.Installed / plan.Packages) : 0;
            return (int)Math.Round(download * 60 + install * 40);
        }

        internal static string FormatBytes(long bytes)
        {
            const double MB = 1024 * 1024, GB = MB * 1024;
            return bytes >= GB
                ? (bytes / GB).ToString("0.0", CultureInfo.InvariantCulture) + " GB"
                : (bytes / MB).ToString("0", CultureInfo.InvariantCulture) + " MB";
        }

        private static Dictionary<string, string>? LastContractLine(string output, string key)
        {
            string? last = null;
            foreach (var line in output.Split('\n'))
            {
                var trimmed = line.Trim();
                if (trimmed.StartsWith(key + " ", StringComparison.Ordinal))
                    last = trimmed;
            }
            if (last == null) return null;

            var fields = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var token in last.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = token.IndexOf('=');
                if (eq > 0) fields[token[..eq]] = token[(eq + 1)..];
            }
            return fields;
        }

        private static int ParseInt(Dictionary<string, string> f, string key)
            => f.TryGetValue(key, out var v) && int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) ? n : 0;

        private static long ParseLong(Dictionary<string, string> f, string key)
            => f.TryGetValue(key, out var v) && long.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out long n) ? n : 0;

        private sealed class NullStepProgress : IStepProgress
        {
            public static readonly NullStepProgress Instance = new();
            public void Report(string detail, int percent) { }
        }
    }
}
