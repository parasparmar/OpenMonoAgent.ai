using System.Diagnostics;
using System.Formats.Tar;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using OpenMono.Config;

namespace OpenMono.Session;

/// <summary>
/// Packs a session and its project folder into one tar stream that <c>openmono receive</c>
/// unpacks on another machine:
/// <code>
/// files/...        the project folder
/// sessions/...     the session file, its checkpoints, archive and journal
/// artifacts/...    the session's saved tool outputs
/// manifest.json    always last, so a stream that was cut short is recognisably incomplete
/// </code>
/// Settings, keys and backends are never packed: the receiving side uses its own.
/// </summary>
public static class JobPackage
{
    private const UnixFileMode PlainFile =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
    private const UnixFileMode ExecutableFile =
        PlainFile | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;

    /// <param name="Files">Relative paths ('/' separators) of everything to copy; an empty folder ends in '/'.</param>
    /// <param name="Executables">Paths git records as executable (Windows has no execute bit to read).</param>
    /// <param name="IsGit">False when the folder is not the root of a git repository: everything is copied.</param>
    /// <param name="AutoCrlf">The sender's effective core.autocrlf, or null when unset.</param>
    public sealed record FileSet(
        IReadOnlyList<string> Files, IReadOnlySet<string> Executables, bool IsGit, string? AutoCrlf);

    public sealed record Summary(int Files, long Bytes);

    /// <summary>
    /// What to copy from <paramref name="root"/>. In a git repository: its history plus every
    /// tracked and untracked file that .gitignore does not exclude. Otherwise: every file.
    /// </summary>
    public static async Task<FileSet> CollectAsync(string root, CancellationToken ct)
    {
        // A linked worktree's .git is a file pointing at a repository elsewhere on this machine.
        if (File.Exists(Path.Combine(root, ".git")))
            throw new InvalidOperationException(
                "this folder is a git worktree or submodule, so its history lives in another folder. " +
                "Send from the main copy of the project instead.");

        var files = new List<string>();
        var executables = new HashSet<string>(StringComparer.Ordinal);
        if (!Directory.Exists(Path.Combine(root, ".git")))
        {
            AddTree(root, "", files);
            return new FileSet(files, executables, IsGit: false, AutoCrlf: null);
        }

        await AddRepositoryAsync(root, "", files, executables, ct);
        var (exit, value, _) = await GitAsync(root, ct, "config", "--get", "core.autocrlf");
        return new FileSet(files, executables, IsGit: true, AutoCrlf: exit == 0 ? value.Trim() : null);
    }

    private static async Task AddRepositoryAsync(
        string root, string prefix, List<string> files, HashSet<string> executables, CancellationToken ct)
    {
        var dir = Path.Combine(root, prefix);
        var gitEntry = Path.Combine(dir, ".git");
        if (Directory.Exists(gitEntry))
            AddTree(root, prefix + ".git/", files);
        else if (File.Exists(gitEntry))
            files.Add(prefix + ".git");

        var (exit, tracked, error) = await GitAsync(dir, ct, "ls-files", "-z", "--stage");
        if (exit != 0) throw new InvalidOperationException($"git could not list the project's files: {error.Trim()}");
        var (exitOthers, others, errorOthers) =
            await GitAsync(dir, ct, "ls-files", "-z", "--others", "--exclude-standard");
        if (exitOthers != 0)
            throw new InvalidOperationException($"git could not list the project's new files: {errorOthers.Trim()}");

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in tracked.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            // "<mode> <object> <stage>\t<path>"
            var tab = entry.IndexOf('\t');
            var path = entry[(tab + 1)..];
            if (!seen.Add(path)) continue; // one line per stage while a merge is unresolved
            if (entry.StartsWith("100755", StringComparison.Ordinal)) executables.Add(prefix + path);
            await AddPathAsync(path);
        }
        foreach (var path in others.Split('\0', StringSplitOptions.RemoveEmptyEntries))
            if (seen.Add(path)) await AddPathAsync(path);

