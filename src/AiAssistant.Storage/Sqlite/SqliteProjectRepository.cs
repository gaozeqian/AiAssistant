using AiAssistant.Application.Ports;
using AiAssistant.Application.UseCases;
using AiAssistant.Core.Domain;
using AiAssistant.Core.ValueObjects;
using Microsoft.Data.Sqlite;

namespace AiAssistant.Storage.Sqlite;

/// <summary>Encrypted project taxonomy and rule storage. Rule matches are computed on demand.</summary>
public sealed class SqliteProjectRepository(
    EncryptedSqliteConnectionFactory connectionFactory,
    IClock? clock = null) : IProjectRepository, IProjectAttributionRepository
{
    private readonly IClock _clock = clock ?? new SystemClock();

    public async Task<IReadOnlyList<ProjectDefinition>> ListProjectsAsync(CancellationToken ct)
    {
        await using var conn = await connectionFactory.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, name, description, archived
            FROM projects
            ORDER BY archived, name COLLATE NOCASE;
            """;
        var items = new List<ProjectDefinition>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            items.Add(ReadProject(reader));
        }

        return items;
    }

    public async Task<IReadOnlyList<ProjectRule>> ListRulesAsync(CancellationToken ct)
    {
        await using var conn = await connectionFactory.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, project_id, field, match, pattern, priority, enabled
            FROM project_rules
            ORDER BY project_id, priority, pattern COLLATE NOCASE;
            """;
        var items = new List<ProjectRule>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            items.Add(ReadRule(reader));
        }

        return items;
    }

    public async Task<string> CreateProjectAsync(string name, string? description, CancellationToken ct)
    {
        var normalizedName = RequireName(name);
        await using var conn = await connectionFactory.OpenConnectionAsync(ct);
        await using (var exists = conn.CreateCommand())
        {
            exists.CommandText = "SELECT 1 FROM projects WHERE name = $name COLLATE NOCASE LIMIT 1;";
            exists.Parameters.AddWithValue("$name", normalizedName);
            if (await exists.ExecuteScalarAsync(ct) is not null)
            {
                throw new ArgumentException($"项目「{normalizedName}」已存在。", nameof(name));
            }
        }

        var id = StableId.Create("prj", _clock.UtcNow);
        var now = _clock.UtcNow.ToUniversalTime().ToString("O");
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO projects (id, name, description, archived, created_at_utc, updated_at_utc)
            VALUES ($id, $name, $description, 0, $created, $updated);
            """;
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$name", normalizedName);
        cmd.Parameters.AddWithValue("$description", (object?)NormalizeDescription(description) ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$created", now);
        cmd.Parameters.AddWithValue("$updated", now);
        await cmd.ExecuteNonQueryAsync(ct);
        return id;
    }

    public async Task<bool> UpdateProjectAsync(
        string projectId,
        string name,
        string? description,
        bool archived,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        var normalizedName = RequireName(name);
        await using var conn = await connectionFactory.OpenConnectionAsync(ct);
        await using (var exists = conn.CreateCommand())
        {
            exists.CommandText = "SELECT 1 FROM projects WHERE name = $name COLLATE NOCASE AND id <> $id LIMIT 1;";
            exists.Parameters.AddWithValue("$name", normalizedName);
            exists.Parameters.AddWithValue("$id", projectId);
            if (await exists.ExecuteScalarAsync(ct) is not null)
            {
                throw new ArgumentException($"项目「{normalizedName}」已存在。", nameof(name));
            }
        }

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE projects
            SET name = $name, description = $description, archived = $archived, updated_at_utc = $updated
            WHERE id = $id;
            """;
        cmd.Parameters.AddWithValue("$id", projectId);
        cmd.Parameters.AddWithValue("$name", normalizedName);
        cmd.Parameters.AddWithValue("$description", (object?)NormalizeDescription(description) ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$archived", archived ? 1 : 0);
        cmd.Parameters.AddWithValue("$updated", _clock.UtcNow.ToUniversalTime().ToString("O"));
        return await cmd.ExecuteNonQueryAsync(ct) > 0;
    }

    public async Task<bool> DeleteProjectAsync(string projectId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        await using var conn = await connectionFactory.OpenConnectionAsync(ct);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct);
        await ExecuteAsync(conn, tx, "DELETE FROM event_project_attributions WHERE project_id = $id;", projectId, ct);
        await ExecuteAsync(conn, tx, "DELETE FROM project_rules WHERE project_id = $id;", projectId, ct);
        var deleted = await ExecuteAsync(conn, tx, "DELETE FROM projects WHERE id = $id;", projectId, ct);
        await tx.CommitAsync(ct);
        return deleted > 0;
    }

    public async Task<string> CreateRuleAsync(
        string projectId,
        ProjectRuleField field,
        ProjectRuleMatch match,
        string pattern,
        int priority,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        var normalizedPattern = RequirePattern(match, pattern);
        var id = StableId.Create("rule", _clock.UtcNow);
        await using var conn = await connectionFactory.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO project_rules (
                id, project_id, field, match, pattern, priority, enabled, created_at_utc
            ) VALUES ($id, $projectId, $field, $match, $pattern, $priority, 1, $created);
            """;
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$projectId", projectId);
        cmd.Parameters.AddWithValue("$field", (int)field);
        cmd.Parameters.AddWithValue("$match", (int)match);
        cmd.Parameters.AddWithValue("$pattern", normalizedPattern);
        cmd.Parameters.AddWithValue("$priority", Math.Clamp(priority, 0, 10_000));
        cmd.Parameters.AddWithValue("$created", _clock.UtcNow.ToUniversalTime().ToString("O"));
        await cmd.ExecuteNonQueryAsync(ct);
        return id;
    }

    public async Task<bool> UpdateRuleAsync(
        string ruleId,
        ProjectRuleField field,
        ProjectRuleMatch match,
        string pattern,
        int priority,
        bool enabled,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ruleId);
        var normalizedPattern = RequirePattern(match, pattern);
        await using var conn = await connectionFactory.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE project_rules
            SET field = $field, match = $match, pattern = $pattern,
                priority = $priority, enabled = $enabled
            WHERE id = $id;
            """;
        cmd.Parameters.AddWithValue("$id", ruleId);
        cmd.Parameters.AddWithValue("$field", (int)field);
        cmd.Parameters.AddWithValue("$match", (int)match);
        cmd.Parameters.AddWithValue("$pattern", normalizedPattern);
        cmd.Parameters.AddWithValue("$priority", Math.Clamp(priority, 0, 10_000));
        cmd.Parameters.AddWithValue("$enabled", enabled ? 1 : 0);
        return await cmd.ExecuteNonQueryAsync(ct) > 0;
    }

    public async Task<bool> DeleteRuleAsync(string ruleId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ruleId);
        await using var conn = await connectionFactory.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM project_rules WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", ruleId);
        return await cmd.ExecuteNonQueryAsync(ct) > 0;
    }

    public async Task<IReadOnlyDictionary<string, ProjectAttribution>> GetForEventsAsync(
        IReadOnlyCollection<string> eventIds,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(eventIds);
        var result = new Dictionary<string, ProjectAttribution>(StringComparer.Ordinal);
        if (eventIds.Count == 0)
        {
            return result;
        }

        await using var conn = await connectionFactory.OpenConnectionAsync(ct);
        foreach (var chunk in eventIds.Distinct(StringComparer.Ordinal).Chunk(400))
        {
            await using var cmd = conn.CreateCommand();
            var names = new string[chunk.Length];
            for (var i = 0; i < chunk.Length; i++)
            {
                names[i] = $"$id{i}";
                cmd.Parameters.AddWithValue(names[i], chunk[i]);
            }

            cmd.CommandText = $"""
                SELECT event_id, project_id, method, rule_id, confidence
                FROM event_project_attributions
                WHERE event_id IN ({string.Join(", ", names)});
                """;
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var item = new ProjectAttribution(
                    reader.GetString(0),
                    reader.GetString(1),
                    (ProjectAttributionMethod)reader.GetInt32(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3),
                    reader.GetDouble(4));
                result[item.EventId] = item;
            }
        }

        return result;
    }

    public async Task<bool> UpsertAsync(ProjectAttribution attribution, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(attribution);
        ArgumentException.ThrowIfNullOrWhiteSpace(attribution.EventId);
        ArgumentException.ThrowIfNullOrWhiteSpace(attribution.ProjectId);

        await using var conn = await connectionFactory.OpenConnectionAsync(ct);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct);

        ProjectAttributionMethod? existingMethod = null;
        await using (var read = conn.CreateCommand())
        {
            read.Transaction = tx;
            read.CommandText = "SELECT method FROM event_project_attributions WHERE event_id = $eventId;";
            read.Parameters.AddWithValue("$eventId", attribution.EventId);
            var value = await read.ExecuteScalarAsync(ct);
            if (value is not null && value is not DBNull)
            {
                existingMethod = (ProjectAttributionMethod)Convert.ToInt32(value, System.Globalization.CultureInfo.InvariantCulture);
            }
        }

        // User beats everything; Rule beats Model. Model may only create or replace Model.
        if (existingMethod == ProjectAttributionMethod.User &&
            attribution.Method != ProjectAttributionMethod.User)
        {
            await tx.RollbackAsync(ct);
            return false;
        }

        if (existingMethod == ProjectAttributionMethod.Rule &&
            attribution.Method == ProjectAttributionMethod.Model)
        {
            await tx.RollbackAsync(ct);
            return false;
        }

        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO event_project_attributions (
                    event_id, project_id, method, rule_id, confidence, updated_at_utc
                ) VALUES ($eventId, $projectId, $method, $ruleId, $confidence, $updated)
                ON CONFLICT(event_id) DO UPDATE SET
                    project_id = excluded.project_id,
                    method = excluded.method,
                    rule_id = excluded.rule_id,
                    confidence = excluded.confidence,
                    updated_at_utc = excluded.updated_at_utc;
                """;
            cmd.Parameters.AddWithValue("$eventId", attribution.EventId);
            cmd.Parameters.AddWithValue("$projectId", attribution.ProjectId);
            cmd.Parameters.AddWithValue("$method", (int)attribution.Method);
            cmd.Parameters.AddWithValue("$ruleId", (object?)attribution.RuleId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$confidence", Math.Clamp(attribution.Confidence, 0, 1));
            cmd.Parameters.AddWithValue("$updated", _clock.UtcNow.ToUniversalTime().ToString("O"));
            await cmd.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);
        return true;
    }

    public async Task<bool> DeleteAsync(string eventId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventId);
        await using var conn = await connectionFactory.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM event_project_attributions WHERE event_id = $eventId;";
        cmd.Parameters.AddWithValue("$eventId", eventId);
        return await cmd.ExecuteNonQueryAsync(ct) > 0;
    }

    private static async Task<int> ExecuteAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sql,
        string id,
        CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("$id", id);
        return await cmd.ExecuteNonQueryAsync(ct);
    }

    private static string RequireName(string name)
    {
        var trimmed = name?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            throw new ArgumentException("项目名不能为空。", nameof(name));
        }

        return trimmed.Length <= 80 ? trimmed : trimmed[..80];
    }

    private static string? NormalizeDescription(string? description)
    {
        var trimmed = description?.Trim();
        return string.IsNullOrEmpty(trimmed)
            ? null
            : trimmed.Length <= 500 ? trimmed : trimmed[..500];
    }

    private static string RequirePattern(ProjectRuleMatch match, string pattern)
    {
        var trimmed = pattern?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            throw new ArgumentException("规则内容不能为空。", nameof(pattern));
        }

        if (trimmed.Length > 500)
        {
            throw new ArgumentException("规则内容不能超过 500 个字符。", nameof(pattern));
        }

        ProjectRuleMatcher.ValidatePattern(match, trimmed);
        return trimmed;
    }

    private static ProjectDefinition ReadProject(SqliteDataReader reader) =>
        new(
            reader.GetString(0),
            reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.GetInt32(3) != 0);

    private static ProjectRule ReadRule(SqliteDataReader reader) =>
        new(
            reader.GetString(0),
            reader.GetString(1),
            (ProjectRuleField)reader.GetInt32(2),
            (ProjectRuleMatch)reader.GetInt32(3),
            reader.GetString(4),
            reader.GetInt32(5),
            reader.GetInt32(6) != 0);
}
