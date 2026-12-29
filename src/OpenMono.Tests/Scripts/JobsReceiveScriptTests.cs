using System.Diagnostics;
using FluentAssertions;
using Xunit;

namespace OpenMono.Tests.Scripts;

/// <summary>
/// Runs tests/scripts/test-jobs-receive.sh under bash so the receiving side of /send
/// (scripts/lib/jobs.sh) is exercised in the normal dotnet test suite. Skips (not fails)
/// when bash is unavailable.
/// </summary>
public class JobsReceiveScriptTests
{
    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            // Require both the CLI script and the scripts/lib tree: the test
            // output directory can itself contain an 'openmono' apphost.
            if (File.Exists(Path.Combine(dir.FullName, "openmono"))
                && File.Exists(Path.Combine(dir.FullName, "scripts", "lib", "jobs.sh")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException(
            "Could not locate the repo root (no 'openmono' script) walking up from " + AppContext.BaseDirectory);
    }

    private static bool HaveBash()
    {
        foreach (var c in new[] { "/bin/bash", "/usr/bin/bash", "/usr/local/bin/bash" })
            if (File.Exists(c)) return true;
        try
        {
            var psi = new ProcessStartInfo("which", "bash")
            { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            using var p = Process.Start(psi);
            if (p is null) return false;
            p.WaitForExit(3000);
            return p.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    [Fact]
    public void jobs_receive_script_passes()
    {
        var script = Path.Combine(FindRepoRoot(), "tests", "scripts", "test-jobs-receive.sh");
        if (!File.Exists(script))
            Assert.Fail($"expected test script at {script}");
        if (!HaveBash())
        {
            // Environment-dependent: skip rather than fail (no [Fact(Skip=)] since
            // the skip condition is runtime tool availability).
            return;
        }

        var psi = new ProcessStartInfo("bash", $"\"{script}\"")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        using var proc = Process.Start(psi);
        if (proc is null)
            Assert.Fail("failed to start bash");
        var stdout = proc.StandardOutput.ReadToEnd();
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit(60_000);

        proc.ExitCode.Should().Be(0,
            $"test-jobs-receive.sh must pass.\n--- stdout ---\n{stdout}\n--- stderr ---\n{stderr}");
        stdout.Should().Contain(" fail=0");
    }
}
