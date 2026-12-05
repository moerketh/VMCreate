using Microsoft.Extensions.Logging;
using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace VMCreate
{
    /// <summary>
    /// Types the disk passphrase at the first boot of an encrypted Omarchy
    /// (4.6+) install, so an unattended deploy gets past the unlock prompt.
    /// <para>
    /// Observed on 4.6.0-rc3 under Hyper-V: the installer reboots by itself
    /// (the VM's on-time drops to zero); about three seconds later the unlock
    /// prompt is on screen and the screen then stays still, with no heartbeat
    /// because the initramfs has no integration services. Once the right
    /// passphrase is in, the real system boots and the heartbeat turns OK.
    /// </para>
    /// <para>
    /// So the unlocker waits for that reboot, then for a still screen without
    /// heartbeat, types the passphrase and Enter, and treats a heartbeat as
    /// success. Typing during the boot menu instead would only stop its
    /// timeout; a wrong or swallowed attempt shows the prompt again, so after
    /// a quiet period it types again, a few times at most. Later steps turn
    /// on Omarchy's own passwordless login, so this is needed once.
    /// </para>
    /// </summary>
    public sealed class LuksConsoleUnlocker
    {
        internal const int MaxAttempts = 5;

        private readonly IVmConsole _console;
        private readonly ILogger _logger;

        public LuksConsoleUnlocker(IVmConsole console, ILogger logger)
        {
            _console = console ?? throw new ArgumentNullException(nameof(console));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        }

        /// <summary>Between samples.</summary>
        internal TimeSpan SampleInterval { get; init; } = TimeSpan.FromSeconds(2);

        /// <summary>Identical consecutive samples that make a still screen (the prompt).</summary>
        internal int StillSamples { get; init; } = 3;

        /// <summary>How long a typed attempt gets to bring up the heartbeat before trying again.</summary>
        internal TimeSpan RetryAfter { get; init; } = TimeSpan.FromSeconds(25);

        /// <summary>
        /// A heartbeat this steady after the reboot, with nothing typed, means
        /// the system booted without asking (an unencrypted install).
        /// </summary>
        internal TimeSpan BootedWithoutPrompt { get; init; } = TimeSpan.FromSeconds(60);

        /// <summary>
        /// Waits for the installer's reboot and unlocks the disk. Returns true
        /// once the unlocked system reports a heartbeat; false when it gives
        /// up (timeout or too many attempts), leaving the caller's own wait for
        /// SSH to report the failure.
        /// </summary>
        public async Task<bool> UnlockAfterInstallAsync(string vmName, string passphrase, TimeSpan timeout, CancellationToken ct)
        {
            var clock = Stopwatch.StartNew();
            ulong? lastOnTime = null;
            bool rebooted = false;
            string? lastScreen = null;
            int still = 0;
            int attempts = 0;
            TimeSpan? typedAt = null;
            TimeSpan? heartbeatSince = null;

            while (clock.Elapsed < timeout)
            {
                await Task.Delay(SampleInterval, ct);
                var sample = await _console.SampleAsync(vmName, ct);
                if (sample == null)
                    continue;

                if (lastOnTime is { } previous && sample.OnTimeMs < previous)
                {
                    // A (re)boot: the installer finishing, or the guest
                    // restarting after a failed unlock. Either way a new
                    // prompt is coming.
                    if (!rebooted)
                        _logger.LogInformation("Omarchy installer on VM {VMName} rebooted into the installed system; waiting for the disk unlock prompt", vmName);
                    rebooted = true;
                    typedAt = null;
                    heartbeatSince = null;
                    still = 0;
                }
                lastOnTime = sample.OnTimeMs;
                if (!rebooted)
                    continue;

                if (sample.HeartbeatOk && typedAt != null)
                {
                    _logger.LogInformation("Disk unlocked on VM {VMName} (attempt {Attempt}); the installed system is booting", vmName, attempts);
                    return true;
                }

                heartbeatSince = sample.HeartbeatOk ? heartbeatSince ?? clock.Elapsed : null;
                if (heartbeatSince is { } since && clock.Elapsed - since >= BootedWithoutPrompt)
                {
                    _logger.LogInformation("VM {VMName} booted without a disk unlock prompt", vmName);
                    return true;
                }

                still = sample.ScreenHash == lastScreen ? still + 1 : 1;
                lastScreen = sample.ScreenHash;

                bool waitingOnAttempt = typedAt is { } at && clock.Elapsed - at < RetryAfter;
                if (sample.HeartbeatOk || still < StillSamples || waitingOnAttempt)
                    continue;

                if (attempts == MaxAttempts)
                {
                    _logger.LogWarning("Gave up unlocking the disk on VM {VMName} after {Attempts} attempts", vmName, attempts);
                    return false;
                }

                attempts++;
                _logger.LogInformation("Typing the disk passphrase on VM {VMName}'s console (attempt {Attempt}/{Max})", vmName, attempts, MaxAttempts);
                await _console.TypeLineAsync(vmName, passphrase, ct);
                typedAt = clock.Elapsed;
                still = 0;
            }

            _logger.LogWarning("Timed out waiting to unlock the disk on VM {VMName} after {Minutes:F0} minutes", vmName, timeout.TotalMinutes);
            return false;
        }
    }
}
