using Npgsql;
using NpgsqlTypes;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;

namespace FeedbackTool.Endpoints;

[Route("api/v1/projects/{projectId}")]
public sealed class ProjectExtrasApiController(IConfiguration configuration) : ApiControllerBase
{
    private string Cs => configuration.GetConnectionString("DefaultConnection") ??
                         throw new InvalidOperationException("Database connection is not configured.");

    [HttpGet("analytics/responses-by-week")]
    public async Task<IActionResult> Weeks(string projectId, int? weeks, DateOnly? from, DateOnly? to, string? group,
        CancellationToken ct)
    {
        if (weeks is < 1 or > 52 || !FiltersValid(from, to, group)) return BadRequestError("Invalid query parameters.");
        if (!await Exists(projectId, ct)) return NotFoundError($"Project {projectId} not found");
        var n = weeks ?? 6;
        const string sql = """
                           with bucket as (select generate_series(date_trunc('week', current_date) - ((@weeks-1) * interval '1 week'), date_trunc('week', current_date), interval '1 week')::date week_start),
                           filtered as (select r.* from responses r where r.project_id=@projectId and r.included_in_analysis and (@from is null or r.submitted_at>=@from) and (@to is null or r.submitted_at<@to + interval '1 day') and (@group is null or coalesce(r.respondent_role,r.respondent_group)=@group))
                           select b.week_start, coalesce(f.respondent_role,f.respondent_group), count(f.id)::int from bucket b left join filtered f on f.submitted_at>=b.week_start and f.submitted_at<b.week_start+interval '1 week' group by 1,2 order by 1;
                           """;
        // One row per week and role; a week with no responses comes back once with a null role.
        var weekCounts = new List<(string Week, Dictionary<string, int> Counts)>();
        await using var c = new NpgsqlConnection(Cs);
        await c.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand(sql, c);
        AddFilters(cmd, projectId, from, to, group);
        cmd.Parameters.AddWithValue("weeks", n);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            var week = DateOnly.FromDateTime(r.GetDateTime(0)).ToString("yyyy-MM-dd");
            if (weekCounts.Count == 0 || weekCounts[^1].Week != week)
                weekCounts.Add((week, Data.RespondentGroups.All.ToDictionary(g => g, _ => 0)));
            if (!r.IsDBNull(1))
            {
                var counts = weekCounts[^1].Counts;
                var role = counts.ContainsKey(r.GetString(1)) ? r.GetString(1) : Data.RespondentGroups.Other;
                counts[role] += r.GetInt32(2);
            }
        }
        return Ok(new { weeks = weekCounts.Select(w => new { weekStart = w.Week, counts = w.Counts }) });
    }

    [HttpGet("surveys")]
    public async Task<IActionResult> Surveys(string projectId, CancellationToken ct)
    {
        if (!await Exists(projectId, ct)) return NotFoundError($"Project {projectId} not found");
        const string sql =
            """select s.id,s.name,s.source,s.status,s.created_at,count(r.id)::int,count(r.id) filter(where r.analyzed_at is not null)::int,count(distinct r.vendor_id)::int,max(r.submitted_at) from surveys s left join responses r on r.survey_id=s.id where s.project_id=@projectId group by s.id,s.name,s.source,s.status,s.created_at order by s.created_at desc;""";
        var items = new List<object>();
        await using var c = new NpgsqlConnection(Cs);
        await c.OpenAsync(ct);
        // Responses per survey and role.
        var roles = new Dictionary<string, Dictionary<string, int>>();
        await using (var rc = new NpgsqlCommand("select r.survey_id, coalesce(r.respondent_role,r.respondent_group), count(*)::int from responses r join surveys s on s.id=r.survey_id where s.project_id=@projectId group by 1,2", c))
        {
            rc.Parameters.AddWithValue("projectId", projectId);
            await using var rr = await rc.ExecuteReaderAsync(ct);
            while (await rr.ReadAsync(ct))
            {
                if (!roles.TryGetValue(rr.GetString(0), out var counts))
                    roles[rr.GetString(0)] = counts = Data.RespondentGroups.All.ToDictionary(g => g, _ => 0);
                var role = counts.ContainsKey(rr.GetString(1)) ? rr.GetString(1) : Data.RespondentGroups.Other;
                counts[role] += rr.GetInt32(2);
            }
        }
        await using var cmd = new NpgsqlCommand(sql, c);
        cmd.Parameters.AddWithValue("projectId", projectId);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            items.Add(new
            {
                id = r.GetString(0), name = r.GetString(1), source = r.GetString(2), status = r.GetString(3),
                createdAt = r.GetFieldValue<DateTimeOffset>(4), responseCount = r.GetInt32(5),
                analyzedCount = r.GetInt32(6), vendorCount = r.GetInt32(7),
                lastResponseAt = r.IsDBNull(8) ? (DateTimeOffset?)null : r.GetFieldValue<DateTimeOffset>(8),
                groups = roles.TryGetValue(r.GetString(0), out var g) ? g : Data.RespondentGroups.All.ToDictionary(k => k, _ => 0)
            });
        return Ok(new { items, total = items.Count });
    }

    [HttpGet("graph")]
    public async Task<IActionResult> Graph(string projectId, DateOnly? from, DateOnly? to, string? group,
        CancellationToken ct)
    {
        if (!FiltersValid(from, to, group)) return BadRequestError("Invalid query parameters.");
        if (!await Exists(projectId, ct)) return NotFoundError($"Project {projectId} not found");
        await using var c = new NpgsqlConnection(Cs);
        await c.OpenAsync(ct);
        var responses = await ReadResponses(c, projectId, from, to, group, ct);
        const string fsql =
            """select f.id,f.name,count(o.vendor_id)::int,(select count(*)::int from vendors where project_id=@projectId),coalesce(array_agg(o.vendor_id) filter(where o.vendor_id is not null),array[]::text[]),f.source from features f left join vendor_offerings o on o.feature_id=f.id where f.project_id=@projectId group by f.id,f.name,f.source having (@group is null and (count(o.vendor_id)>0 or f.source='manual')) or exists(select 1 from mentions m join responses r on r.id=m.response_id where m.feature_id=f.id and r.project_id=@projectId and r.included_in_analysis and (@from is null or r.submitted_at>=@from) and (@to is null or r.submitted_at<@to+interval '1 day') and (@group is null or coalesce(r.respondent_role,r.respondent_group)=@group)) or exists(select 1 from feedback_entries e where e.feature_id=f.id and e.project_id=@projectId and (@from is null or e.created_at>=@from) and (@to is null or e.created_at<@to+interval '1 day') and (@group is null or coalesce(e.respondent_role,e.respondent_group)=@group));""";
        var features = new List<object>();
        await using (var cmd = new NpgsqlCommand(fsql, c))
        {
            AddFilters(cmd, projectId, from, to, group);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var offered = r.GetInt32(2);
                var total = r.GetInt32(3);
                features.Add(new
                {
                    id = r.GetString(0), name = r.GetString(1),
                    coverage = offered == 0 ? "none" : offered == total ? "all" : "some",
                    vendorIds = r.GetFieldValue<string[]>(4),
                    source = r.GetString(5)
                });
            }
        }

        var vendors = new List<object>();
        await using (var cmd = new NpgsqlCommand(
                         "select id,name from vendors where project_id=@projectId order by name", c))
        {
            cmd.Parameters.AddWithValue("projectId", projectId);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) vendors.Add(new { id = r.GetString(0), name = r.GetString(1) });
        }

        const string lsql =
            """select m.response_id,m.feature_id,m.kind from mentions m join responses r on r.id=m.response_id where r.project_id=@projectId and r.included_in_analysis and (@from is null or r.submitted_at>=@from) and (@to is null or r.submitted_at<@to+interval '1 day') and (@group is null or coalesce(r.respondent_role,r.respondent_group)=@group);""";
        var links = new List<object>();
        await using (var cmd = new NpgsqlCommand(lsql, c))
        {
            AddFilters(cmd, projectId, from, to, group);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                links.Add(new { responseId = r.GetString(0), featureId = r.GetString(1), kind = r.GetString(2) });
        }

        // Likes / dislikes / wants admins entered by hand (feature page "Added by admins"); the map draws them from one "Admins" node.
        const string msql =
            """select e.id,e.feature_id,e.kind,e.respondent_role,v.id,v.name,e.note,u.id,u.name,e.created_at from feedback_entries e left join vendors v on v.id=e.vendor_id left join users u on u.id=e.created_by where e.project_id=@projectId and (@from is null or e.created_at>=@from) and (@to is null or e.created_at<@to+interval '1 day') and (@group is null or coalesce(e.respondent_role,e.respondent_group)=@group) order by e.created_at desc,e.id desc;""";
        var manual = new List<object>();
        await using (var cmd = new NpgsqlCommand(msql, c))
        {
            AddFilters(cmd, projectId, from, to, group);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                manual.Add(new
                {
                    id = r.GetString(0), featureId = r.GetString(1), kind = r.GetString(2), group = r.GetString(3),
                    vendor = r.IsDBNull(4) ? null : new { id = r.GetString(4), name = r.GetString(5) },
                    note = r.GetString(6),
                    createdBy = r.IsDBNull(7) ? null : new { id = r.GetString(7), name = r.GetString(8) },
                    createdAt = r.GetFieldValue<DateTimeOffset>(9)
                });
        }

        return Ok(new { responses, features, vendors, links, manual });
    }

    [HttpGet("activity")]
    public async Task<IActionResult> Activity(string projectId, int? limit, CancellationToken ct)
    {
        if (limit is < 1 or > 100) return BadRequestError("limit must be between 1 and 100.");
        if (!await Exists(projectId, ct)) return NotFoundError($"Project {projectId} not found");
        var n = limit ?? 10;
        var items = new List<object>();
        const string sql =
            """select a.id,a.type,a.occurred_at,a.response_id,a.feature_id,a.feature_ids,coalesce(r.respondent_role,r.respondent_group),v.id,v.name,f.id,f.name from activity_events a left join responses r on r.id=a.response_id left join vendors v on v.id=r.vendor_id left join features f on f.id=a.feature_id where a.project_id=@projectId and (a.response_id is null or r.included_in_analysis) order by a.occurred_at desc limit @limit;""";
        await using var c = new NpgsqlConnection(Cs);
        await c.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand(sql, c);
        cmd.Parameters.AddWithValue("projectId", projectId);
        cmd.Parameters.AddWithValue("limit", n);
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            while (await r.ReadAsync(ct))
            {
                var id = r.GetString(0);
                var type = r.GetString(1);
                var at = r.GetFieldValue<DateTimeOffset>(2);
                if (type == "response.submitted")
                    items.Add(new
                    {
                        id, type, occurredAt = at,
                        response = new
                        {
                            id = r.GetString(3), group = r.GetString(6),
                            vendor = new { id = r.GetString(7), name = r.GetString(8) }
                        }
                    });
                else if (type == "gap.detected")
                    items.Add(new
                        { id, type, occurredAt = at, feature = new { id = r.GetString(9), name = r.GetString(10) } });
                else
                {
                    var ids = r.IsDBNull(5)
                        ? Array.Empty<string>()
                        : JsonSerializer.Deserialize<string[]>(r.GetString(5)) ?? [];
                    items.Add(new
                    {
                        id, type, occurredAt = at, responseId = r.IsDBNull(3) ? null : r.GetString(3),
                        features = ids.Select(x => new { id = x, name = x })
                    });
                }
            }
        }

        var total = await CountActivity(c, projectId, ct);
        return Ok(new { items, total });
    }

    private async Task<List<object>> ReadResponses(NpgsqlConnection c, string projectId, DateOnly? from, DateOnly? to,
        string? group, CancellationToken ct)
    {
        const string sql =
            """select r.id,r.survey_id,coalesce(r.respondent_role,r.respondent_group),v.id,v.name,r.submitted_at,r.likes,r.dislikes,r.wants,r.analyzed_at is not null from responses r join vendors v on v.id=r.vendor_id where r.project_id=@projectId and r.included_in_analysis and (@from is null or r.submitted_at>=@from) and (@to is null or r.submitted_at<@to+interval '1 day') and (@group is null or coalesce(r.respondent_role,r.respondent_group)=@group) order by r.submitted_at desc;""";
        var list = new List<object>();
        await using var cmd = new NpgsqlCommand(sql, c);
        AddFilters(cmd, projectId, from, to, group);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            list.Add(new
            {
                id = r.GetString(0), surveyId = r.GetString(1), group = r.GetString(2),
                vendor = new { id = r.GetString(3), name = r.GetString(4) },
                submittedAt = r.GetFieldValue<DateTimeOffset>(5), likes = r.GetString(6), dislikes = r.GetString(7),
                wants = r.GetString(8), analyzed = r.GetBoolean(9)
            });
        return list;
    }

    private async Task<int> CountActivity(NpgsqlConnection c, string id, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("select count(*) from activity_events a left join responses r on r.id=a.response_id where a.project_id=@id and (a.response_id is null or r.included_in_analysis)", c);
        cmd.Parameters.AddWithValue("id", id);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct));
    }

    private async Task<bool> Exists(string id, CancellationToken ct)
    {
        await using var c = new NpgsqlConnection(Cs);
        await c.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand("select exists(select 1 from projects where id=@id)", c);
        cmd.Parameters.AddWithValue("id", id);
        return (bool)(await cmd.ExecuteScalarAsync(ct) ?? false);
    }

    private static bool FiltersValid(DateOnly? from, DateOnly? to, string? group) =>
        (from is null || to is null || from <= to) && Data.RespondentGroups.IsValid(group);

    private static void AddFilters(NpgsqlCommand cmd, string id, DateOnly? from, DateOnly? to, string? group)
    {
        cmd.Parameters.AddWithValue("projectId", id);
        cmd.Parameters.Add(new NpgsqlParameter("from", NpgsqlDbType.TimestampTz) { Value = from is null ? DBNull.Value : new DateTimeOffset(from.Value.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero) });
        cmd.Parameters.Add(new NpgsqlParameter("to", NpgsqlDbType.TimestampTz) { Value = to is null ? DBNull.Value : new DateTimeOffset(to.Value.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero) });
        cmd.Parameters.Add(new NpgsqlParameter("group", NpgsqlDbType.Text) { Value = (object?)group ?? DBNull.Value });
    }
}
