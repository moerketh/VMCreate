using Microsoft.Extensions.Logging;
using System;
using System.Linq;
using System.Management.Automation;
using System.Management.Automation.Runspaces;
using Microsoft.PowerShell;

namespace VMCreate.HyperV
{
    /// <summary>
    /// Shared host-side PowerShell hosting utilities.
    ///
    /// Every host-side PowerShell invocation in VMCreate must run in a
    /// CreateDefault2-based runspace with the Hyper-V module pre-imported
    /// through the <see cref="InitialSessionState"/>. The bare
    /// <c>PowerShell.Create()</c> default (a full default-ISS runspace)
    /// depends on cmdlet auto-loading that is not guaranteed to work
    /// uniformly under the trimmed hosting package
    /// (System.Management.Automation): the failed package-swap experiment
    /// measured default-ISS throwing PSSnapInException and Utility
    /// cmdlets auto-loading against an installed machine pwsh. Routing
    /// all host-side hosting through this class makes the swap a
    /// no-op for callers and keeps exactly one place that knows how a
    /// host-side runspace is constructed.
    ///
    /// The shape mirrors <see cref="PowerShellExecutor"/>'s
    /// CreateRunspace (fresh runspace per call, ISS with Core + explicit
    /// Hyper-V / CimCmdlets imports), for code paths that build a runspace
    /// per call instead of resolving the process-wide executor.
    ///
    /// Execution policy: the hosted SDK does not read the LocalMachine
    /// policy Windows PowerShell stores in the registry (PowerShell 7 reads
    /// it from a powershell.config.json beside the host exe, which we do
    /// not ship). With no CurrentUser config either, the effective policy
    /// falls to the Windows-client default, Restricted, and any script
    /// module or unsigned .ps1xml in an imported module fails the runspace
    /// open (observed on a managed laptop: NetTCPIP's NetIPConfiguration.psm1
    /// aborted a finished deployment). Every host ISS therefore pins
    /// <see cref="SessionExecutionPolicy"/> at Process scope, the same
    /// default pwsh.exe ships; Group Policy (MachinePolicy/UserPolicy)
    /// still wins over it, and <see cref="OpenRunspace"/> turns that case
    /// into a readable error.
    ///
    /// Guest-side scripts (executed inside the guest by PowerShell Direct
    /// or SSH) are NOT affected: they run in the guest's own PowerShell.
    /// </summary>
    internal static class HostPowerShell
    {
        /// <summary>
        /// Process-scope execution policy for every host-side runspace.
        /// </summary>
        internal const ExecutionPolicy SessionExecutionPolicy = ExecutionPolicy.RemoteSigned;

        /// <summary>
        /// Modules imported into the per-call host runspace. Hyper-V is the
        /// main tooling; CimCmdlets provides Get-CimInstance for the SSH IP-
        /// discovery fallback (MSFT_NetNeighbor, see
        /// SshTransport.DiscoverVmIpAsync). Both are binary modules. NetTCPIP
        /// (Get-NetNeighbor) is deliberately absent: it loads a script module
        /// (NetIPConfiguration.psm1) that execution policy can block.
        /// </summary>
        internal static readonly string[] RunspaceModules = { "Hyper-V", "CimCmdlets" };

        /// <summary>
        /// Builds a host-side InitialSessionState: CreateDefault2 (only
        /// Microsoft.PowerShell.Core built-ins), the pinned
        /// <see cref="SessionExecutionPolicy"/>, and explicit imports of
        /// <paramref name="modules"/>. Shared by every host-side executor so
        /// none of them can drift back to the machine's ambient policy.
        /// </summary>
        internal static InitialSessionState CreateSessionState(params string[] modules)
        {
            var iss = InitialSessionState.CreateDefault2();
            iss.ExecutionPolicy = SessionExecutionPolicy;
            iss.ImportPSModule(modules);
            return iss;
        }

        /// <summary>
        /// Creates and opens a fresh CreateDefault2 + Hyper-V runspace for
        /// host-side PowerShell work. The caller owns the runspace and must
        /// dispose it (dispose an assigned <c>PowerShell</c> instance first,
        /// then the runspace — same order as the executor).
        /// </summary>
        internal static Runspace CreateRunspace() => OpenRunspace(CreateSessionState(RunspaceModules));

        /// <summary>
        /// Creates and opens a runspace on <paramref name="iss"/>. When the
        /// open fails because execution policy blocked a module file, the
        /// raw PSSecurityException is rethrown as an
        /// <see cref="InvalidOperationException"/> that says so and points at
        /// Group Policy, the only scope that can still override
        /// <see cref="SessionExecutionPolicy"/>.
        /// </summary>
        internal static Runspace OpenRunspace(InitialSessionState iss)
        {
            var runspace = RunspaceFactory.CreateRunspace(iss);
            try
            {
                runspace.Open();
                return runspace;
            }
            catch (Exception ex) when (FindSecurityException(ex) is { } security)
            {
                runspace.Dispose();
                throw new InvalidOperationException(DescribePolicyBlock(security), ex);
            }
            catch
            {
                runspace.Dispose();
                throw;
            }
        }

        /// <summary>
        /// The user-facing message for a runspace blocked by execution policy.
        /// </summary>
        internal static string DescribePolicyBlock(PSSecurityException security) =>
            "Host PowerShell could not load a module because an execution policy blocks it. " +
            $"VMCreate runs its own PowerShell sessions as {SessionExecutionPolicy}, so a stricter " +
            "policy is most likely enforced by Group Policy (check 'Get-ExecutionPolicy -List' " +
            $"for MachinePolicy/UserPolicy). Details: {security.Message}";

        /// <summary>
        /// Walks the inner-exception chain for a <see cref="PSSecurityException"/>
        /// (runspace open wraps it in CmdletInvocationException / RuntimeException).
        /// </summary>
        internal static PSSecurityException? FindSecurityException(Exception? ex)
        {
            for (var e = ex; e is not null; e = e.InnerException)
                if (e is PSSecurityException security)
                    return security;
            return null;
        }

        /// <summary>
        /// Best-effort Dismount-VHD for a VHDX that may or may not be
        /// mounted. Shared by media preparation (locked destination file)
        /// and failed-deployment cleanup so the two paths cannot drift
        /// apart. Never throws. Failures are logged at Debug (the VHDX
        /// was not necessarily mounted — errors here are often benign);
        /// the caller decides whether a successful dismount warrants an
        /// Information-level log.
        /// </summary>
        internal static bool TryDismountVhdx(string vhdxPath, ILogger logger)
        {
            try
            {
                using var runspace = CreateRunspace();
                using var ps = PowerShell.Create();
                ps.Runspace = runspace;
                ps.AddCommand("Dismount-VHD").AddParameter("Path", vhdxPath);
                ps.Invoke();
                if (ps.HadErrors)
                {
                    logger.LogDebug("Dismount-VHD reported errors (VHDX may not have been mounted): {Error}",
                        string.Join("; ", ps.Streams.Error.Select(e => e.ToString())));
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Dismount-VHD threw (VHDX may not have been mounted)");
                return false;
            }
        }
    }
}