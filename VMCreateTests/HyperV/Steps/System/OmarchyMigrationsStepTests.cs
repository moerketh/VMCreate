using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using VMCreate;

namespace VMCreate.Tests.HyperV.Steps
{
    /// <summary>
    /// Tests for <see cref="OmarchyMigrationsStep"/>: running the migrations
    /// that the direct pacman upgrade skips.
    /// </summary>
    [TestClass]
    public sealed class OmarchyMigrationsStepTests
    {
        private static GalleryItem OmarchyItem() => new()
        {
            Name = "Omarchy",
            LinuxDistro = LinuxDistro.Arch,
            Tags = new List<string> { "omarchy" },
        };

        private static Mock<IGuestShell> ShellReturning(string output, List<string>? commands = null)
        {
            var shell = new Mock<IGuestShell>();
            shell.Setup(s => s.VmName).Returns("TestVM");
            shell.Setup(s => s.RunCommandAsync(It.IsAny<string>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
                 .Callback<string, TimeSpan, CancellationToken>((cmd, _, _) => commands?.Add(cmd))
                 .ReturnsAsync(output);
            return shell;
        }

        [TestMethod]
        public void Order_AfterTheDesktopStarts_BeforeSudoIsRevoked()
        {
            int order = new OmarchyMigrationsStep().Order;
            Assert.IsTrue(order > 239, "some migrations talk to the running Omarchy shell (Start Graphical Session is 239)");
            Assert.IsTrue(order > new UpdateSystemPackagesStep().Order, "migrations follow the upgrade that brings them");
            Assert.IsTrue(order < new RemoveAutomationUserStep().Order);
            Assert.IsTrue(order < new RemovePasswordlessSudoStep().Order, "migrations call sudo and nobody can type a password");
        }

        [TestMethod]
        public void IsApplicable_OnlyForOmarchy()
        {
            var step = new OmarchyMigrationsStep();
            Assert.IsTrue(step.IsApplicable(OmarchyItem(), new VmCustomizations()));
            Assert.IsFalse(step.IsApplicable(new GalleryItem { LinuxDistro = LinuxDistro.Arch }, new VmCustomizations()),
                "plain Arch and BlackArch have no Omarchy migrations");
            Assert.IsFalse(step.IsApplicable(null, null));
        }

        [TestMethod]
        public void Script_RunsAsTheDesktopUser_WithTheSessionRuntimeDir_AndNoStdin()
        {
            string script = OmarchyMigrationsStep.Script;
            StringAssert.Contains(script, "export XDG_RUNTIME_DIR=\"/run/user/$(id -u)\"");
            StringAssert.Contains(script, "omarchy-migrate </dev/null");
            Assert.IsFalse(script.Contains("sudo"), "migrations escalate themselves; the step runs as the user who owns their state");
            Assert.IsFalse(script.Contains('\r'), "bash gets LF only");
        }

        [TestMethod]
        public async Task Execute_AllMigrationsRun_UsesALongTimeout()
        {
            var commands = new List<string>();
            var shell = ShellReturning("MIGRATIONS_PENDING=208\nMIGRATIONS_EXIT=0\nMIGRATIONS_REMAINING=0\n", commands);
            TimeSpan? timeout = null;
            shell.Setup(s => s.RunCommandAsync(It.IsAny<string>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
                 .Callback<string, TimeSpan, CancellationToken>((_, t, _) => timeout = t)
                 .ReturnsAsync("MIGRATIONS_PENDING=208\nMIGRATIONS_EXIT=0\nMIGRATIONS_REMAINING=0\n");

            await new OmarchyMigrationsStep().ExecuteAsync(shell.Object, OmarchyItem(), new VmCustomizations(), Mock.Of<ILogger>(), CancellationToken.None);

            Assert.AreEqual(OmarchyMigrationsStep.Timeout, timeout);
        }

        [TestMethod]
        public async Task Execute_FailedMigration_IsBestEffort()
        {
            var shell = ShellReturning("MIGRATIONS_PENDING=208\nMIGRATIONS_EXIT=1\nMIGRATIONS_REMAINING=150\n--- omarchy-migrate output ---\nboom");
            var logger = new Mock<ILogger>();

            await new OmarchyMigrationsStep().ExecuteAsync(shell.Object, OmarchyItem(), new VmCustomizations(), logger.Object, CancellationToken.None);

            logger.Verify(l => l.Log(LogLevel.Warning, It.IsAny<EventId>(), It.IsAny<It.IsAnyType>(),
                It.IsAny<Exception?>(), It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Once);
        }

        [TestMethod]
        public async Task Execute_TransportError_DoesNotFailTheDeployment()
        {
            var shell = new Mock<IGuestShell>();
            shell.Setup(s => s.RunCommandAsync(It.IsAny<string>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
                 .ThrowsAsync(new TimeoutException("ssh"));

            await new OmarchyMigrationsStep().ExecuteAsync(shell.Object, OmarchyItem(), new VmCustomizations(), Mock.Of<ILogger>(), CancellationToken.None);
        }

        [TestMethod]
        public void ReadInt_ParsesContractLines()
        {
            Assert.AreEqual(208, OmarchyMigrationsStep.ReadInt("x\nMIGRATIONS_PENDING=208\n", "MIGRATIONS_PENDING"));
            Assert.AreEqual(-1, OmarchyMigrationsStep.ReadInt("nothing", "MIGRATIONS_PENDING"));
        }
    }
}
