using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using System.Threading;
using VMCreate;

namespace VMCreate.Tests.HyperV.Steps
{
    /// <summary>
    /// Tests for <see cref="DistroDetector"/>, the runtime /etc/os-release
    /// re-verification used as the wayrdp install's distro gate. The
    /// classification order matters: exact-ID checks must ALL run before
    /// ID_LIKE fallbacks (Parrot ships ID=parrot + ID_LIKE=debian and was
    /// previously misclassified as Debian).
    /// </summary>
    [TestClass]
    public sealed class DistroDetectorTests
    {
        private static (LinuxDistro? result, Mock<IGuestShell> shell) DetectWith(string osRelease)
        {
            var shell = new Mock<IGuestShell>();
            shell.Setup(s => s.VmName).Returns("TestVM");
            shell.Setup(s => s.RunCommandAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                 .ReturnsAsync(osRelease);
            var result = DistroDetector.DetectAsync(shell.Object, CancellationToken.None).GetAwaiter().GetResult();
            return (result, shell);
        }

        [TestMethod]
        public void DetectAsync_ParrotIdWithDebianIdLike_ClassifiesParrot()
        {
            // The trap: Parrot 7 ships ID=parrot with ID_LIKE=debian. The old
            // per-distro family checks matched ID_LIKE=debian first, so the
            // exact parrot branch was unreachable.
            var (result, _) = DetectWith("PRETTY_NAME=\"Parrot Security 7.3\"\nNAME=\"Parrot Security OS\"\nID=parrot\nID_LIKE=debian\nHOME_URL=\"https://www.parrotsec.org/\"\n");
            Assert.AreEqual(LinuxDistro.Parrot, result);
        }

        [TestMethod]
        public void DetectAsync_ExactIds_ClassifyDirectly()
        {
            Assert.AreEqual(LinuxDistro.Ubuntu, DetectWith("ID=ubuntu\n").result);
            Assert.AreEqual(LinuxDistro.Debian, DetectWith("ID=debian\n").result);
            Assert.AreEqual(LinuxDistro.Fedora, DetectWith("ID=fedora\n").result);
            Assert.AreEqual(LinuxDistro.OpenSuse, DetectWith("ID=opensuse-tumbleweed\n").result);
            Assert.AreEqual(LinuxDistro.OpenSuse, DetectWith("ID=opensuse-leap\n").result);
            Assert.AreEqual(LinuxDistro.Parrot, DetectWith("ID=parrot\n").result);
            Assert.AreEqual(LinuxDistro.Kali, DetectWith("ID=kali\n").result);
            Assert.AreEqual(LinuxDistro.Arch, DetectWith("ID=arch\n").result);
            Assert.AreEqual(LinuxDistro.NixOs, DetectWith("ID=nixos\n").result);
        }

        [TestMethod]
        public void DetectAsync_AthenaVariants_ClassifyToTheirFamilies()
        {
            // Athena Arch reports either its own ID or plain arch; the Nix
            // variant reports athenaos (live airootfs and installed hosts
            // alike). Both candidate Arch identities must resolve to Arch,
            // so either install path stays a runtime-gate away from wayrdp.
            Assert.AreEqual(LinuxDistro.Arch, DetectWith("ID=athena\n").result);
            Assert.AreEqual(LinuxDistro.Arch, DetectWith("ID=athena\nID_LIKE=arch\n").result);
            Assert.AreEqual(LinuxDistro.NixOs, DetectWith("ID=athenaos\n").result);
            Assert.AreEqual(LinuxDistro.NixOs, DetectWith("ID=athena-nix\n").result);
        }

        [TestMethod]
        public void DetectAsync_IdLikeFallback_ClassifiesDerivatives()
        {
            // Linux Mint: ID=linuxmint (unclassified) + ID_LIKE=ubuntu
            Assert.AreEqual(LinuxDistro.Ubuntu, DetectWith("ID=linuxmint\nID_LIKE=ubuntu\n").result);
            // Arch derivatives that only declare ID_LIKE (e.g. Manjaro:
            // ID=manjaro ID_LIKE=arch) fall back to the Arch family.
            Assert.AreEqual(LinuxDistro.Arch, DetectWith("ID=manjaro\nID_LIKE=arch\n").result);
            Assert.AreEqual(LinuxDistro.Arch, DetectWith("ID=manjaro-arm\nID_LIKE=arch\n").result);
        }

        [TestMethod]
        public void DetectAsync_QuotedValues_AreUnquoted()
        {
            Assert.AreEqual(LinuxDistro.Debian, DetectWith("ID=\"debian\"\n").result);
            Assert.AreEqual(LinuxDistro.Parrot, DetectWith("ID='parrot'\n").result);
            Assert.AreEqual(LinuxDistro.NixOs, DetectWith("ID=\"athenaos\"\n").result);
        }

        [TestMethod]
        public void DetectAsync_ArchFamily_ClassifiesArch()
        {
            // Omarchy is plain Arch underneath: ID=arch with no ID_LIKE.
            // Derivatives (Manjaro, EndeavourOS) carry ID_LIKE=arch or
            // ID_LIKE=archlinux and must land on Arch, not Unknown.
            Assert.AreEqual(LinuxDistro.Arch, DetectWith(
                "ID=arch\nPRETTY_NAME=\"Omarchy\"\n").result);
            Assert.AreEqual(LinuxDistro.Arch, DetectWith("ID=manjaro\nID_LIKE=arch\n").result);
            Assert.AreEqual(LinuxDistro.Arch, DetectWith("ID=endeavouros\nID_LIKE=\"archlinux\"\n").result);
        }

        [TestMethod]
        public void DetectAsync_UnknownDistroOrEmpty_ReturnsUnknown()
        {
            // gentoo: a rolling source-based distro outside every family we
            // classify — genuinely Unknown.
            Assert.AreEqual(LinuxDistro.Unknown, DetectWith("ID=gentoo\n").result);
            Assert.AreEqual(LinuxDistro.Unknown, DetectWith("").result);
        }

        [TestMethod]
        public async Task DetectAsync_CommandThrows_ReturnsNullNotUnknown()
        {
            // Transport failures (ssh dropped, timeout) produce NO verdict —
            // null — which InstallWayrdpRdpStep distinguishes from Unknown
            // (guest answered but is genuinely not a supported distro). A
            // swallowed transport error previously masqueraded as "guest
            // reports an unsupported distro".
            var shell = new Mock<IGuestShell>();
            shell.Setup(s => s.VmName).Returns("TestVM");
            shell.Setup(s => s.RunCommandAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                 .ThrowsAsync(new System.IO.IOException("ssh dropped"));

            var result = await DistroDetector.DetectAsync(shell.Object, CancellationToken.None);

            Assert.IsNull(result);
        }

        [TestMethod]
        public async Task InstallWayrdpStep_RuntimeDistroMismatch_AbortsBeforeCopy()
        {
            // The gallery hint is a HINT; the actual guest wins. An
            // rpm-family guest claiming Debian metadata must abort the
            // wayrdp install before any package staging.
            var step = new InstallWayrdpRdpStep();
            var shell = new Mock<IGuestShell>();
            shell.Setup(s => s.VmName).Returns("TestVM");
            shell.Setup(s => s.RunCommandAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                 .ReturnsAsync("ID=fedora\nID_LIKE=rhel\n");
            shell.Setup(s => s.RunCommandAsync(It.IsAny<string>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
                 .ReturnsAsync("WAYRDP_RESULT=ok");
            var logger = new Mock<ILogger<InstallWayrdpRdpStep>>();
            var item = new GalleryItem { LinuxDistro = LinuxDistro.Debian, InitialUsername = "user" };

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                step.ExecuteAsync(shell.Object, item, new VmCustomizations { RdpBackend = RdpBackend.Wayrdp }, logger.Object, CancellationToken.None));

            shell.Verify(s => s.CopyContentAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never,
                "a runtime distro mismatch must abort before the script is copied");
        }

        [TestMethod]
        public async Task InstallWayrdpStep_TransportFailureOnFirstRead_RetriesDetectionAndProceeds()
        {
            // A first-read ssh hiccup is NOT a distro verdict: the step
            // retries once, and a successful second read lets the install
            // continue rather than misreporting a supported guest as
            // unsupported.
            var step = new InstallWayrdpRdpStep();
            var shell = new Mock<IGuestShell>();
            shell.Setup(s => s.VmName).Returns("TestVM");
            shell.SetupSequence(s => s.RunCommandAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                 .ThrowsAsync(new System.IO.IOException("ssh dropped"))
                 .ReturnsAsync("ID=parrot\n");
            shell.Setup(s => s.RunCommandAsync(It.IsAny<string>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
                 .ReturnsAsync("WAYRDP_RESULT=ok");
            var logger = new Mock<ILogger<InstallWayrdpRdpStep>>();
            var item = new GalleryItem { LinuxDistro = LinuxDistro.Parrot, InitialUsername = "user" };

            await step.ExecuteAsync(shell.Object, item, new VmCustomizations { RdpBackend = RdpBackend.Wayrdp }, logger.Object, CancellationToken.None);

            shell.Verify(s => s.CopyContentAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once,
                "detection transport error was retried and answered — install should proceed");
        }

        [TestMethod]
        public async Task InstallWayrdpStep_PersistentTransportFailure_ReportsTransportNotDistro()
        {
            // Two failed reads mean the guest was never actually queried —
            // the error must say "transport failure", not claim the guest
            // reported an incompatible distro.
            var step = new InstallWayrdpRdpStep();
            var shell = new Mock<IGuestShell>();
            shell.Setup(s => s.VmName).Returns("TestVM");
            shell.Setup(s => s.RunCommandAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                 .ThrowsAsync(new System.IO.IOException("ssh dropped"));
            var logger = new Mock<ILogger<InstallWayrdpRdpStep>>();
            var item = new GalleryItem { LinuxDistro = LinuxDistro.Parrot, InitialUsername = "user" };

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                step.ExecuteAsync(shell.Object, item, new VmCustomizations { RdpBackend = RdpBackend.Wayrdp }, logger.Object, CancellationToken.None));

            StringAssert.Contains(ex.Message, "ssh transport failure, not a distro verdict");
            shell.Verify(s => s.CopyContentAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never,
                "an unreadable guest must abort before the script is copied");
        }
    }
}