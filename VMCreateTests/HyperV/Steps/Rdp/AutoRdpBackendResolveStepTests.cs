using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using VMCreate;

namespace VMCreate.Tests.HyperV.Steps
{
    /// <summary>
    /// Tests for <see cref="AutoRdpBackendResolveStep"/> — the runtime
    /// Auto-backend resolver. Core contract: it must NEVER fail the
    /// deployment (detection is a routing decision, not a deployment
    /// step) — every failure routes conservatively to xrdp with a loud
    /// warning, and it mutates <see cref="VmCustomizations.RdpBackend"/>
    /// in place so later steps and the deploy UI see the resolved choice.
    /// <para>
    /// The shell mock serves BOTH <see cref="IGuestShell.RunCommandAsync"/>
    /// overloads: the 2-arg overload (no timeout) is used by
    /// <see cref="DistroDetector"/> for the /etc/os-release read; the
    /// TimeSpan overload carries the detection-script output.
    /// </para>
    /// </summary>
    [TestClass]
    public sealed class AutoRdpBackendResolveStepTests
    {
        private AutoRdpBackendResolveStep _step = null!;
        private Mock<IGuestShell> _shell = null!;
        private Mock<ILogger<AutoRdpBackendResolveStep>> _logger = null!;
        private GalleryItem _kaliItem = null!;
        [TestInitialize]
        public void Setup()
        {
            _step = new AutoRdpBackendResolveStep();
            _shell = new Mock<IGuestShell>();
            _shell.Setup(s => s.VmName).Returns("TestVM");
            // Default guest OS: Debian, a distro wayrdp serves no desktop on,
            // so the display-server verdict alone decides.
            _shell.Setup(s => s.RunCommandAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                  .ReturnsAsync("ID=debian\n");
            _logger = new Mock<ILogger<AutoRdpBackendResolveStep>>();
            _kaliItem = new GalleryItem { LinuxDistro = LinuxDistro.Kali };
        }

        private void SetupScriptOutput(string output)
            => _shell.Setup(s => s.RunCommandAsync(
                    It.IsAny<string>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
                  .ReturnsAsync(output);

        private static bool LoggedWarning<T>(Mock<ILogger<T>> logger)
            => logger.Invocations.Any(i =>
                i.Method.Name == "Log" &&
                i.Arguments[0] is LogLevel.Warning);

        [TestMethod]
        public void StepMetadata_IsCorrect()
        {
            Assert.AreEqual("Auto-select RDP backend", _step.Name);
            Assert.AreEqual(CustomizationPhase.PostBoot, _step.Phase);
            Assert.AreEqual(StepPlatform.Linux, _step.Platform);
            Assert.AreEqual(232, _step.Order);
            Assert.AreEqual("Sub_AutoRdpResolve", _step.ProgressPhaseId);
        }

        [TestMethod]
        public void IsApplicable_OnlyWhenBackendStillAuto()
        {
            var auto = new VmCustomizations { RdpBackend = RdpBackend.Auto };
            Assert.IsTrue(_step.IsApplicable(_kaliItem, auto));

            foreach (var backend in new[] { RdpBackend.Xrdp, RdpBackend.Wayrdp, RdpBackend.None })
                Assert.IsFalse(_step.IsApplicable(_kaliItem, new VmCustomizations { RdpBackend = backend }),
                    $"IsApplicable must be false for {backend}");

            // A prior Auto-resolver run (or a later-phase re-check) sees the
            // already-resolved choice in the shared customizations instance.
            Assert.IsFalse(_step.IsApplicable(_kaliItem, null));
        }

        [TestMethod]
        public void IsApplicable_DefersWhileDesktopSwitchIsPending()
        {
            // A pending desktop switch (DesktopEnvironmentId set) means any
            // display-server verdict NOW would read the stock desktop
            // (Kali's Xfce/X11) while the backend must match the SWITCHED
            // desktop (KDE/GNOME, Wayland). The resolver must stay
            // inapplicable — keeping it out of the ISO chroot — until
            // DesktopSwitchStep (order 231) completes and clears the
            // marker; the live loop then re-evaluates it at order 232.
            var pending = new VmCustomizations
            {
                RdpBackend = RdpBackend.Auto,
                DesktopEnvironmentId = "kde"
            };
            Assert.IsFalse(_step.IsApplicable(_kaliItem, pending),
                "a pending desktop switch must defer the resolution");

            // Stock-desktop deployments (no switch requested) resolve in the
            // ISO chroot as before.
            var stock = new VmCustomizations { RdpBackend = RdpBackend.Auto };
            Assert.IsTrue(_step.IsApplicable(_kaliItem, stock),
                "no pending switch — the chroot half runs as before");

            // After the switch lands the marker is cleared and the resolver
            // becomes applicable again (the live loop picks it up).
            pending.DesktopEnvironmentId = null;
            Assert.IsTrue(_step.IsApplicable(_kaliItem, pending),
                "switch completed — the live resolution proceeds");
        }

        [TestMethod]
        public async Task ExecuteAsync_WaylandDesktopWayrdpDoesNotServe_ResolvesXrdpWithWarning()
        {
            // A Wayland default wayrdp cannot serve (no Plasma, GNOME or
            // Hyprland line on a validated distro): xrdp, which runs the
            // desktop on X11, and a warning naming what was found.
            SetupScriptOutput("RDP_DETECT=wayland");

            var c = new VmCustomizations { RdpBackend = RdpBackend.Auto };

            await _step.ExecuteAsync(_shell.Object, _kaliItem, c, _logger.Object, CancellationToken.None);

            Assert.AreEqual(RdpBackend.Xrdp, c.RdpBackend);
            Assert.IsTrue(LoggedWarning(_logger), "a Wayland desktop on xrdp must warn");
        }

        // ── KDE Plasma 6.3+ on Kali / Parrot → wayrdp ───────────────────

        private void SetupOsRelease(string osRelease)
            => _shell.Setup(s => s.RunCommandAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                  .ReturnsAsync(osRelease);

        [TestMethod]
        [DataRow("ID=kali\nID_LIKE=debian\n", "6.7.4", LinuxDistro.Kali)]
        [DataRow("ID=parrot\nID_LIKE=debian\n", "6.3.6", LinuxDistro.Parrot)]
        public async Task ExecuteAsync_PlasmaOnKaliOrParrot_ResolvesWayrdp(string osRelease, string kwin, LinuxDistro distro)
        {
            SetupOsRelease(osRelease);
            SetupScriptOutput($"Default Wayland desktop is KDE Plasma (KWin {kwin}).\nRDP_PLASMA={kwin}\nRDP_DETECT=wayland");
            var c = new VmCustomizations { RdpBackend = RdpBackend.Auto };

            await _step.ExecuteAsync(_shell.Object, new GalleryItem { LinuxDistro = distro }, c, _logger.Object, CancellationToken.None);

            Assert.AreEqual(RdpBackend.Wayrdp, c.RdpBackend);
        }

        [TestMethod]
        public async Task ExecuteAsync_SwitchedToKdeOnKali_ResolvesWayrdp()
        {
            SetupOsRelease("ID=kali\nID_LIKE=debian\n");
            SetupScriptOutput("RDP_PLASMA=6.7.4\nRDP_DETECT=wayland");
            var c = new VmCustomizations { RdpBackend = RdpBackend.Auto, SwitchedDesktopDisplayServer = DesktopDisplayServer.WaylandDefault };

            await _step.ExecuteAsync(_shell.Object, _kaliItem, c, _logger.Object, CancellationToken.None);

            Assert.AreEqual(RdpBackend.Wayrdp, c.RdpBackend);
        }

        [TestMethod]
        public async Task ExecuteAsync_PlasmaOlderThan63_ResolvesXrdp()
        {
            // wayrdp's preflight refuses KWin < 6.3: the VM would end up
            // without RDP, so xrdp serves it.
            SetupOsRelease("ID=kali\nID_LIKE=debian\n");
            SetupScriptOutput("RDP_PLASMA=6.2.5\nRDP_DETECT=wayland");
            var c = new VmCustomizations { RdpBackend = RdpBackend.Auto };

            await _step.ExecuteAsync(_shell.Object, _kaliItem, c, _logger.Object, CancellationToken.None);

            Assert.AreEqual(RdpBackend.Xrdp, c.RdpBackend);
        }

        [TestMethod]
        public async Task ExecuteAsync_PlasmaOnUnvalidatedDistro_ResolvesXrdp()
        {
            SetupOsRelease("ID=debian\n");
            SetupScriptOutput("RDP_PLASMA=6.3.6\nRDP_DETECT=wayland");
            var c = new VmCustomizations { RdpBackend = RdpBackend.Auto };

            await _step.ExecuteAsync(_shell.Object, _kaliItem, c, _logger.Object, CancellationToken.None);

            Assert.AreEqual(RdpBackend.Xrdp, c.RdpBackend, "only the detected distro counts, not the gallery hint");
        }

        [TestMethod]
        public async Task ExecuteAsync_KaliWithoutPlasmaOrGnome_ResolvesXrdp()
        {
            // A Wayland default the script could not name: no RDP_PLASMA or
            // RDP_GNOME line.
            SetupOsRelease("ID=kali\nID_LIKE=debian\n");
            SetupScriptOutput("RDP_DETECT=wayland");
            var c = new VmCustomizations { RdpBackend = RdpBackend.Auto };

            await _step.ExecuteAsync(_shell.Object, _kaliItem, c, _logger.Object, CancellationToken.None);

            Assert.AreEqual(RdpBackend.Xrdp, c.RdpBackend);
        }

        // ── GNOME 50+ on Kali → wayrdp ──────────────────────────────────

        [TestMethod]
        [DataRow("50.5")]
        [DataRow("51")]
        public async Task ExecuteAsync_GnomeOnKali_ResolvesWayrdp(string gnome)
        {
            SetupOsRelease("ID=kali\nID_LIKE=debian\n");
            SetupScriptOutput($"Default Wayland desktop is GNOME (gnome-shell {gnome}).\nRDP_GNOME={gnome}\nRDP_DETECT=wayland");
            var c = new VmCustomizations { RdpBackend = RdpBackend.Auto };

            await _step.ExecuteAsync(_shell.Object, new GalleryItem { LinuxDistro = LinuxDistro.Kali }, c, _logger.Object, CancellationToken.None);

            Assert.AreEqual(RdpBackend.Wayrdp, c.RdpBackend);
        }

        [TestMethod]
        public async Task ExecuteAsync_SwitchedToGnomeOnKali_ResolvesWayrdp()
        {
            SetupOsRelease("ID=kali\nID_LIKE=debian\n");
            SetupScriptOutput("RDP_GNOME=50.5\nRDP_DETECT=wayland");
            var c = new VmCustomizations { RdpBackend = RdpBackend.Auto, SwitchedDesktopDisplayServer = DesktopDisplayServer.WaylandDefault };

            await _step.ExecuteAsync(_shell.Object, _kaliItem, c, _logger.Object, CancellationToken.None);

            Assert.AreEqual(RdpBackend.Wayrdp, c.RdpBackend);
        }

        [TestMethod]
        public async Task ExecuteAsync_GnomeOlderThan50_ResolvesXrdp()
        {
            // wayrdp's preflight refuses GNOME < 50: xrdp serves the VM.
            SetupOsRelease("ID=kali\nID_LIKE=debian\n");
            SetupScriptOutput("RDP_GNOME=48.4\nRDP_DETECT=wayland");
            var c = new VmCustomizations { RdpBackend = RdpBackend.Auto };

            await _step.ExecuteAsync(_shell.Object, _kaliItem, c, _logger.Object, CancellationToken.None);

            Assert.AreEqual(RdpBackend.Xrdp, c.RdpBackend);
        }

        [TestMethod]
        [DataRow("ID=ubuntu\nID_LIKE=debian\n")]
        [DataRow("ID=parrot\nID_LIKE=debian\n")]
        public async Task ExecuteAsync_GnomeOnUnvalidatedDistro_ResolvesXrdp(string osRelease)
        {
            SetupOsRelease(osRelease);
            SetupScriptOutput("RDP_GNOME=50.1\nRDP_DETECT=wayland");
            var c = new VmCustomizations { RdpBackend = RdpBackend.Auto };

            await _step.ExecuteAsync(_shell.Object, _kaliItem, c, _logger.Object, CancellationToken.None);

            Assert.AreEqual(RdpBackend.Xrdp, c.RdpBackend, "GNOME is validated on Kali and Arch only");
        }

        [TestMethod]
        public async Task ExecuteAsync_GnomeButX11Default_StaysXrdp()
        {
            SetupOsRelease("ID=kali\nID_LIKE=debian\n");
            SetupScriptOutput("RDP_GNOME=50.5\nRDP_DETECT=x11");
            var c = new VmCustomizations { RdpBackend = RdpBackend.Auto };

            await _step.ExecuteAsync(_shell.Object, _kaliItem, c, _logger.Object, CancellationToken.None);

            Assert.AreEqual(RdpBackend.Xrdp, c.RdpBackend);
        }

        [TestMethod]
        public void ParseGnomeLine_AcceptsBareMajor()
        {
            Assert.AreEqual((50, 5), AutoRdpBackendResolveStep.ParseGnomeLine("RDP_GNOME=46.0\nRDP_GNOME=50.5\r\nRDP_DETECT=wayland"));
            Assert.AreEqual((50, 0), AutoRdpBackendResolveStep.ParseGnomeLine("RDP_GNOME=50"));
            Assert.IsNull(AutoRdpBackendResolveStep.ParseGnomeLine("RDP_PLASMA=6.7.4"));
            Assert.IsNull(AutoRdpBackendResolveStep.ParseGnomeLine("RDP_GNOME=fifty"));
        }

        [TestMethod]
        public async Task ExecuteAsync_PlasmaButX11Default_StaysXrdp()
        {
            SetupOsRelease("ID=kali\nID_LIKE=debian\n");
            SetupScriptOutput("RDP_PLASMA=6.7.4\nRDP_DETECT=x11");
            var c = new VmCustomizations { RdpBackend = RdpBackend.Auto };

            await _step.ExecuteAsync(_shell.Object, _kaliItem, c, _logger.Object, CancellationToken.None);

            Assert.AreEqual(RdpBackend.Xrdp, c.RdpBackend);
        }

        [TestMethod]
        public void ParsePlasmaLine_TakesMajorMinorOfTheLastLine()
        {
            Assert.AreEqual((6, 7), AutoRdpBackendResolveStep.ParsePlasmaLine("x\nRDP_PLASMA=6.3.6\nRDP_PLASMA=6.7.4\r\nRDP_DETECT=wayland"));
            Assert.AreEqual((6, 3), AutoRdpBackendResolveStep.ParsePlasmaLine("RDP_PLASMA=6.3"));
            Assert.IsNull(AutoRdpBackendResolveStep.ParsePlasmaLine("RDP_DETECT=wayland"));
            Assert.IsNull(AutoRdpBackendResolveStep.ParsePlasmaLine("RDP_PLASMA=6"));
            Assert.IsNull(AutoRdpBackendResolveStep.ParsePlasmaLine("RDP_PLASMA=six.seven"));
            Assert.IsNull(AutoRdpBackendResolveStep.ParsePlasmaLine("RDP_PLASMA=-6.7"));
        }

        [TestMethod]
        public async Task ExecuteAsync_WaylandOnOmarchyWithoutHyprland_ResolvesNone()
        {
            // wayrdp's wlroots backend needs the Hyprland default the script
            // actually found; a Wayland verdict alone is not enough. On Arch
            // family guests xrdp is not in the official repositories (AUR
            // only), so the safe fallback is no RDP backend rather than a
            // deployment-failing install attempt.
            _shell.Setup(s => s.RunCommandAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                  .ReturnsAsync("ID=omarchy\nID_LIKE=arch\n");
            SetupScriptOutput("RDP_DETECT=wayland");

            var c = new VmCustomizations { RdpBackend = RdpBackend.Auto };
            var item = new GalleryItem { LinuxDistro = LinuxDistro.Arch, Tags = new System.Collections.Generic.List<string> { "omarchy" } };

            await _step.ExecuteAsync(_shell.Object, item, c, _logger.Object, CancellationToken.None);

            Assert.AreEqual(RdpBackend.None, c.RdpBackend);
            Assert.IsTrue(LoggedWarning(_logger), "Omarchy without detected Hyprland must warn");
        }

        // ── Hyprland on Omarchy → wayrdp (wlroots backend) ──────────────

        private static GalleryItem OmarchyItem() => new()
        {
            LinuxDistro = LinuxDistro.Arch,
            Tags = new System.Collections.Generic.List<string> { "omarchy" },
        };

        [TestMethod]
        [DataRow("0.52.1")]
        [DataRow("unknown")]
        public async Task ExecuteAsync_HyprlandOnOmarchy_ResolvesWayrdp(string version)
        {
            SetupOsRelease("ID=omarchy\nID_LIKE=arch\n");
            SetupScriptOutput($"Default Wayland desktop is Hyprland ({version}).\nRDP_HYPRLAND={version}\nRDP_DETECT=wayland");
            var c = new VmCustomizations { RdpBackend = RdpBackend.Auto };

            await _step.ExecuteAsync(_shell.Object, OmarchyItem(), c, _logger.Object, CancellationToken.None);

            Assert.AreEqual(RdpBackend.Wayrdp, c.RdpBackend, "Hyprland on Omarchy → wayrdp's wlroots backend");
        }

        [TestMethod]
        public async Task ExecuteAsync_BlackArchOnOmarchy_ResolvesWayrdp()
        {
            // Twin item: keeps Hyprland, carries both tags.
            SetupOsRelease("ID=omarchy\nID_LIKE=arch\n");
            SetupScriptOutput("RDP_HYPRLAND=0.52.1\nRDP_DETECT=wayland");
            var item = OmarchyItem();
            item.Tags.Add("blackarch");
            var c = new VmCustomizations { RdpBackend = RdpBackend.Auto };

            await _step.ExecuteAsync(_shell.Object, item, c, _logger.Object, CancellationToken.None);

            Assert.AreEqual(RdpBackend.Wayrdp, c.RdpBackend);
        }

        [TestMethod]
        public async Task ExecuteAsync_HyprlandWithoutOmarchyTag_ResolvesNone()
        {
            // InstallWayrdpRdpStep serves Hyprland only on Omarchy images;
            // picking wayrdp here would leave the VM without RDP. On Arch
            // family guests xrdp is not in the official repositories (AUR
            // only), so the safe fallback is no RDP backend rather than a
            // deployment-failing install attempt.
            SetupOsRelease("ID=arch\n");
            SetupScriptOutput("RDP_HYPRLAND=0.52.1\nRDP_DETECT=wayland");
            var c = new VmCustomizations { RdpBackend = RdpBackend.Auto };

            await _step.ExecuteAsync(_shell.Object, new GalleryItem { LinuxDistro = LinuxDistro.Arch }, c, _logger.Object, CancellationToken.None);

            Assert.AreEqual(RdpBackend.None, c.RdpBackend);
            Assert.IsTrue(LoggedWarning(_logger), "Arch without an installable backend must warn");
        }

        [TestMethod]
        public async Task ExecuteAsync_ArchBasicHeadless_ResolvesNone()
        {
            // The plain Arch Linux basic QCOW2 ships no desktop and xrdp is
            // not available in the official pacman repositories. Auto must
            // route to NONE, not attempt an xrdp install that will fail.
            SetupOsRelease("ID=arch\n");
            SetupScriptOutput("RDP_DETECT=x11");
            var c = new VmCustomizations { RdpBackend = RdpBackend.Auto };

            await _step.ExecuteAsync(_shell.Object, new GalleryItem { LinuxDistro = LinuxDistro.Arch }, c, _logger.Object, CancellationToken.None);

            Assert.AreEqual(RdpBackend.None, c.RdpBackend);
            Assert.IsTrue(LoggedWarning(_logger), "plain Arch without xrdp in repos must warn");
        }

        [TestMethod]
        public async Task ExecuteAsync_ArchKde_StillResolvesWayrdp()
        {
            // wayrdp is the only available RDP backend on Arch, and it is
            // valid when a supported Plasma desktop is actually detected.
            SetupOsRelease("ID=arch\n");
            SetupScriptOutput("RDP_PLASMA=6.8.0\nRDP_DETECT=wayland");
            var c = new VmCustomizations { RdpBackend = RdpBackend.Auto };

            await _step.ExecuteAsync(_shell.Object, new GalleryItem { LinuxDistro = LinuxDistro.Arch }, c, _logger.Object, CancellationToken.None);

            Assert.AreEqual(RdpBackend.Wayrdp, c.RdpBackend);
        }

        [TestMethod]
        public async Task ExecuteAsync_HyprlandButX11Default_ArchResolvesNone()
        {
            // Omarchy reports an Arch-family distro and xrdp is not available
            // in the official repositories; with no Wayland default there is no
            // installable RDP backend.
            SetupOsRelease("ID=omarchy\nID_LIKE=arch\n");
            SetupScriptOutput("RDP_HYPRLAND=0.52.1\nRDP_DETECT=x11");
            var c = new VmCustomizations { RdpBackend = RdpBackend.Auto };

            await _step.ExecuteAsync(_shell.Object, OmarchyItem(), c, _logger.Object, CancellationToken.None);

            Assert.AreEqual(RdpBackend.None, c.RdpBackend);
            Assert.IsTrue(LoggedWarning(_logger), "Arch-family guest without installable backend must warn");
        }

        [TestMethod]
        public async Task ExecuteAsync_HyprlandOnOmarchy_DistroUnreadable_StaysXrdp()
        {
            // Only a detected distro counts, as for KDE and GNOME.
            _shell.Setup(s => s.RunCommandAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                  .ThrowsAsync(new InvalidOperationException("ssh read failed"));
            SetupScriptOutput("RDP_HYPRLAND=0.52.1\nRDP_DETECT=wayland");
            var c = new VmCustomizations { RdpBackend = RdpBackend.Auto };

            await _step.ExecuteAsync(_shell.Object, OmarchyItem(), c, _logger.Object, CancellationToken.None);

            Assert.AreEqual(RdpBackend.Xrdp, c.RdpBackend);
        }

        [TestMethod]
        public void ParseHyprlandLine_ReadsLastNonEmptyValue()
        {
            Assert.AreEqual("0.52.1", AutoRdpBackendResolveStep.ParseHyprlandLine("RDP_HYPRLAND=0.51.0\nRDP_HYPRLAND=0.52.1\r\nRDP_DETECT=wayland"));
            Assert.AreEqual("unknown", AutoRdpBackendResolveStep.ParseHyprlandLine("RDP_HYPRLAND=unknown"));
            Assert.IsNull(AutoRdpBackendResolveStep.ParseHyprlandLine("RDP_HYPRLAND="));
            Assert.IsNull(AutoRdpBackendResolveStep.ParseHyprlandLine("RDP_GNOME=50.5\nRDP_DETECT=wayland"));
        }

        [TestMethod]
        public async Task ExecuteAsync_X11_ResolvesXrdp()
        {
            SetupScriptOutput("RDP_DETECT=x11");
            var c = new VmCustomizations { RdpBackend = RdpBackend.Auto };

            await _step.ExecuteAsync(_shell.Object, _kaliItem, c, _logger.Object, CancellationToken.None);

            Assert.AreEqual(RdpBackend.Xrdp, c.RdpBackend);
        }

        [TestMethod]
        public async Task ExecuteAsync_MissingDetectLine_ResolvesXrdpWithWarning()
        {
            // Zero exit + no RDP_DETECT line = the script was swallowed. The
            // resolver never fails the deployment: it logs a warning and
            // routes conservatively to xrdp.
            SetupScriptOutput("some output without the contract line");
            var c = new VmCustomizations { RdpBackend = RdpBackend.Auto };

            await _step.ExecuteAsync(_shell.Object, _kaliItem, c, _logger.Object, CancellationToken.None);

            Assert.AreEqual(RdpBackend.Xrdp, c.RdpBackend);
            Assert.IsTrue(LoggedWarning(_logger), "a missing detection line must produce a loud warning");
        }

        [TestMethod]
        public async Task ExecuteAsync_ScriptTransportFailure_ResolvesXrdpWithWarning()
        {
            // Even a throwing shell (SSH hiccup mid-script) must not abort
            // the deployment — xrdp remains installable afterwards.
            _shell.Setup(s => s.RunCommandAsync(
                    It.IsAny<string>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
                  .ThrowsAsync(new InvalidOperationException("ssh transport died"));

            var c = new VmCustomizations { RdpBackend = RdpBackend.Auto };

            await _step.ExecuteAsync(_shell.Object, _kaliItem, c, _logger.Object, CancellationToken.None);

            Assert.AreEqual(RdpBackend.Xrdp, c.RdpBackend);
            Assert.IsTrue(LoggedWarning(_logger));
        }

        // ── After a switch to a Wayland desktop: never xrdp ─────────────

        [TestMethod]
        public async Task ExecuteAsync_SwitchedToKde_X11Detected_StillResolvesWayrdp()
        {
            // A leftover X11 pin can make detection read x11 after a switch
            // to GNOME/KDE; xrdp there would force a Wayland desktop onto
            // X11 (GNOME 49+ has no X11 session at all). The switch decides.
            SetupOsRelease("ID=kali\nID_LIKE=debian\n");
            SetupScriptOutput("RDP_PLASMA=6.7.4\nRDP_DETECT=x11");
            var c = new VmCustomizations { RdpBackend = RdpBackend.Auto, SwitchedDesktopDisplayServer = DesktopDisplayServer.WaylandDefault };

            await _step.ExecuteAsync(_shell.Object, _kaliItem, c, _logger.Object, CancellationToken.None);

            Assert.AreEqual(RdpBackend.Wayrdp, c.RdpBackend);
        }

        [TestMethod]
        public async Task ExecuteAsync_SwitchedToWaylandWayrdpCannotServe_ResolvesNoneWithWarning()
        {
            SetupScriptOutput("RDP_DETECT=x11");
            var c = new VmCustomizations { RdpBackend = RdpBackend.Auto, SwitchedDesktopDisplayServer = DesktopDisplayServer.WaylandDefault };

            await _step.ExecuteAsync(_shell.Object, _kaliItem, c, _logger.Object, CancellationToken.None);

            Assert.AreEqual(RdpBackend.None, c.RdpBackend, "never xrdp after a switch to a Wayland desktop");
            Assert.IsTrue(LoggedWarning(_logger));
        }

        [TestMethod]
        public async Task ExecuteAsync_SwitchedToWayland_DetectionFailed_ResolvesNone()
        {
            SetupScriptOutput("no detect line");
            _shell.Setup(s => s.RunCommandAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                  .ThrowsAsync(new InvalidOperationException("ssh lost"));
            var c = new VmCustomizations { RdpBackend = RdpBackend.Auto, SwitchedDesktopDisplayServer = DesktopDisplayServer.WaylandDefault };

            await _step.ExecuteAsync(_shell.Object, _kaliItem, c, _logger.Object, CancellationToken.None);

            Assert.AreEqual(RdpBackend.None, c.RdpBackend, "unreadable guest: wayrdp needs a detected distro, and never xrdp");
        }

        [TestMethod]
        public async Task ExecuteAsync_SwitchedToWayland_UnservedDistro_ResolvesNoneWithWarning()
        {
            SetupScriptOutput("RDP_DETECT=wayland");
            _shell.Setup(s => s.RunCommandAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                  .ReturnsAsync("ID=fedora\n");
            var item = new GalleryItem { LinuxDistro = LinuxDistro.Fedora };
            var c = new VmCustomizations { RdpBackend = RdpBackend.Auto, SwitchedDesktopDisplayServer = DesktopDisplayServer.WaylandDefault };

            await _step.ExecuteAsync(_shell.Object, item, c, _logger.Object, CancellationToken.None);

            Assert.AreEqual(RdpBackend.None, c.RdpBackend, "no wayrdp and no xrdp for a Wayland desktop → no RDP");
            Assert.IsTrue(LoggedWarning(_logger));
        }

        [TestMethod]
        public async Task ExecuteAsync_SwitchedToX11Desktop_X11Detected_ResolvesXrdp()
        {
            // BlackArch → Xfce: an X11 switch keeps the normal verdict.
            SetupScriptOutput("RDP_DETECT=x11");
            var c = new VmCustomizations { RdpBackend = RdpBackend.Auto, SwitchedDesktopDisplayServer = DesktopDisplayServer.X11Only };

            await _step.ExecuteAsync(_shell.Object, _kaliItem, c, _logger.Object, CancellationToken.None);

            Assert.AreEqual(RdpBackend.Xrdp, c.RdpBackend);
        }

        [TestMethod]
        public async Task ExecuteAsync_WaylandOnFedora_ResolvesXrdp()
        {
            // Wayland alone is not enough: wayrdp targets the Debian and
            // Arch families. Fedora/KDE is Wayland by default (rpm lineage).
            SetupScriptOutput("RDP_DETECT=wayland");
            _shell.Setup(s => s.RunCommandAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                  .ReturnsAsync("ID=fedora\n");
            var item = new GalleryItem { LinuxDistro = LinuxDistro.Fedora };
            var c = new VmCustomizations { RdpBackend = RdpBackend.Auto };

            await _step.ExecuteAsync(_shell.Object, item, c, _logger.Object, CancellationToken.None);

            Assert.AreEqual(RdpBackend.Xrdp, c.RdpBackend, "Wayland is not enough without a wayrdp distro");
        }

        [TestMethod]
        public async Task ExecuteAsync_NixOs_ResolvesNoneWithWarning()
        {
            // Nix-family guests have no installable RDP backend at all:
            // post-boot installs through apt/dnf/zypper/pacman are
            // structurally impossible on the nix store. Even a Wayland
            // default must not pick a backend nothing can
            // install: the resolver routes to None (console/SSH only)
            // with a loud warning rather than failing the deployment.
            _shell.Setup(s => s.RunCommandAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                  .ReturnsAsync("ID=nixos\n");
            SetupScriptOutput("RDP_DETECT=wayland");
            var item = new GalleryItem { LinuxDistro = LinuxDistro.NixOs };
            var c = new VmCustomizations { RdpBackend = RdpBackend.Auto };

            await _step.ExecuteAsync(_shell.Object, item, c, _logger.Object, CancellationToken.None);

            Assert.AreEqual(RdpBackend.None, c.RdpBackend, "Nix guests must resolve to None — no backend is installable");
            Assert.IsTrue(LoggedWarning(_logger), "routing Nix guests to None must warn — RDP silently missing would look like a bug");
        }

        [TestMethod]
        public async Task ExecuteAsync_NixOsOnX11_AlsoResolvesNone()
        {
            // Display server is irrelevant for Nix guests: no backend can
            // be installed either way, so x11 must not fall back to xrdp
            // (the post-boot install would hard-fail on the nix store).
            _shell.Setup(s => s.RunCommandAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                  .ReturnsAsync("ID=nixos\n");
            SetupScriptOutput("RDP_DETECT=x11");
            var item = new GalleryItem { LinuxDistro = LinuxDistro.NixOs };
            var c = new VmCustomizations { RdpBackend = RdpBackend.Auto };

            await _step.ExecuteAsync(_shell.Object, item, c, _logger.Object, CancellationToken.None);

            Assert.AreEqual(RdpBackend.None, c.RdpBackend, "x11 must not fall back to xrdp when nothing can install it");
        }

        [TestMethod]
        public async Task ExecuteAsync_DistroReadFailure_ResolvesXrdpWithWarning()
        {
            // /etc/os-release unreadable after the resolver's retry: no
            // wayrdp verdict possible → xrdp with a loud warning.
            SetupScriptOutput("RDP_DETECT=wayland");
            _shell.Setup(s => s.RunCommandAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                  .ThrowsAsync(new InvalidOperationException("ssh read failed"));
            var c = new VmCustomizations { RdpBackend = RdpBackend.Auto };

            await _step.ExecuteAsync(_shell.Object, _kaliItem, c, _logger.Object, CancellationToken.None);

            Assert.AreEqual(RdpBackend.Xrdp, c.RdpBackend);
            Assert.IsTrue(LoggedWarning(_logger));
        }

        [TestMethod]
        public async Task ExecuteAsync_OperationCanceled_IsRethrown()
        {
            // Cancellation is the one rethrow: the host's shutdown request
            // must propagate — a swallowed cancel would fabricate an xrdp
            // verdict on a dead deployment.
            var cts = new CancellationTokenSource();
            _shell.Setup(s => s.CopyContentAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                  .Throws(new OperationCanceledException(cts.Token));

            var c = new VmCustomizations { RdpBackend = RdpBackend.Auto };

            await Assert.ThrowsAsync<OperationCanceledException>(() =>
                _step.ExecuteAsync(_shell.Object, _kaliItem, c, _logger.Object, CancellationToken.None));

            // No verdict may be recorded before the cancel.
            Assert.AreEqual(RdpBackend.Auto, c.RdpBackend, "cancellation mid-run leaves the backend unresolved");
        }
    }
}
