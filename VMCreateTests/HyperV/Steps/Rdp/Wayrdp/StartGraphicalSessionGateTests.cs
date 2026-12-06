using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading.Tasks;

namespace VMCreate.Tests.HyperV.Steps
{
    /// <summary>
    /// Behavioral tests for the readiness gate of
    /// <c>start_graphical_session.sh</c>, executed in WSL bash with
    /// <c>sudo</c>, <c>systemctl</c>, <c>ss</c> and <c>sleep</c> stubbed on
    /// PATH: only wayrdp's own listener, TCP or vsock, proves the session
    /// ready; another process on port 3389 does not.
    /// Skipped (Inconclusive) where WSL is unavailable. Not parallelized:
    /// concurrent wsl.exe launches from parallel tests intermittently
    /// returned empty output with exit 0.
    /// </summary>
    [TestClass]
    [DoNotParallelize]
    public sealed class StartGraphicalSessionGateTests
    {
        private static string? _wsl;

        [ClassInitialize]
        public static void FindWsl(TestContext _)
        {
            if (!OperatingSystem.IsWindows())
                return;
            string wsl = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.System), "wsl.exe");
            if (!File.Exists(wsl))
                return;
            // wsl.exe existing proves nothing (GitHub runners ship it with
            // no distro); probe the distro itself — unusable means skip.
            try
            {
                var probe = RunWsl(wsl, "echo ok", 15000);
                if (probe.Exit == 0 && probe.Output.Trim() == "ok")
                    _wsl = wsl;
            }
            catch { /* unusable WSL: tests will be inconclusive */ }
        }

        [TestMethod]
        public void Gate_WayrdpTcpListener_ReportsOk()
        {
            var output = RunScenario("tcp");
            StringAssert.Contains(output, "SESSION_START_RESULT=ok",
                $"wayrdp's own TCP 3389 listener is the readiness proof; output:{Environment.NewLine}{output}");
        }

        [TestMethod]
        public void Gate_WayrdpVsockListener_ReportsOk()
        {
            // wayrdp serves vsock-only by default (no TCP listener): its own
            // vsock socket is the readiness proof.
            var output = RunScenario("vsock");
            StringAssert.Contains(output, "SESSION_START_RESULT=ok",
                $"wayrdp's own vsock 3389 listener is the readiness proof; output:{Environment.NewLine}{output}");
        }

        [TestMethod]
        public void Gate_AnotherProcessOnPort3389_IsNotReady()
        {
            // The image's stock xrdp (or anything else) on 3389 must not
            // satisfy a wayrdp deployment's gate.
            var output = RunScenario("other");
            StringAssert.Contains(output, "SESSION_START_RESULT=degraded",
                $"only the wayrdp process proves the deploy ready; output:{Environment.NewLine}{output}");
        }

        // ── harness ───────────────────────────────────────────────────

        private static string RunScenario(string scenario)
        {
            if (_wsl is null)
                Assert.Inconclusive("WSL not available — start_graphical_session gate test skipped");

            // The step substitutes the desktop user the same way; root exists
            // in every WSL distro.
            string script = LoadEmbeddedScript("start_graphical_session.sh")
                .Replace("__AUTOLOGIN_USER__", "root");

            string stage = Path.Combine(Path.GetTempPath(),
                "vmcreate-session-gate-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(stage);
            File.WriteAllText(Path.Combine(stage, "session.sh"), script.Replace("\r\n", "\n"), new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(stage, "harness.sh"), BuildHarness(scenario), new UTF8Encoding(false));
            try
            {
                string wslStage = "/mnt/" + stage[..1].ToLowerInvariant() + stage[2..].Replace('\\', '/');
                var (exit, output, error) = RunWsl(_wsl!, $"bash {wslStage}/harness.sh", 120000);
                Assert.AreEqual(0, exit,
                    $"sandbox harness failed. stderr:{Environment.NewLine}{error}{Environment.NewLine}stdout:{Environment.NewLine}{output}");
                StringAssert.Contains(output, "__EXIT=",
                    $"the harness produced no output — WSL did not run it. stderr:{Environment.NewLine}{error}");
                return output;
            }
            finally
            {
                try { Directory.Delete(stage, recursive: true); } catch (IOException) { }
            }
        }

        /// <summary>
        /// Stubs: the session is up (every is-active answers "active");
        /// <c>ss</c> shows wayrdp on TCP ("tcp") or vsock ("vsock") 3389, or
        /// xrdp on both ("other").
        /// </summary>
        private static string BuildHarness(string scenario) => $@"#!/bin/bash
set -u
ROOT=$(mktemp -d)
SC='{scenario}'
export ROOT SC
DIR=$(dirname ""$0"")
mkdir -p ""$ROOT/bin""
cat > ""$ROOT/bin/sudo"" <<'STUB'
#!/bin/bash
while [ $# -gt 0 ]; do
  case ""$1"" in
    -u) shift 2;;
    -n) shift;;
    *=*) export ""$1""; shift;;
    *) break;;
  esac
