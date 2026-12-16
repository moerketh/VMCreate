using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace VMCreate
{
    /// <summary>
    /// Confirms on the live guest, over PowerShell Direct, that Microsoft
    /// Defender is off after the offline registry changes made before first
    /// boot, and remediates when it is not. Shared by FLARE VM's required step
    /// and the optional "Disable Microsoft Defender" step for other Windows
    /// images.
    /// </summary>
    public static class WindowsDefenderVerifier
    {
        /// <summary>
        /// Verifies (and remediates if needed) that Defender is disabled. The
        /// Microsoft dev VHDX uses kernel-protected keys that cannot always be
        /// written offline, so this falls back to live remediation via reg.exe
        /// (which bypasses the PowerShell registry provider) and gpupdate.
        /// </summary>
        /// <param name="settleDelay">
        /// Wait before the first check so Windows can finish starting services
        /// after first boot. Tests pass <see cref="TimeSpan.Zero"/>.
        /// </param>
        /// <exception cref="InvalidOperationException">Defender is still on after remediation.</exception>
        public static async Task VerifyDisabledAsync(
            IGuestShell shell, ILogger logger, CancellationToken ct, TimeSpan? settleDelay = null)
        {
            await Task.Delay(settleDelay ?? TimeSpan.FromSeconds(10), ct);

            var errors = new List<string>();

            // ── 1. Is the Defender service disabled and stopped? ──
            string? startType = (await shell.RunCommandAsync(
                "(Get-Service WinDefend -ErrorAction SilentlyContinue).StartType", ct))?.Trim();
            logger.LogInformation("WinDefend start type on VM {VMName}: {StartType}", shell.VmName, startType);
            string? status = (await shell.RunCommandAsync(
                "(Get-Service WinDefend -ErrorAction SilentlyContinue).Status", ct))?.Trim();
            logger.LogInformation("WinDefend service status on VM {VMName}: {Status}", shell.VmName, status);

            if (IsDisabled(startType) && IsStopped(status))
            {
                logger.LogInformation("WinDefend service is disabled/stopped — offline registry modification succeeded.");
            }
            else
            {
                // ── 2. Remediation: the service is still on — disable it live ──
                logger.LogWarning("WinDefend is not disabled ({StartType}/{Status}). Attempting live remediation...",
                    startType, status);

                await shell.RunCommandAsync("Stop-Service WinDefend -Force -ErrorAction SilentlyContinue; Set-Service WinDefend -StartupType Disabled -ErrorAction SilentlyContinue", ct);

                // reg.exe bypasses the kernel protection the PowerShell provider hits
                await shell.RunCommandAsync(
                    "reg add 'HKLM\\SOFTWARE\\Microsoft\\Windows Defender\\Features' /v TamperProtection /t REG_DWORD /d 0 /f", ct);
                await shell.RunCommandAsync(
                    "reg add 'HKLM\\SOFTWARE\\Microsoft\\Windows Defender\\Features' /v DisableAntiVirus /t REG_DWORD /d 1 /f", ct);
                await shell.RunCommandAsync(
                    "reg add 'HKLM\\SOFTWARE\\Microsoft\\Windows Defender\\Features' /v DisableAntiSpyware /t REG_DWORD /d 1 /f", ct);
                await shell.RunCommandAsync(
                    "reg add 'HKLM\\SOFTWARE\\Microsoft\\Windows Defender\\Real-Time Protection' /v DisableRealtimeMonitoring /t REG_DWORD /d 1 /f", ct);
                await shell.RunCommandAsync(
                    "reg add 'HKLM\\SOFTWARE\\Microsoft\\Windows Defender\\Real-Time Protection' /v DisableBehaviorMonitoring /t REG_DWORD /d 1 /f", ct);
                await shell.RunCommandAsync(
                    "reg add 'HKLM\\SOFTWARE\\Microsoft\\Windows Defender\\Real-Time Protection' /v DisableOnAccessProtection /t REG_DWORD /d 1 /f", ct);

                // Apply the policy keys set offline
                await shell.RunCommandAsync("gpupdate /force /wait:30 2>$null", ct);

                await Task.Delay(settleDelay.HasValue ? settleDelay.Value : TimeSpan.FromSeconds(5), ct);

                string? startTypeAfter = (await shell.RunCommandAsync(
                    "(Get-Service WinDefend -ErrorAction SilentlyContinue).StartType", ct))?.Trim();
                string? statusAfter = (await shell.RunCommandAsync(
                    "(Get-Service WinDefend -ErrorAction SilentlyContinue).Status", ct))?.Trim();

                if (!IsDisabled(startTypeAfter))
                    errors.Add($"WinDefend start type is {startTypeAfter} after remediation (expected Disabled/4)");
                if (!IsStopped(statusAfter))
                    errors.Add($"WinDefend status is {statusAfter} after remediation (expected Stopped/1)");
            }

            // ── 3. SmartScreen ──
            await VerifySmartScreenAsync(shell, logger, errors, ct);

            if (errors.Count > 0)
            {
                string errorMessage = $"Windows Defender was not fully disabled on VM {shell.VmName}:\n" +
                    string.Join("\n", errors.Select(e => $"  - {e}"));
                logger.LogError(errorMessage);
                throw new InvalidOperationException(errorMessage);
            }

            logger.LogInformation("Windows Defender is disabled on VM {VMName}", shell.VmName);
        }

        /// <summary>Stops and disables a service unless it is disabled already.</summary>
        public static async Task EnsureServiceDisabledAsync(IGuestShell shell, string serviceName, ILogger logger, CancellationToken ct)
        {
            string? startType = (await shell.RunCommandAsync(
                $"(Get-Service {serviceName} -ErrorAction SilentlyContinue).StartType", ct))?.Trim();
            if (IsDisabled(startType))
            {
                logger.LogInformation("{Service} is already disabled.", serviceName);
                return;
            }

            logger.LogWarning("{Service} start type is {StartType} (expected Disabled/4). Disabling live...",
                serviceName, startType);
            await shell.RunCommandAsync(
                $"Stop-Service {serviceName} -Force -ErrorAction SilentlyContinue; Set-Service {serviceName} -StartupType Disabled -ErrorAction SilentlyContinue", ct);
        }

        private static async Task VerifySmartScreenAsync(IGuestShell shell, ILogger logger, List<string> errors, CancellationToken ct)
        {
            string? value = (await shell.RunCommandAsync(
                "(Get-ItemProperty -Path 'HKLM:\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Explorer' -Name 'SmartScreenEnabled' -ErrorAction SilentlyContinue).SmartScreenEnabled", ct))?.Trim();
            logger.LogInformation("SmartScreenEnabled value on VM {VMName}: {Value}", shell.VmName, value);
            if (!string.Equals(value, "Off", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(value))
                errors.Add($"SmartScreen is {value} (expected Off)");
        }

        private static bool IsDisabled(string? startType)
            => string.Equals(startType, "Disabled", StringComparison.OrdinalIgnoreCase) || startType == "4";

        private static bool IsStopped(string? status)
            => string.Equals(status, "Stopped", StringComparison.OrdinalIgnoreCase) || status == "1";
    }
}
