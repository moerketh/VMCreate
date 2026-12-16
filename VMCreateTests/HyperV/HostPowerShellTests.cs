using Microsoft.PowerShell;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Linq;
using System.Management.Automation;
using System.Management.Automation.Runspaces;
using VMCreate.HyperV;

namespace VMCreate.Tests.HyperV
{
    /// <summary>
    /// Host-side PowerShell must keep working where the hosted SDK's
    /// effective execution policy is Restricted. That happens on any machine
    /// without a PowerShell 7 user config, because the SDK ignores Windows
    /// PowerShell's registry LocalMachine value. A managed laptop lost a
    /// finished deployment to NetTCPIP's NetIPConfiguration.psm1 being
    /// blocked when the SSH IP-discovery runspace opened.
    /// </summary>
    [TestClass]
    public class HostPowerShellTests
    {
        [TestMethod]
        public void CreateSessionState_PinsRemoteSignedAtProcessScope()
        {
            var iss = HostPowerShell.CreateSessionState("Hyper-V");

            Assert.AreEqual(ExecutionPolicy.RemoteSigned, iss.ExecutionPolicy);
        }

        [TestMethod]
        public void RunspaceModules_DoNotIncludeNetTCPIP()
        {
            // NetTCPIP loads NetIPConfiguration.psm1, a script module that a
            // Group Policy execution policy can still block. The neighbor
            // query goes straight to CIM instead.
            CollectionAssert.DoesNotContain(
                HostPowerShell.RunspaceModules.Select(m => m.ToUpperInvariant()).ToList(), "NETTCPIP");
            StringAssert.Contains(SshTransport.NeighborQueryScript, "Get-CimInstance");
            Assert.IsFalse(SshTransport.NeighborQueryScript.Contains("Get-NetNeighbor", StringComparison.OrdinalIgnoreCase));
        }

        [TestMethod]
        public void FindSecurityException_WalksInnerChain()
        {
            var security = new PSSecurityException("running scripts is disabled");
            var wrapped = new CmdletInvocationException("outer", new RuntimeException("mid", security));

            Assert.AreSame(security, HostPowerShell.FindSecurityException(wrapped));
            Assert.IsNull(HostPowerShell.FindSecurityException(new InvalidOperationException("x")));
            Assert.IsNull(HostPowerShell.FindSecurityException(null));
        }

        [TestMethod]
        public void OpenRunspace_BlockedByExecutionPolicy_ThrowsReadableError()
        {
            // Reproduces the field failure without Hyper-V: Process-scope
            // Restricted outranks any CurrentUser/LocalMachine config, and
            // NetTCPIP ships on every Windows install.
            var iss = InitialSessionState.CreateDefault2();
            iss.ExecutionPolicy = ExecutionPolicy.Restricted;
            iss.ImportPSModule(new[] { "NetTCPIP" });

            var ex = Assert.ThrowsExactly<InvalidOperationException>(() => HostPowerShell.OpenRunspace(iss));

            StringAssert.Contains(ex.Message, "execution policy");
            StringAssert.Contains(ex.Message, "Get-ExecutionPolicy -List");
            Assert.IsNotNull(HostPowerShell.FindSecurityException(ex.InnerException));
        }

        [TestMethod]
        [TestCategory("Integration")]
        public void RunspaceModules_OpenUnderRestricted_AndNeighborQueryReturnsRows()
        {
            // Proves the host runspace loads no script module: it must open
            // even where nothing but signed binary modules may load. Needs
            // the Hyper-V module, hence Integration.
            var iss = HostPowerShell.CreateSessionState(HostPowerShell.RunspaceModules);
            iss.ExecutionPolicy = ExecutionPolicy.Restricted;

            using var runspace = HostPowerShell.OpenRunspace(iss);
            using var ps = PowerShell.Create();
            ps.Runspace = runspace;
            ps.AddScript(SshTransport.NeighborQueryScript);
            var rows = ps.Invoke().Select(SshTransport.ReadNeighborRow).ToList();

            Assert.IsFalse(ps.HadErrors, string.Join("; ", ps.Streams.Error));
            Assert.IsTrue(rows.Count > 0, "the host neighbor table always has IPv4 rows (broadcast at least)");
            Assert.IsTrue(rows.All(r => !r.Ip.Contains(':')), "IPv4 filter must hold");
            Assert.IsTrue(rows.Any(r => r.State.Length > 0), "State must normalize from the raw CIM byte");
        }
    }
}
