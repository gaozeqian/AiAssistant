using System.Security.Cryptography;
using AiAssistant.Core.Domain;
using AiAssistant.Core.ValueObjects;
using AiAssistant.Storage.KeyStores;
using AiAssistant.Storage.Media;
using AiAssistant.Storage.Sqlite;
using AiAssistant.Testing.Common;

namespace AiAssistant.Storage.Tests;

[Trait("Category", "Unit")]
public sealed class ProjectRepositoryTests : IDisposable
{
    private readonly string _tempRoot = TempArtifactDirectory.CreatePath("projects");

    public ProjectRepositoryTests() => Directory.CreateDirectory(_tempRoot);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Best-effort test cleanup.
        }
    }

    [Fact]
    public async Task ProjectsAndRules_RoundTrip_AndDeleteCascadesRules()
    {
        var options = new StorageOptions { DataDirectory = Path.Combine(_tempRoot, "repo") };
        var factory = new EncryptedSqliteConnectionFactory(options, new StaticKeyStore(RandomNumberGenerator.GetBytes(32)));
        await new SqliteDatabaseMaintenanceService(factory).InitializeAsync(CancellationToken.None);
        var repository = new SqliteProjectRepository(factory);

        var projectId = await repository.CreateProjectAsync("AiAssistant", "桌面助手", CancellationToken.None);
        var ruleId = await repository.CreateRuleAsync(
            projectId,
            ProjectRuleField.WindowTitle,
            ProjectRuleMatch.Contains,
            "AiAssistant",
            10,
            CancellationToken.None);

        var projects = await repository.ListProjectsAsync(CancellationToken.None);
        Assert.Single(projects);
        Assert.Equal("AiAssistant", projects[0].Name);
        var rules = await repository.ListRulesAsync(CancellationToken.None);
        Assert.Single(rules);
        Assert.Equal(projectId, rules[0].ProjectId);
        Assert.Equal(ruleId, rules[0].Id);

        Assert.True(await repository.UpdateRuleAsync(
            ruleId,
            ProjectRuleField.BrowserHost,
            ProjectRuleMatch.Regex,
            "github\\.com",
            5,
            enabled: true,
            CancellationToken.None));
        Assert.Equal(ProjectRuleMatch.Regex, (await repository.ListRulesAsync(CancellationToken.None))[0].Match);

        Assert.True(await repository.DeleteProjectAsync(projectId, CancellationToken.None));
        Assert.Empty(await repository.ListProjectsAsync(CancellationToken.None));
        Assert.Empty(await repository.ListRulesAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Attributions_EnforceUserThenRuleThenModelPrecedence()
    {
        var options = new StorageOptions { DataDirectory = Path.Combine(_tempRoot, "attributions") };
        var keyStore = new StaticKeyStore(RandomNumberGenerator.GetBytes(32));
        var factory = new EncryptedSqliteConnectionFactory(options, keyStore);
        await new SqliteDatabaseMaintenanceService(factory).InitializeAsync(CancellationToken.None);
        var events = new SqliteEventRepository(factory, new AesGcmMediaStore(factory, keyStore));
        await events.AppendBatchAsync(
        [
            new ActivityEvent(
                "evt_1",
                OccurredTimestamp.FromInstant(new DateTimeOffset(2026, 12, 10, 9, 0, 0, TimeSpan.Zero), TimeZoneInfo.Utc),
                SourceKind.ScreenFrame,
                "AiAssistant",
                "Project attribution")
        ], CancellationToken.None);
        var repository = new SqliteProjectRepository(factory);
        var projectId = await repository.CreateProjectAsync("AiAssistant", null, CancellationToken.None);
        var ruleId = await repository.CreateRuleAsync(
            projectId,
            ProjectRuleField.AppName,
            ProjectRuleMatch.Contains,
            "AiAssistant",
            100,
            CancellationToken.None);

        Assert.True(await repository.UpsertAsync(
            new ProjectAttribution("evt_1", projectId, ProjectAttributionMethod.Model, null, 0.8),
            CancellationToken.None));
        Assert.True(await repository.UpsertAsync(
            new ProjectAttribution("evt_1", projectId, ProjectAttributionMethod.Rule, ruleId, 1.0),
            CancellationToken.None));
        Assert.False(await repository.UpsertAsync(
            new ProjectAttribution("evt_1", projectId, ProjectAttributionMethod.Model, null, 0.9),
            CancellationToken.None));
        Assert.True(await repository.UpsertAsync(
            new ProjectAttribution("evt_1", projectId, ProjectAttributionMethod.User, null, 1.0),
            CancellationToken.None));
        Assert.False(await repository.UpsertAsync(
            new ProjectAttribution("evt_1", projectId, ProjectAttributionMethod.Rule, ruleId, 1.0),
            CancellationToken.None));

        var stored = (await repository.GetForEventsAsync(["evt_1"], CancellationToken.None))["evt_1"];
        Assert.Equal(ProjectAttributionMethod.User, stored.Method);
    }

    [Fact]
    public async Task UpdateProject_RejectsDuplicateNameCaseInsensitively()
    {
        var options = new StorageOptions { DataDirectory = Path.Combine(_tempRoot, "rename") };
        var factory = new EncryptedSqliteConnectionFactory(
            options,
            new StaticKeyStore(RandomNumberGenerator.GetBytes(32)));
        await new SqliteDatabaseMaintenanceService(factory).InitializeAsync(CancellationToken.None);
        var repository = new SqliteProjectRepository(factory);
        await repository.CreateProjectAsync("Alpha", null, CancellationToken.None);
        var beta = await repository.CreateProjectAsync("Beta", null, CancellationToken.None);

        await Assert.ThrowsAsync<ArgumentException>(() => repository.UpdateProjectAsync(
            beta,
            "alpha",
            description: null,
            archived: false,
            CancellationToken.None));
    }

    [Fact]
    public async Task CreateRule_RejectsInvalidRegexAndDuplicateProjectName()
    {
        var options = new StorageOptions { DataDirectory = Path.Combine(_tempRoot, "validation") };
        var factory = new EncryptedSqliteConnectionFactory(options, new StaticKeyStore(RandomNumberGenerator.GetBytes(32)));
        await new SqliteDatabaseMaintenanceService(factory).InitializeAsync(CancellationToken.None);
        var repository = new SqliteProjectRepository(factory);
        var projectId = await repository.CreateProjectAsync("Alpha", null, CancellationToken.None);

        await Assert.ThrowsAsync<ArgumentException>(() => repository.CreateRuleAsync(
            projectId,
            ProjectRuleField.WindowTitle,
            ProjectRuleMatch.Regex,
            "[",
            0,
            CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            repository.CreateProjectAsync("alpha", null, CancellationToken.None));
    }
}
