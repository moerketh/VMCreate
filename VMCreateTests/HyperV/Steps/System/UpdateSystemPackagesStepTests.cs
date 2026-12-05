using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using VMCreate;

namespace VMCreate.Tests.HyperV.Steps
{
    /// <summary>
    /// Tests for <see cref="UpdateSystemPackagesStep"/>: the visible full
    /// upgrade of pacman guests that runs before any package install.
    /// </summary>
    [TestClass]
    public sealed class UpdateSystemPackagesStepTests
    {
        private const long GB = 1024L * 1024 * 1024;

        private sealed class RecordingProgress : IStepProgress
        {
            public List<(string Detail, int Percent)> Reports { get; } = new();
            public void Report(string detail, int percent) => Reports.Add((detail, percent));
        }

        private static UpdateSystemPackagesStep FastStep() => new() { PollDelay = TimeSpan.FromMilliseconds(1) };

        private static GalleryItem ArchItem() => new() { Name = "Omarchy", LinuxDistro = LinuxDistro.Arch };

        /// <summary>
        /// A shell that answers `start` with <paramref name="startOutput"/>
        /// and each `poll` with the next of <paramref name="polls"/>.
        /// </summary>
        private static (Mock<IGuestShell> Shell, List<string> Commands) ScriptedShell(string startOutput, params string[] polls)
        {
            var commands = new List<string>();
            var queue = new Queue<string>(polls);
            var shell = new Mock<IGuestShell>();
            shell.Setup(s => s.VmName).Returns("TestVM");
            shell.Setup(s => s.CopyContentAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                 .Returns(Task.CompletedTask);
            shell.Setup(s => s.RunCommandAsync(It.IsAny<string>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
                 .ReturnsAsync((string cmd, TimeSpan _, CancellationToken _) =>
                 {
                     commands.Add(cmd);
                     if (cmd.Contains(" start ")) return startOutput;
                     if (cmd.Contains(" poll ")) return queue.Dequeue();
                     return "";
                 });
            shell.Setup(s => s.RunCommandAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                 .ReturnsAsync((string cmd, CancellationToken _) => { commands.Add(cmd); return ""; });
            return (shell, commands);
        }

        [TestMethod]
        public void Metadata_RunsEarlyPostBootOnLinux()
        {
            var step = new UpdateSystemPackagesStep();
            Assert.AreEqual(StepPlatform.Linux, step.Platform);
            Assert.AreEqual(CustomizationPhase.PostBoot, step.Phase);
            Assert.IsFalse(((ICustomizationStep)step).SupportsChroot, "the detached transaction needs a live system");
            Assert.AreEqual("Sub_UpdateSystemPackages", step.ProgressPhaseId);
            Assert.IsInstanceOfType(step, typeof(IProgressReportingStep));
        }

        [TestMethod]
        public void Order_IsAfterTheSudoBootstrap_AndBeforeEveryPackageInstall()
        {
            int order = new UpdateSystemPackagesStep().Order;
            Assert.IsTrue(order > new EnablePasswordlessSudoStep().Order, "pacman runs through sudo");
            Assert.IsTrue(order < new InstallOpenVpnStep().Order);
            Assert.IsTrue(order < new SyncTimezoneStep().Order);
        }

        [TestMethod]
        public void IsApplicable_OnlyForPacmanGuests()
        {
            var step = new UpdateSystemPackagesStep();
            Assert.IsTrue(step.IsApplicable(ArchItem(), new VmCustomizations()));
            Assert.IsFalse(step.IsApplicable(new GalleryItem { LinuxDistro = LinuxDistro.Kali }, new VmCustomizations()));
            Assert.IsFalse(step.IsApplicable(new GalleryItem { LinuxDistro = LinuxDistro.Ubuntu }, new VmCustomizations()));
            Assert.IsFalse(step.IsApplicable(null, null));
        }

        [TestMethod]
        public async Task Execute_ReportsDownloadThenInstall_AndFinishes()
        {
            var (shell, commands) = ScriptedShell(
                $"SYSTEM_UPDATE_PLAN packages=318 download_bytes={(long)(2.4 * GB)}",
                $"SYSTEM_UPDATE_POLL state=running exit=- downloaded_bytes={(long)(1.1 * GB)} installed=0",
                $"SYSTEM_UPDATE_POLL state=running exit=- downloaded_bytes={(long)(2.4 * GB)} installed=120",
                $"SYSTEM_UPDATE_POLL state=done exit=0 downloaded_bytes={(long)(2.4 * GB)} installed=318");
            var progress = new RecordingProgress();

            await FastStep().ExecuteAsync(shell.Object, ArchItem(), new VmCustomizations(), Mock.Of<ILogger>(), progress, CancellationToken.None);

            var details = progress.Reports.Select(r => r.Detail).ToList();
            CollectionAssert.Contains(details, "Downloading 1.1 GB of 2.4 GB (318 packages)");
            CollectionAssert.Contains(details, "Installing 120 of 318 packages");
            StringAssert.StartsWith(details[^1], "Updated 318 packages in ");
            Assert.AreEqual(100, progress.Reports[^1].Percent);

            var percents = progress.Reports.Select(r => r.Percent).ToList();
            CollectionAssert.AreEqual(percents.OrderBy(p => p).ToList(), percents, "progress never goes backwards");

            Assert.IsTrue(commands.Any(c => c.Contains(" cleanup ")), "the state directory and script are removed");
        }

        [TestMethod]
        public async Task Execute_NothingToUpdate_DoesNotPoll()
        {
            var (shell, commands) = ScriptedShell("SYSTEM_UPDATE_PLAN packages=0 download_bytes=0");
            var progress = new RecordingProgress();

            await FastStep().ExecuteAsync(shell.Object, ArchItem(), new VmCustomizations(), Mock.Of<ILogger>(), progress, CancellationToken.None);

            Assert.IsFalse(commands.Any(c => c.Contains(" poll ")));
            Assert.AreEqual(("Already up to date", 100), progress.Reports[^1]);
        }

        [TestMethod]
        public async Task Execute_PacmanFails_ThrowsWithItsOutput()
        {
            var (shell, commands) = ScriptedShell(
                "SYSTEM_UPDATE_PLAN packages=3 download_bytes=1000",
                "SYSTEM_UPDATE_POLL state=done exit=1 downloaded_bytes=1000 installed=0\n--- pacman output (last 40 lines) ---\nerror: failed to commit transaction (conflicting files)");

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                FastStep().ExecuteAsync(shell.Object, ArchItem(), new VmCustomizations(), Mock.Of<ILogger>(), new RecordingProgress(), CancellationToken.None));

            StringAssert.Contains(ex.Message, "pacman exit 1");
            StringAssert.Contains(ex.Message, "conflicting files");
            Assert.IsTrue(commands.Any(c => c.Contains(" cleanup ")), "cleanup runs on failure too");
        }

        [TestMethod]
        public async Task Execute_NoPlanLine_Throws()
        {
            var (shell, _) = ScriptedShell("something unexpected");
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                FastStep().ExecuteAsync(shell.Object, ArchItem(), new VmCustomizations(), Mock.Of<ILogger>(), new RecordingProgress(), CancellationToken.None));
        }

        [TestMethod]
        public async Task Execute_TransientPollFailure_IsRetried()
        {
            var (shell, _) = ScriptedShell("SYSTEM_UPDATE_PLAN packages=1 download_bytes=10");
            int polls = 0;
            shell.Setup(s => s.RunCommandAsync(It.Is<string>(c => c.Contains(" poll ")), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
                 .Returns(() => ++polls == 1
                     ? Task.FromException<string>(new TimeoutException("ssh timed out"))
                     : Task.FromResult("SYSTEM_UPDATE_POLL state=done exit=0 downloaded_bytes=10 installed=1"));

            await FastStep().ExecuteAsync(shell.Object, ArchItem(), new VmCustomizations(), Mock.Of<ILogger>(), new RecordingProgress(), CancellationToken.None);

            Assert.AreEqual(2, polls);
        }

        [TestMethod]
        public async Task Execute_NoPacman_SkipsWithoutFailing()
        {
            var (shell, commands) = ScriptedShell("SYSTEM_UPDATE_SKIP reason=no-pacman");
            await FastStep().ExecuteAsync(shell.Object, ArchItem(), new VmCustomizations(), Mock.Of<ILogger>(), new RecordingProgress(), CancellationToken.None);
            Assert.IsFalse(commands.Any(c => c.Contains(" poll ")));
        }

        [TestMethod]
        public void Percent_DownloadIsTheFirst60_InstallTheRest()
        {
            var plan = new UpdateSystemPackagesStep.UpdatePlan(100, 1000);
            Assert.AreEqual(30, UpdateSystemPackagesStep.Percent(plan, new(false, null, 500, 0)));
            Assert.AreEqual(60, UpdateSystemPackagesStep.Percent(plan, new(false, null, 1000, 0)));
            Assert.AreEqual(80, UpdateSystemPackagesStep.Percent(plan, new(false, null, 900, 50)), "installing means the download is complete");
            Assert.AreEqual(100, UpdateSystemPackagesStep.Percent(plan, new(true, 0, 1000, 100)));
            Assert.AreEqual(60, UpdateSystemPackagesStep.Percent(plan, new(false, null, 5000, 0)), "a cache that grows past the plan is capped");
        }

        [TestMethod]
        public void Script_DetachesTheTransaction_AndBypassesTheOmarchyGuard()
        {
            string script = ScriptResourceLoader.Load("update_system_packages.sh");
            StringAssert.Contains(script, "export OMARCHY_ALLOW_DIRECT_PACMAN=1");
            StringAssert.Contains(script, "setsid nohup");
            StringAssert.Contains(script, "pacman -Sy --noconfirm");
            StringAssert.Contains(script, "pacman -Su --noconfirm");
            Assert.IsFalse(script.Contains('\r'), "guest scripts stay LF");
            Assert.IsFalse(script.Contains("vmcreate", StringComparison.OrdinalIgnoreCase), "no VMCreate remnants in guest paths");
        }
    }
}
