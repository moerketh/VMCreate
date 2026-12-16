using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using VMCreate.Gallery.distributions;

namespace VMCreate.Tests.GalleryTests
{
    [TestClass]
    public class WhonixGatewayDhcpStepTests
    {
        // The eth0/eth1 part of Whonix 18.2.1.9's
        // /etc/network/interfaces.d/30_non-qubes-whonix, comments included.
        private const string GatewayInterfaces = """
            ## Loopback interface.
            auto lo
            iface lo inet loopback

            ## We no longer use DHCP.
            #auto eth0
            #iface eth0 inet dhcp

            ## NAT interface to communicate with VirtualBox.
            ## IP HARDCODED
            auto eth0
            iface eth0 inet static
                    address 10.0.2.15
                    netmask 255.255.255.0
                    gateway 10.0.2.2
                    ## broadcast required?
                    #broadcast 10.0.2.255

            ## IPv6 autoconfiguration does not appear to require DHCP.
            iface eth0 inet6 auto

            ## eth1 is an internal, isolated, virtual network.
            auto eth1
            iface eth1 inet static
                   address 10.152.152.10
                   netmask 255.255.192.0

            iface eth1 inet6 static
                address fd19:c33d:88bc::10
                netmask 96

            """;

        private string _root = null!;

        [TestInitialize]
        public void Setup()
        {
            _root = Path.Combine(Path.GetTempPath(), "WhonixGw_" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(Path.Combine(_root, "etc", "network", "interfaces.d"));
        }

        [TestCleanup]
        public void Cleanup()
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }

        [TestMethod]
        public void AppliesOnlyToTheGateway_AndIsAnOfflineFileEdit()
        {
            ICustomizationStep step = new WhonixGatewayDhcpStep();

            Assert.IsTrue(step.IsApplicable(new GalleryItem { Tags = { WhonixGatewayDhcpStep.GatewayTag } }, null));
            Assert.IsFalse(step.IsApplicable(new GalleryItem { Tags = { "whonix" } }, null), "not the Workstation");
            Assert.IsTrue(step.SupportsChroot);
            Assert.IsTrue(step.OfflineSafe);
        }

        [TestMethod]
        public async Task RefusesToRunOnALiveGuest()
        {
            var shell = new Mock<IGuestShell>();
            shell.SetupGet(s => s.Context).Returns(GuestExecutionContext.Live);

            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => new WhonixGatewayDhcpStep().ExecuteAsync(
                shell.Object, new GalleryItem(), new VmCustomizations(), Mock.Of<ILogger>(), CancellationToken.None));
            shell.Verify(s => s.RunCommandAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        [TestMethod]
        public void Script_HandsEth0ToNetworkd_KeepsEth1_AndIsIdempotent()
        {
            string ifaces = Path.Combine(_root, "etc", "network", "interfaces.d", "30_non-qubes-whonix");
            File.WriteAllText(ifaces, GatewayInterfaces.Replace("\r\n", "\n"));

            var (exit, output) = RunScript();
            Assert.AreEqual(0, exit, output);
            string edited = File.ReadAllText(ifaces);

            string[] active = edited.Split('\n').Where(l => l.Trim().Length > 0 && !l.TrimStart().StartsWith('#')).ToArray();
            CollectionAssert.AreEqual(new[]
            {
                "auto lo", "iface lo inet loopback",
                "auto eth1", "iface eth1 inet static", "       address 10.152.152.10", "       netmask 255.255.192.0",
                "iface eth1 inet6 static", "    address fd19:c33d:88bc::10", "    netmask 96",
            }, active, "only eth0's stanzas are commented out");
            StringAssert.Contains(edited, "#        address 10.0.2.15");

            string network = File.ReadAllText(Path.Combine(_root, "etc", "systemd", "network", "50-eth0-dhcp.network"));
            StringAssert.Contains(network, "Name=eth0");
            StringAssert.Contains(network, "DHCP=ipv4");
            StringAssert.Contains(network, "SendHostname=no");
            string firewall = File.ReadAllText(Path.Combine(_root, "etc", "whonix_firewall.d", "40_dhcp_external.conf"));
            StringAssert.Contains(firewall, "NO_NAT_USERS+=\" systemd-network\"");
            StringAssert.Contains(File.ReadAllText(Path.Combine(_root, "calls")), "systemctl enable systemd-networkd.service");

            foreach (string file in Directory.EnumerateFiles(Path.Combine(_root, "etc"), "*", SearchOption.AllDirectories))
                Assert.IsFalse(File.ReadAllText(file).Contains("vmcreate", StringComparison.OrdinalIgnoreCase),
                    $"{file} must carry no VMCreate remnant");

            var (exit2, output2) = RunScript();
            Assert.AreEqual(0, exit2, output2);
            Assert.AreEqual(edited, File.ReadAllText(ifaces), "a second run changes nothing");
        }

        [TestMethod]
        public void Script_FailsWhenTheGatewayLayoutIsUnknown()
        {
            var (exit, output) = RunScript();

            Assert.AreNotEqual(0, exit);
            StringAssert.Contains(output, "unknown network layout");
        }

        /// <summary>
        /// Runs the step's script with /etc/ moved under the temp root and
        /// systemctl stubbed. Git Bash only: it takes Windows paths.
        /// </summary>
        private (int exit, string output) RunScript()
        {
            string bash = Environment.ExpandEnvironmentVariables(@"%ProgramFiles%\Git\bin\bash.exe");
            if (!File.Exists(bash))
                Assert.Inconclusive("Git Bash not found; the script's behavior is not checked here.");

            string root = _root.Replace('\\', '/');
            string script = $"systemctl() {{ echo \"systemctl $*\" >> '{root}/calls'; }}\n"
                + WhonixGatewayDhcpStep.Script.Replace("\r\n", "\n").Replace("/etc/", root + "/etc/");
            string scriptPath = Path.Combine(_root, "step.sh");
            File.WriteAllText(scriptPath, script);

            var psi = new ProcessStartInfo(bash, $"\"{scriptPath.Replace('\\', '/')}\"")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            using var process = Process.Start(psi)!;
            string output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
            process.WaitForExit();
            return (process.ExitCode, output);
        }
    }
}
