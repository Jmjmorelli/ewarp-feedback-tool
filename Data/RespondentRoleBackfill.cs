using System.Text.Json;
using Npgsql;

namespace FeedbackTool.Data;

/// <summary>
/// On startup, re-reads each saved response's role from its raw survey answers with the current
/// <see cref="RespondentGroups.FromRole"/> rules, and fixes any that changed. Responses saved before the
/// rules knew "CommOps", "PAs" or "PDs" were stored as "other"; this puts them in their real group.
/// Safe to run every time: it only updates rows whose role differs.
/// </summary>
public sealed class RespondentRoleBackfill(IConfiguration configuration, ILogger<RespondentRoleBackfill> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        try
        {
            var cs = configuration.GetConnectionString("DefaultConnection");
            if (string.IsNullOrWhiteSpace(cs)) return;
            await using var c = new NpgsqlConnection(cs);
            await c.OpenAsync(ct);

            var changes = new List<(string Id, string Role)>();
            await using (var cmd = new NpgsqlCommand("""
                select r.id, r.respondent_role, s.answers::text
                from responses r join survey_submissions s on s.id = r.raw_submission_id
                """, c))
            await using (var r = await cmd.ExecuteReaderAsync(ct))
            {
                while (await r.ReadAsync(ct))
                {
                    using var answers = JsonDocument.Parse(r.GetString(2));
                    var role = RespondentGroups.FromAnswers(answers.RootElement);
                    if (r.IsDBNull(1) || r.GetString(1) != role) changes.Add((r.GetString(0), role));
                }
            }

            foreach (var (id, role) in changes)
            {
                await using var update = new NpgsqlCommand(
                    "update responses set respondent_role=@role, respondent_group=@group where id=@id", c);
                update.Parameters.AddWithValue("id", id);
                update.Parameters.AddWithValue("role", role);
                update.Parameters.AddWithValue("group", RespondentGroups.Legacy(role));
                await update.ExecuteNonQueryAsync(ct);
            }
            if (changes.Count > 0) logger.LogInformation("Respondent roles: updated {Count} responses", changes.Count);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { logger.LogError(ex, "Respondent role backfill failed"); }
    }
}