        async Task AddPathAsync(string path)
        {
            var info = new FileInfo(Path.Combine(dir, path));
            if (info.LinkTarget is not null || info.Exists)
                files.Add(prefix + path);
            else if (Directory.Exists(info.FullName))
            {
                // A submodule, or a repository nested in this one. An uninitialised
                // submodule is an empty folder with nothing to copy.
                var nested = prefix + path.TrimEnd('/') + "/";
                var nestedGit = Path.Combine(root, nested, ".git");
                if (File.Exists(nestedGit) || Directory.Exists(nestedGit))
                    await AddRepositoryAsync(root, nested, files, executables, ct);
            }
            // else: tracked but deleted in the working folder; it stays deleted on the other side.
        }
    }

    private static void AddTree(string root, string prefix, List<string> files)
    {
        foreach (var entry in new DirectoryInfo(Path.Combine(root, prefix)).EnumerateFileSystemInfos())
        {
            var path = prefix + entry.Name;
            if (entry.LinkTarget is null && entry is DirectoryInfo dir)
            {
                // Empty folders count: git does not recognise a repository without its refs folder.
                if (dir.EnumerateFileSystemInfos().Any()) AddTree(root, path + "/", files);
                else files.Add(path + "/");
            }
            // A lock left by a running git command would block git on the other side.
            else if (!(IsInGitDir(path) && entry.Name.EndsWith(".lock", StringComparison.Ordinal)))
                files.Add(path);
        }
    }

    private static bool IsInGitDir(string path) =>
        path.StartsWith(".git/", StringComparison.Ordinal) || path.Contains("/.git/", StringComparison.Ordinal);

    /// <summary>Writes the package. The session must already be saved (see <see cref="SessionManager.SaveAsync"/>).</summary>
    public static async Task<Summary> WriteAsync(
        Stream output, SessionState session, AppConfig config, string root, FileSet set, CancellationToken ct)
    {
        await using var tar = new TarWriter(output, TarEntryFormat.Pax, leaveOpen: true);
        long bytes = 0;

        foreach (var path in set.Files)
        {
            ct.ThrowIfCancellationRequested();
            bytes += await WriteFileAsync(
                tar, Path.Combine(root, path), "files/" + path, set.Executables.Contains(path), ct);
        }

        var sessionsDir = Path.Combine(config.DataDirectory, "sessions");
        foreach (var file in Directory.GetFiles(sessionsDir, $"*_{session.Id}.*"))
        {
            var name = Path.GetFileName(file);
            if (name.EndsWith($"_{session.Id}.jsonl", StringComparison.Ordinal))
                await WriteTextAsync(tar, "sessions/" + name, PortableSession(await File.ReadAllLinesAsync(file, ct)), ct);
            else if (name.EndsWith($"_{session.Id}.checkpoints.json", StringComparison.Ordinal)
                     || name.EndsWith($"_{session.Id}.journal.jsonl", StringComparison.Ordinal)
                     || name.EndsWith($"_{session.Id}{SessionArchive.FileSuffix}", StringComparison.Ordinal))
                await WriteFileAsync(tar, file, "sessions/" + name, false, ct);
        }

        var artifacts = Path.Combine(config.DataDirectory, "artifacts", session.Id);
        if (Directory.Exists(artifacts))
        {
            var saved = new List<string>();
            AddTree(artifacts, "", saved);
            foreach (var path in saved)
                await WriteFileAsync(tar, Path.Combine(artifacts, path), "artifacts/" + path, false, ct);
        }

        var sourceDir = config.HostWorkingDirectory ?? root;
        await WriteTextAsync(tar, "manifest.json", JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["version"] = 1,
            ["session_id"] = session.Id,
            ["project"] = ProjectName(sourceDir),
            ["source_dir"] = sourceDir,
            ["autocrlf"] = set.AutoCrlf,
        }), ct);
        return new Summary(set.Files.Count, bytes);
    }

    /// <summary>
    /// Clears the header fields that name things on the sending machine: its backend and
    /// model (the receiver's own default applies, so its provider rules do too), its git
    /// profile, and its pairing with the local host daemon.
    /// </summary>
    internal static string PortableSession(IReadOnlyList<string> lines)
    {
        var sb = new StringBuilder();
        var headerDone = false;
        foreach (var line in lines)
        {
            var text = line;
            if (!headerDone && line.Contains("\"session_id\"", StringComparison.Ordinal))
            {
                headerDone = true;
                var header = JsonSerializer.Deserialize<SessionHeader>(line, JsonOptions.Default)!;
                text = JsonSerializer.Serialize(header with
                {
                    Model = null,
                    ActiveBackend = null,
                    GitProfileName = null,
                    GitProfileTouched = false,
                    HostEnabled = false,
                }, JsonOptions.Default);
            }
            sb.Append(text).Append('\n');
        }
        return sb.ToString();
    }

    /// <summary>Last folder name of a Windows or Unix path, reduced to characters safe in a folder name.</summary>
    internal static string ProjectName(string path)
    {
        var name = path.TrimEnd('/', '\\').Split('/', '\\')[^1];
        name = Regex.Replace(name, "[^A-Za-z0-9._-]+", "-").Trim('-', '.');
        if (name.Length > 60) name = name[..60];
        return name.Length == 0 ? "project" : name;
    }

    private static async Task<long> WriteFileAsync(
        TarWriter tar, string file, string entryName, bool executable, CancellationToken ct)
    {
        if (entryName.EndsWith('/'))
        {
            await tar.WriteEntryAsync(
                new PaxTarEntry(TarEntryType.Directory, entryName) { Mode = ExecutableFile }, ct);
            return 0;
        }

        var info = new FileInfo(file);
        if (info.LinkTarget is { } target)
        {
            await tar.WriteEntryAsync(new PaxTarEntry(TarEntryType.SymbolicLink, entryName)
            {
                LinkName = target.Replace('\\', '/'),
                ModificationTime = info.LastWriteTimeUtc,
            }, ct);
            return 0;
        }

        var mode = OperatingSystem.IsWindows() ? (executable ? ExecutableFile : PlainFile) : info.UnixFileMode;
        await using var data = new FileStream(
            file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        await tar.WriteEntryAsync(new PaxTarEntry(TarEntryType.RegularFile, entryName)
        {
            Mode = mode | UnixFileMode.UserRead | UnixFileMode.UserWrite,
            ModificationTime = info.LastWriteTimeUtc,
            DataStream = data,
        }, ct);
        return data.Length;
    }

    private static async Task WriteTextAsync(TarWriter tar, string entryName, string text, CancellationToken ct)
    {
        using var data = new MemoryStream(Encoding.UTF8.GetBytes(text));
        await tar.WriteEntryAsync(new PaxTarEntry(TarEntryType.RegularFile, entryName)
        {
            Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
            DataStream = data,
        }, ct);
    }

    private static async Task<(int Exit, string Out, string Error)> GitAsync(
        string dir, CancellationToken ct, params string[] args)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = dir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        // Repository config can name an fsmonitor program; listing files must not run it.
        foreach (var a in (string[])["-c", "core.fsmonitor=false", .. args]) psi.ArgumentList.Add(a);
        using var process = Process.Start(psi) ?? throw new InvalidOperationException("git did not start");
        var stdout = process.StandardOutput.ReadToEndAsync(ct);
        var stderr = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);
        return (process.ExitCode, await stdout, await stderr);
    }
}
