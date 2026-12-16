using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using VMCreate.Gallery;

namespace VMCreate.Tests.HyperV.Steps.Security
{
    [TestClass]
    public sealed class DisableDefenderStepTests
    {
        private static readonly GalleryItem Windows11 = new() { Name = "Windows 11 dev environment", IsWindows = true };
        private static readonly GalleryItem Flare = new() { Name = "FLARE VM", IsWindows = true, Tags = new() { "flare-vm" } };
        private static readonly GalleryItem Kali = new() { Name = "Kali" };

        private static VmCustomizations Ticked(bool on) => new()
        {
            DistributionOptions = { new DistributionOptionSelection { Name = "Disable Microsoft Defender", IsEnabled = on } },
        };

        [TestMethod]
        public void IsAnOptionalCheckbox_OffByDefault_ForWindowsOnly()
        {
            var step = new DisableDefenderStep();

            Assert.IsTrue(step.IsOptional);
            Assert.IsFalse(step.DefaultEnabled);
            Assert.AreEqual(StepPlatform.Windows, step.Platform);
            Assert.IsTrue(step.IsVisibleFor(Windows11));
            Assert.IsFalse(step.IsVisibleFor(Kali));
            Assert.IsFalse(step.IsVisibleFor(Flare), "FLARE VM has its own required Defender step");
        }

        [TestMethod]
        public void RunsOnlyWhenTicked()
        {
            var step = new DisableDefenderStep();

            Assert.IsTrue(step.IsApplicable(Windows11, Ticked(true)));
            Assert.IsFalse(step.IsApplicable(Windows11, Ticked(false)));
            Assert.IsFalse(step.IsApplicable(Windows11, new VmCustomizations()));
        }

        [TestMethod]
        public void StabilizationRunsForEveryWindowsItem()
        {
            // The unattend's OOBE and first-logon reboot happen for any
            // Windows image, so the wait is not FLARE-only any more.
            Assert.IsTrue(new FlareVmStabilizationStep().IsVisibleFor(Windows11));
            Assert.IsTrue(new FlareVmStabilizationStep().IsVisibleFor(Flare));
            Assert.IsFalse(new FlareVmStabilizationStep().IsVisibleFor(Kali));
        }

        [TestMethod]
        public async Task Verifier_Passes_WhenTheOfflineChangesStuck()
        {
            var shell = FakeShell(new Dictionary<string, string>
            {
                [".StartType"] = "Disabled",
                [".Status"] = "Stopped",
                ["SmartScreenEnabled"] = "Off",
            }, out var commands);

            await WindowsDefenderVerifier.VerifyDisabledAsync(shell, NullLogger.Instance, CancellationToken.None, TimeSpan.Zero);

            Assert.IsFalse(commands.Exists(c => c.StartsWith("reg add")), "no remediation needed");
        }

        [TestMethod]
        public async Task Verifier_RemediatesLive_AndThrows_WhenDefenderStaysOn()
        {
            var shell = FakeShell(new Dictionary<string, string>
            {
                [".StartType"] = "Automatic",
                [".Status"] = "Running",
                ["SmartScreenEnabled"] = "Off",
            }, out var commands);

            var ex = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
                WindowsDefenderVerifier.VerifyDisabledAsync(shell, NullLogger.Instance, CancellationToken.None, TimeSpan.Zero));

            StringAssert.Contains(ex.Message, "WinDefend");
            Assert.IsTrue(commands.Exists(c => c.Contains("TamperProtection")), "tried the reg.exe remediation");
            Assert.IsTrue(commands.Exists(c => c.StartsWith("gpupdate")));
        }

        private static IGuestShell FakeShell(Dictionary<string, string> answers, out List<string> commands)
        {
            var log = new List<string>();
            commands = log;
            var shell = new Mock<IGuestShell>();
            shell.SetupGet(s => s.VmName).Returns("vm");
            shell.Setup(s => s.RunCommandAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string cmd, CancellationToken _) =>
                {
                    log.Add(cmd);
                    foreach (var (needle, answer) in answers)
                        if (cmd.Contains(needle)) return answer;
                    return string.Empty;
                });
            return shell.Object;
        }
    }
}
