using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using VMCreate;

namespace VMCreateTests.HyperV.Steps.System
{
    [TestClass]
    public class OmarchyPasswordlessBootStepTests
    {
        private static GalleryItem Omarchy(string version) => new()
        {
            Name = "Omarchy",
            Version = version,
            InitialUsername = "omarchy",
            InitialPassword = "s3cret pass",
            Tags = new List<string> { "omarchy" },
        };

        private static Mock<IGuestShell> Shell(string probe, string enableResult = "PASSWORDLESS_BOOT_EXIT=0\nPASSWORDLESS_BOOT=active\n")
        {
            var shell = new Mock<IGuestShell>();
            shell.SetupGet(s => s.VmName).Returns("vm");
            shell.Setup(s => s.RunCommandAsync(OmarchyPasswordlessBootStep.ProbeScript, It.IsAny<CancellationToken>()))
                .ReturnsAsync("PASSWORDLESS_BOOT=" + probe + "\n");
            shell.Setup(s => s.RunCommandWithStdinAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(enableResult);
            return shell;
        }

        [DataTestMethod]
        [DataRow("4.6.0", true)]
        [DataRow("4.6.0-rc3", true)]
        [DataRow("4.5.0", false)]
        public void IsApplicable_OnlyFor46AndLater(string version, bool expected)
            => Assert.AreEqual(expected, new OmarchyPasswordlessBootStep().IsApplicable(Omarchy(version), new VmCustomizations()));

        [TestMethod]
        public void IsApplicable_NotForOtherDistros()
        {
            var item = Omarchy("4.6.0");
            item.Tags = new List<string>();
            Assert.IsFalse(new OmarchyPasswordlessBootStep().IsApplicable(item, new VmCustomizations()));
        }

        [TestMethod]
        public void RunsRightAfterTheSudoBootstrap()
        {
            var step = new OmarchyPasswordlessBootStep();
            Assert.IsTrue(step.Order > new EnablePasswordlessSudoStep().Order);
            Assert.IsTrue(step.Order < 50, "before the first step that could rebuild the boot image or reboot");
        }

        [TestMethod]
        public async Task Execute_SendsThePassphraseOnStdinWithoutANewline()
        {
            var shell = Shell("inactive");

            await new OmarchyPasswordlessBootStep().ExecuteAsync(shell.Object, Omarchy("4.6.0"), new VmCustomizations(), NullLogger.Instance, CancellationToken.None);

            // The script reads stdin to EOF and uses every byte as the passphrase.
            shell.Verify(s => s.RunCommandWithStdinAsync(OmarchyPasswordlessBootStep.EnableCommand, "s3cret pass", It.IsAny<CancellationToken>()), Times.Once);
            StringAssert.Contains(OmarchyPasswordlessBootStep.EnableCommand, "__enable always");
            Assert.IsFalse(OmarchyPasswordlessBootStep.EnableCommand.Contains("s3cret"), "never on the command line");
        }

        [DataTestMethod]
        [DataRow("active")]
        [DataRow("unencrypted")]
        [DataRow("nocommand")]
        public async Task Execute_SkipsWhenNothingToDo(string probe)
        {
            var shell = Shell(probe);

            await new OmarchyPasswordlessBootStep().ExecuteAsync(shell.Object, Omarchy("4.6.0"), new VmCustomizations(), NullLogger.Instance, CancellationToken.None);

            shell.Verify(s => s.RunCommandWithStdinAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        [TestMethod]
        public async Task Execute_FailureIsAWarningNotAnError()
        {
            var shell = Shell("inactive", "PASSWORDLESS_BOOT_EXIT=1\nPASSWORDLESS_BOOT=inactive\n");

            await new OmarchyPasswordlessBootStep().ExecuteAsync(shell.Object, Omarchy("4.6.0"), new VmCustomizations(), NullLogger.Instance, CancellationToken.None);
        }
    }
}
