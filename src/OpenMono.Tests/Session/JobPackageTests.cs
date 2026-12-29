using System.Diagnostics;
using System.Formats.Tar;
using System.Text.Json;
using FluentAssertions;
using OpenMono.Config;
using OpenMono.Session;

namespace OpenMono.Tests.Session;

public class JobPackageTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("om-job-").FullName;
    private string Project => Path.Combine(_root, "project");
    private AppConfig Config => new() { DataDirectory = Path.Combine(_root, "data"), HostWorkingDirectory = @"C:\Work\My Shop" };

    public JobPackageTests() => Directory.CreateDirectory(Project);
    public void Dispose() => Directory.Delete(_root, recursive: true);

    private void Put(string path, string text)
    {
        var full = Path.Combine(Project, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
    }

    private void Git(params string[] args)
    {
        using var p = Process.Start(new ProcessStartInfo("git",
            ["-c", "user.name=t", "-c", "user.email=t@example.com", .. args]) { WorkingDirectory = Project })!;
        p.WaitForExit();
        p.ExitCode.Should().Be(0);
    }

    [Fact]
    public async Task Collect_TakesUncommittedWorkAndHistory_NotIgnoredOrDeletedFiles()
    {
        Put("kept.txt", "1"); Put("deleted.txt", "1"); Put(".gitignore", ".env\nnode_modules/\n");
        Git("init", "-q"); Git("add", "."); Git("commit", "-qm", "one"); Git("pack-refs", "--all");
        Put("kept.txt", "2"); Put("नया file.txt", "new"); Put(".env", "KEY=x"); Put("node_modules/a.js", "x");
        Put(".git/index.lock", "");
        File.Delete(Path.Combine(Project, "deleted.txt"));

        var set = await JobPackage.CollectAsync(Project, CancellationToken.None);

        set.IsGit.Should().BeTrue();
        set.Files.Should().Contain(["kept.txt", "नया file.txt", ".gitignore", ".git/HEAD", ".git/index", ".git/refs/heads/"]);
        set.Files.Should().NotContain([".env", "node_modules/a.js", "deleted.txt", ".git/index.lock"]);
        set.Files.Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task Collect_WithoutGit_TakesEverything()
    {
        Put("a/b.txt", "1"); Put(".env", "x");
        var set = await JobPackage.CollectAsync(Project, CancellationToken.None);
        set.IsGit.Should().BeFalse();
        set.Files.Should().BeEquivalentTo("a/b.txt", ".env");
    }

    [Fact]
    public async Task Collect_RefusesAWorktree_WhoseHistoryIsElsewhere()
    {
        Put(".git", "gitdir: /elsewhere");
        var act = () => JobPackage.CollectAsync(Project, CancellationToken.None);
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*worktree*");
    }

    [Fact]
    public async Task Write_PacksTheSession_WithoutNamesThatBelongToThisMachine_AndTheManifestLast()
    {
        Put("a.txt", "hello");
        var session = SessionManager.CreateSession();
        session.Model = "local-model"; session.ActiveBackend = "my-pc";
        session.Meta.GitProfileName = "home"; session.Meta.HostEnabled = true; session.Meta.PlanMode = true;
        session.AddMessage(new Message { Role = MessageRole.User, Content = "says \"session_id\" too" });
        await new SessionManager(Config).SaveAsync(session, CancellationToken.None);
        var artifacts = Path.Combine(Config.DataDirectory, "artifacts", session.Id, "tool-log");
        Directory.CreateDirectory(artifacts);
        File.WriteAllText(Path.Combine(artifacts, "1.txt"), "out");
        File.WriteAllText(Path.Combine(Config.DataDirectory, "settings.json"), "secret");

        using var stream = new MemoryStream();
        var set = await JobPackage.CollectAsync(Project, CancellationToken.None);
        await JobPackage.WriteAsync(stream, session, Config, Project, set, CancellationToken.None);

        stream.Position = 0;
        var entries = new List<(string Name, string Text)>();
        using var tar = new TarReader(stream);
        while (tar.GetNextEntry() is { } e)
            entries.Add((e.Name, new StreamReader(e.DataStream!).ReadToEnd()));

        entries.Select(e => e.Name).Should().Equal(
            "files/a.txt", $"sessions/{session.StartedAt:yyyy-MM-dd}_{session.Id}.jsonl",
            "artifacts/tool-log/1.txt", "manifest.json");
        var lines = entries[1].Text.TrimEnd().Split('\n');
        var header = JsonSerializer.Deserialize<SessionHeader>(lines[0], JsonOptions.Default)!;
        header.Model.Should().BeNull();
        header.ActiveBackend.Should().BeNull();
        header.GitProfileName.Should().BeNull();
        header.HostEnabled.Should().BeFalse();
        header.PlanMode.Should().BeTrue();
        lines[1].Should().Contain("too");
        var manifest = JsonDocument.Parse(entries[^1].Text).RootElement;
        manifest.GetProperty("project").GetString().Should().Be("My-Shop");
        manifest.GetProperty("source_dir").GetString().Should().Be(@"C:\Work\My Shop");
    }

    [Theory]
    [InlineData("/home/a/shop/", "shop")]
    [InlineData(@"C:\", "C")]
    [InlineData("/..", "project")]
    [InlineData("/x/दुकान", "project")]
    public void ProjectName_IsSafeAsAFolderName(string path, string expected) =>
        JobPackage.ProjectName(path).Should().Be(expected);

    [Fact]
    public void Continuation_NamesBothFolders_ButNeverAnswersAPendingPlan()
    {
        var session = new SessionState();
        MovedJob.Continuation(session, @"C:\Shop", "/workspace").Should().BeNull();
        session.AddMessage(new Message { Role = MessageRole.User, Content = "go" });
        MovedJob.Continuation(session, @"C:\Shop", "/workspace").Should().Contain(@"C:\Shop").And.Contain("/workspace");
        session.Meta.PlanMode = true;
        session.Meta.Plans.Add(new PlanRecord { Status = PlanStatus.Pending });
        MovedJob.Continuation(session, @"C:\Shop", "/workspace").Should().BeNull();
    }
}
