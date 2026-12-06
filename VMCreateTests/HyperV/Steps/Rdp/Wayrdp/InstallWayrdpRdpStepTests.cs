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
    /// Mirrors <see cref="InstallLamcoRdpStepTests"/> for the wayrdp backend.
    /// The package is fetched guest-side: the install script curls the pinned
    /// public release asset and verifies it against the sha256 pinned in the
    /// script itself (same pinned-download contract as the Lamco fork's deb).
    /// These tests lock the surrounding contracts the E2E pipeline relies on:
    /// gating, ordering, script-only delivery, /tmp hardening, the
    /// WAYRDP_RESULT result-line contract, runtime distro re-verification,
    /// and username hygiene.
    /// </summary>
    [TestClass]
    public sealed class InstallWayrdpRdpStepTests
    {
        private InstallWayrdpRdpStep _step = null!;
        private Mock<IGuestShell> _shell = null!;
        private Mock<ILogger<InstallWayrdpRdpStep>> _logger = null!;
        private GalleryItem _supportedItem = null!;
        private GalleryItem _unsupportedItem = null!;
        private VmCustomizations _wayrdpCustomizations = null!;
        private VmCustomizations _lamcoCustomizations = null!;

        [TestInitialize]
        public void Setup()
        {
            _step = new InstallWayrdpRdpStep();
            _shell = new Mock<IGuestShell>();
            _shell.Setup(s => s.VmName).Returns("TestVM");
            // Runtime distro re-verification (shared with the Lamco path):
            // default to a Debian-family guest.
            _shell.Setup(s => s.RunCommandAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                  .ReturnsAsync("ID=parrot\nID_LIKE=debian\n");
            _logger = new Mock<ILogger<InstallWayrdpRdpStep>>();
            _supportedItem = new GalleryItem { LinuxDistro = LinuxDistro.Arch, InitialUsername = "testuser", Tags = new List<string> { "omarchy" } };
            _unsupportedItem = new GalleryItem { LinuxDistro = LinuxDistro.Unknown };
            _wayrdpCustomizations = new VmCustomizations { RdpBackend = RdpBackend.Wayrdp };
            _lamcoCustomizations = new VmCustomizations { RdpBackend = RdpBackend.Lamco };
        }

        [TestMethod]
        public void StepMetadata_IsCorrect()
        {
            Assert.AreEqual("Install wayrdp RDP Server", _step.Name);
            Assert.AreEqual(CustomizationPhase.PostBoot, _step.Phase);
            Assert.AreEqual(StepPlatform.Linux, _step.Platform);
            // 237: after the Lamco install slot (235) and the xrdp post-boot
            // slot (236), before autologin (238) / session start (239).
            Assert.AreEqual(237, _step.Order);
            Assert.AreEqual("Sub_InstallWayrdpRdp", _step.ProgressPhaseId);
        }

        [TestMethod]
        public void IsApplicable_TrueForWayrdpOnSupportedDistro()
        {
            Assert.IsTrue(_step.IsApplicable(_supportedItem, _wayrdpCustomizations));
        }

        [TestMethod]
        public void IsApplicable_FalseForLamcoEvenOnSupportedDistro()
        {
            Assert.IsFalse(_step.IsApplicable(_supportedItem, _lamcoCustomizations));
        }

        [TestMethod]
        public void IsApplicable_FalseForWayrdpOnUnsupportedDistro()
        {
            Assert.IsFalse(_step.IsApplicable(_unsupportedItem, _wayrdpCustomizations));
        }

        [TestMethod]
        public void IsApplicable_FalseForImagesWithoutAWayrdpBackend()
        {
            // wayrdp serves Hyprland (Omarchy) and KDE / GNOME on Kali,
            // Parrot and Arch: other wayrdp-capable distros are not targets yet.
            foreach (var distro in new[] { LinuxDistro.Ubuntu, LinuxDistro.Debian })
            {
                var item = new GalleryItem { LinuxDistro = distro };
                Assert.IsFalse(_step.IsApplicable(item, _wayrdpCustomizations),
                    $"{distro} without the omarchy tag must not get wayrdp");
            }
        }

        [TestMethod]
        public void IsApplicable_TrueForKaliAndParrot()
        {
            // The KDE backend's validated distros; the desktop itself is
            // checked up front (RdpDesktopCompatibility) and by Auto.
            foreach (var distro in new[] { LinuxDistro.Kali, LinuxDistro.Parrot, LinuxDistro.Arch })
                Assert.IsTrue(_step.IsApplicable(new GalleryItem { LinuxDistro = distro }, _wayrdpCustomizations),
                    $"{distro} is a wayrdp KDE-backend target");
        }

        [TestMethod]
        public void IsApplicable_TrueForOmarchy()
        {
            var item = new GalleryItem { LinuxDistro = LinuxDistro.Arch, Tags = new List<string> { "omarchy" } };
            Assert.IsTrue(_step.IsApplicable(item, _wayrdpCustomizations),
                "Omarchy (Arch + Hyprland) is the wlroots backend's target");
        }

        [TestMethod]
        public void IsApplicable_FalseForRpmDistros()
        {
            foreach (var distro in new[] { LinuxDistro.Fedora, LinuxDistro.OpenSuse, LinuxDistro.Unknown })
            {
                var item = new GalleryItem { LinuxDistro = distro };
                Assert.IsFalse(_step.IsApplicable(item, _wayrdpCustomizations),
                    $"{distro} must not be offered the wayrdp backend");
            }
        }

        [TestMethod]
        public async Task ExecuteAsync_InvalidInitialUsername_ThrowsBeforeCopy()
        {
            var item = new GalleryItem { LinuxDistro = LinuxDistro.Parrot, InitialUsername = "user; rm -rf /" };

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                _step.ExecuteAsync(_shell.Object, item, _wayrdpCustomizations, _logger.Object, CancellationToken.None));

            _shell.Verify(s => s.CopyContentAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        [TestMethod]
        public async Task ExecuteAsync_UploadsScriptOnly_ThenRunsWithTmpHardening()
        {
            // Success path: the script prints the terminal result line and
            // exits zero.
            _shell.Setup(s => s.RunCommandAsync(It.IsAny<string>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
                  .ReturnsAsync("...install output...\nWAYRDP_RESULT=ok\n");

            await _step.ExecuteAsync(_shell.Object, _supportedItem, _wayrdpCustomizations, _logger.Object, CancellationToken.None);

            // The script — and ONLY the script — is uploaded, to an
            // unpredictable /tmp path: the package download+verify happens
            // guest-side against the constants pinned inside the script, so
            // no package file is ever scp'd from the host.
            _shell.Verify(s => s.CopyContentAsync(
                It.Is<string>(content => content.Contains("WAYRDP_TARBALL_URL")
                                         && content.Contains("releases/latest/download/")
                                         && content.Contains("438286120d7c5ba118a4f67e13f32ddd6fcb745dc7df15f941c9c2b9371a708e")
                                         && !content.Contains("__WAYRDP_PKG")),
                It.Is<string>(p => p.StartsWith("/tmp/install_wayrdp_") && p.EndsWith(".sh")),
                It.IsAny<CancellationToken>()), Times.Once);
            _shell.Verify(s => s.CopyFileAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);

            // The run command hardens perms, captures the exit code so cleanup
            // ALWAYS runs (rm not gated behind the script's success) — and
            // cleans up only the script (no host-side tarball exists).
            _shell.Verify(s => s.RunCommandAsync(
                It.Is<string>(cmd => cmd.Contains("sudo chown root:root /tmp/install_wayrdp_")
                                     && cmd.Contains("sudo chmod 0700 /tmp/install_wayrdp_")
                                     && cmd.Contains("sudo bash /tmp/install_wayrdp_")
                                     && cmd.Contains("rc=$?")
                                     && cmd.Contains("sudo rm -f")
                                     && cmd.Contains("exit $rc")
                                     // exactly one file removed in the rm
                                     && !cmd.Contains(".tar.gz")),
                It.IsAny<TimeSpan>(),
                It.IsAny<CancellationToken>()), Times.Once);
        }

        [TestMethod]
        public async Task ExecuteAsync_ScriptWritesHyprlandStartHook()
        {
            // graphical-session.target never activates on Omarchy; without
            // an exec_on_start hook wayrdp.service sat "inactive (dead)".
            string? copiedContent = null;
            _shell.Setup(s => s.CopyContentAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                  .Callback<string, string, CancellationToken>((content, path, _) => copiedContent = content)
                  .Returns(Task.CompletedTask);
            _shell.Setup(s => s.RunCommandAsync(It.IsAny<string>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
                  .ReturnsAsync("WAYRDP_RESULT=ok\n");

            await _step.ExecuteAsync(_shell.Object, _supportedItem, _wayrdpCustomizations, _logger.Object, CancellationToken.None);

            Assert.IsNotNull(copiedContent);
            StringAssert.Contains(copiedContent, "-- wayrdp autostart", "marker keeps the hook idempotent");
            StringAssert.Contains(copiedContent, "o.exec_on_start(\"systemctl --user start wayrdp.service\")");
            StringAssert.Contains(copiedContent, "dbus-update-activation-environment --systemd WAYLAND_DISPLAY",
                "the unit's ConditionEnvironment=WAYLAND_DISPLAY needs the session env imported first");
            StringAssert.Contains(copiedContent, "NOTICE: wayrdp.service not active yet",
                "no session yet at install time is expected (step 239 starts it) — a NOTICE, not DEGRADED");
        }

        [TestMethod]
        public async Task ExecuteAsync_ShmPluginDropIn_EnablesClientDrawnCursor()
        {
            // The cursor painted into the video trails the hand by the whole
            // frame pipeline; with the plugin path the client draws it locally.
            string? copiedContent = null;
            _shell.Setup(s => s.CopyContentAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                  .Callback<string, string, CancellationToken>((content, path, _) => copiedContent = content)
                  .Returns(Task.CompletedTask);
            _shell.Setup(s => s.RunCommandAsync(It.IsAny<string>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
                  .ReturnsAsync("WAYRDP_RESULT=ok\n");

            await _step.ExecuteAsync(_shell.Object, _supportedItem, _wayrdpCustomizations, _logger.Object, CancellationToken.None);

            Assert.IsNotNull(copiedContent);
            var start = copiedContent.IndexOf("cat > \"$dropin/shm.conf\" <<'SHM_EOF'", StringComparison.Ordinal);
            var end = copiedContent.IndexOf("\nSHM_EOF", start, StringComparison.Ordinal);
            Assert.IsTrue(start >= 0 && end > start, "shm-plugin drop-in heredoc not found");
            var dropIn = copiedContent.Substring(start, end - start);
            StringAssert.Contains(dropIn, "\nEnvironment=WAYRDP_CAPTURE=shm-plugin\n");
            StringAssert.Contains(dropIn, "\nEnvironment=WAYRDP_CLIENT_CURSOR=1",
                "client-drawn cursor is only wired for the plugin path, inside its drop-in");
        }

        [TestMethod]
        public async Task ExecuteAsync_MissingResultLineOnZeroExit_Throws()
        {
            // A completely swallowed install (zero exit, no terminal line) must
            // NOT report success.
            _shell.Setup(s => s.RunCommandAsync(It.IsAny<string>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
                  .ReturnsAsync("some output with no result line\n");

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                _step.ExecuteAsync(_shell.Object, _supportedItem, _wayrdpCustomizations, _logger.Object, CancellationToken.None));
        }

        [TestMethod]
        public async Task ExecuteAsync_GuestFailure_PropagatesThrow()
        {
            // Non-zero SSH exit → RunCommandAsync throws; the step must not
            // mask it (proves the failure isn't hidden by a later command).
            _shell.Setup(s => s.RunCommandAsync(It.IsAny<string>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
                  .ThrowsAsync(new InvalidOperationException("SSH command failed: exit 1"));

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                _step.ExecuteAsync(_shell.Object, _supportedItem, _wayrdpCustomizations, _logger.Object, CancellationToken.None));
        }

        [TestMethod]
        public async Task ExecuteAsync_DegradedResult_LogsWarningNoThrow()
        {
            _shell.Setup(s => s.RunCommandAsync(It.IsAny<string>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
                  .ReturnsAsync("...\nWAYRDP_RESULT=degraded\n");

            await _step.ExecuteAsync(_shell.Object, _supportedItem, _wayrdpCustomizations, _logger.Object, CancellationToken.None);

            _logger.Verify(l => l.Log(
                LogLevel.Warning,
                It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((v, t) => string.Concat(v).Contains("DEGRADED")),
                It.IsAny<Exception>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Once);
        }

        [TestMethod]
        public async Task ExecuteAsync_RuntimeDistroUnsupported_Throws()
        {
            // Gallery hint said Debian-family but the guest's os-release
            // disagrees — the step must fail on the host, not inside a
            // root-run script (same contract as InstallLamcoRdpStep).
            _shell.Setup(s => s.RunCommandAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                  .ReturnsAsync("ID=fedora\n");

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                _step.ExecuteAsync(_shell.Object, _supportedItem, _wayrdpCustomizations, _logger.Object, CancellationToken.None));

            _shell.Verify(s => s.CopyContentAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        [TestMethod]
        public void ParseCapturePath_PluginBuilt()
        {
            var v = InstallWayrdpRdpStep.ParseCapturePath(
                "Hyprland: headers 0.57.2, running compositor 0.57.2\n" +
                "WAYRDP_CAPTURE_PATH=shm-plugin reason=plugin-built built_for=0.57.2 running=0.57.2\n" +
                "WAYRDP_RESULT=ok\n");

            Assert.IsNotNull(v);
            Assert.IsTrue(v.UsesPlugin);
            Assert.AreEqual("plugin-built", v.Reason);
            Assert.AreEqual("0.57.2", v.BuiltFor);
            Assert.AreEqual("0.57.2", v.Running);
        }

        [TestMethod]
        public void ParseCapturePath_BuildFailure_IsTheFallback()
        {
            // Omarchy 4.6: Hyprland 0.57 headers against a plugin written for
            // 0.56; the build failed and nothing in the log said so.
            var v = InstallWayrdpRdpStep.ParseCapturePath(
                "WAYRDP_CAPTURE_PATH=ext-image-copy reason=plugin-build-failed built_for=0.57.2 running=unknown\r\nWAYRDP_RESULT=ok");

            Assert.IsNotNull(v);
            Assert.IsFalse(v.UsesPlugin);
            Assert.AreEqual("ext-image-copy", v.Path);
            Assert.AreEqual("plugin-build-failed", v.Reason);
            Assert.AreEqual("unknown", v.Running);
        }

        [TestMethod]
        public void ParseCapturePath_AbsentOnNonHyprlandGuests()
        {
            Assert.IsNull(InstallWayrdpRdpStep.ParseCapturePath("wayrdp installed\nWAYRDP_RESULT=ok\n"));
        }

        [TestMethod]
        public void InstallScript_ReportsCapturePathAndSets120Hz()
        {
            string script = ScriptResourceLoader.Load("install_wayrdp.sh");

            StringAssert.Contains(script, "WAYRDP_CAPTURE_PATH=");
            StringAssert.Contains(script, "Environment=WAYRDP_OUTPUT_HZ=120");
            StringAssert.Contains(script, "cp \"$SRC/version.h\" \"$build/\"",
                "the plugin rebuild copies version.h so the plugin reports the wayrdp version");
            // A root mkdir -p created a missing ~/.local owned by root on fresh
            // BlackArch homes; Plasma then could not open its databases.
            StringAssert.Contains(script, "run_as_user mkdir -p \"$(dirname \"$SAM_FILE\")\"");
            Assert.IsFalse(script.Contains("make -C \"$PLUGIN_BUILD\" >/dev/null"),
                "the plugin build output must be kept, not discarded");
            // Omarchy rolls Hyprland forward on each -Syu; the hook rebuilds the
            // plugin, and a failed rebuild must drop the shm-plugin drop-in, or
            // wayrdp waits for plugin frames forever (black client).
            StringAssert.Contains(script, "/etc/pacman.d/hooks/wayrdp-hyprland-plugin.hook");
            StringAssert.Contains(script, "Target = hyprland");
            StringAssert.Contains(script, "rm -f \"$dropin/shm.conf\" \"$so\"");
            Assert.IsFalse(script.ToLowerInvariant().Contains("vmcreate wayrdp autostart (see"),
                "guest files carry no VMCreate names");
        }
    }
}
