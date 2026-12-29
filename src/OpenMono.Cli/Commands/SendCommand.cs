using System.ComponentModel;
using System.Diagnostics;
using System.Text.RegularExpressions;
using OpenMono.Session;

namespace OpenMono.Commands;

/// <summary>
/// <c>/send [user@server]</c>: copies this session and its project folder to another machine
/// over SSH, where <c>openmono receive</c> unpacks them and carries the work on in the
/// background. The copy here is left untouched. The last server used is remembered.
/// </summary>
public sealed class SendCommand(string sshProgram = "ssh") : ICommand
{
    public string Name => "send";
    public string Description => "Move this job to your server and carry on there (/send user@server)";
    public CommandType Type => CommandType.Local;

    // Never starts with '-', which ssh would read as an option.
    private static readonly Regex Target = new("^[A-Za-z0-9_][A-Za-z0-9_.@-]*$", RegexOptions.CultureInvariant);

    public async Task ExecuteAsync(string[] args, CommandContext context, CancellationToken ct)
    {
        var ui = context.Renderer;
        var remembered = Path.Combine(context.Config.DataDirectory, "send-target");
        var target = args.Length > 0 ? args[0].Trim()
            : File.Exists(remembered) ? (await File.ReadAllTextAsync(remembered, ct)).Trim()
            : "";
        if (target.Length == 0)
        {
            ui.WriteWarning("Usage: /send user@server (later, /send alone reuses the same server)");
            return;
        }
        if (!Target.IsMatch(target))
        {
            ui.WriteWarning($"'{target}' is not a server name. Use user@server, or a name from your SSH config.");
            return;
        }
        if (!context.Session.Messages.Any(m => m.Role == MessageRole.User))
        {
            ui.WriteWarning("Nothing to send yet: this session has no messages.");
            return;
        }

        try
        {
            await new SessionManager(context.Config).SaveAsync(context.Session, ct);
            var set = await JobPackage.CollectAsync(context.WorkingDirectory, ct);
            if (!set.IsGit)
                ui.WriteWarning("This folder is not the root of a git repository, so every file in it is copied.");
            ui.WriteInfo($"Sending {set.Files.Count} files and this conversation to {target}...");

            var (summary, exit, stderr) = await StreamAsync(target, context, set, ct);
            if (exit != 0 || summary is null)
            {
                ui.WriteError($"The job was not moved. {Explain(exit, stderr, target)}");
                return;
            }

            await File.WriteAllTextAsync(remembered, target, ct);
            ui.WriteInfo(
                $"Moved to {target} ({summary.Files} files, {summary.Bytes / 1048576.0:0.0} MB). It carries on there, " +
                "and pauses when it needs your approval.\n" +
                $"Open it with: ssh -t {target} openmono jobs open {context.Session.Id}\n" +
                "The copy here is unchanged. Don't continue it here too: the two would drift apart.");
        }
        catch (Win32Exception ex)
        {
            ui.WriteError($"The job was not moved: could not start ssh or git ({ex.Message}).");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ui.WriteError($"The job was not moved: {ex.Message}");
        }
    }

    private async Task<(JobPackage.Summary? Summary, int Exit, string Stderr)> StreamAsync(
        string target, CommandContext context, JobPackage.FileSet set, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(sshProgram)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        // BatchMode: a password or host-key prompt could not be answered from inside the session.
        // A login shell, so that openmono is found when it is installed in ~/.local/bin.
        foreach (var a in (string[])["-T", "-o", "BatchMode=yes", "-o", "ConnectTimeout=15", target,
                     "bash -lc 'openmono receive'"])
            psi.ArgumentList.Add(a);

        using var ssh = Process.Start(psi) ?? throw new InvalidOperationException("ssh did not start");
        var stdout = ssh.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var stderr = ssh.StandardError.ReadToEndAsync(CancellationToken.None);
        JobPackage.Summary? summary = null;
        try
        {
            try
            {
                summary = await JobPackage.WriteAsync(
                    ssh.StandardInput.BaseStream, context.Session, context.Config, context.WorkingDirectory, set, ct);
                ssh.StandardInput.Close();
            }
            catch (IOException) when (HasExitedSoon(ssh))
            {
                // The server refused and hung up; its message is on stderr.
                summary = null;
            }
            await ssh.WaitForExitAsync(ct);
        }
        catch
        {
            // Hang up without finishing the package, so the server discards what it has.
            try { ssh.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            throw;
        }
        await stdout;
        return (summary, ssh.ExitCode, await stderr);
    }

    private static bool HasExitedSoon(Process process) => process.WaitForExit(5_000);

    private static string Explain(int exit, string stderr, string target)
    {
        var detail = stderr.Trim();
        // 255 is ssh's own failure; anything else came from the server.
        return exit == 255
            ? $"Could not sign in to {target}. Run 'ssh {target}' in a terminal once; it must connect " +
              $"without asking for a password.\n{detail}"
            : exit == 127
                ? $"OpenMono is not installed on {target}.\n{detail}"
                : detail.Length > 0 ? detail : "The connection closed early.";
    }
}