done
exec ""$@""
STUB
cat > ""$ROOT/bin/systemctl"" <<'STUB'
#!/bin/bash
for a in ""$@""; do [ ""$a"" = is-active ] && {{ echo active; exit 0; }}; done
exit 0
STUB
cat > ""$ROOT/bin/ss"" <<'STUB'
#!/bin/bash
case ""$*"" in
  *-ltnp*) case ""$SC"" in
             tcp)   echo 'LISTEN 0 128 127.0.0.1:3389 0.0.0.0:* users:((""wayrdp"",pid=1,fd=13))';;
             other) echo 'LISTEN 0 128 0.0.0.0:3389 0.0.0.0:* users:((""xrdp"",pid=1,fd=13))';;
           esac;;
  *--vsock*-p*) case ""$SC"" in
             vsock) echo 'v_str LISTEN 0 0 *:3389 *:* users:((""wayrdp"",pid=2,fd=9))';;
             other) echo 'v_str LISTEN 0 0 *:3389 *:* users:((""xrdp"",pid=3,fd=4))';;
           esac;;
  *) echo 'v_str LISTEN 0 0 *:3389 *:*';;
esac
exit 0
STUB
printf '#!/bin/bash\nexit 0\n' > ""$ROOT/bin/sleep""
chmod +x ""$ROOT/bin""/*
PATH=""$ROOT/bin:$PATH"" bash ""$DIR/session.sh""
echo ""__EXIT=$?""
rm -rf ""$ROOT""
".Replace("\r\n", "\n");

        private static (int Exit, string Output, string Error) RunWsl(string wslExe, string command, int timeoutMs)
        {
            var psi = new ProcessStartInfo
            {
                FileName = wslExe,
                Arguments = "-d Ubuntu -u root -- " + command,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var p = Process.Start(psi)!;
            string output = "", error = "";
            var reader = Task.Run(() => { output = p.StandardOutput.ReadToEnd(); });
            var errReader = Task.Run(() => { error = p.StandardError.ReadToEnd(); });
            if (!p.WaitForExit(timeoutMs))
            {
                try { p.Kill(entireProcessTree: true); } catch { }
                Assert.Fail("WSL bash did not exit in time — sandboxed gate wedged");
            }
            Task.WhenAll(reader, errReader).Wait(5000);
            return (p.ExitCode, output, error);
        }

        private static string LoadEmbeddedScript(string scriptFileName)
        {
            var assembly = typeof(global::VMCreate.InstallWayrdpRdpStep).Assembly;
            string suffix = "." + scriptFileName;
            foreach (var name in assembly.GetManifestResourceNames())
            {
                if (name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    using var stream = assembly.GetManifestResourceStream(name)
                        ?? throw new InvalidOperationException($"stream for {name} missing");
                    using var reader = new StreamReader(stream);
                    return reader.ReadToEnd();
                }
            }
            Assert.Fail($"Embedded script resource '{scriptFileName}' not found in VMCreate assembly.");
            throw new InvalidOperationException("unreachable");
        }
    }
}
