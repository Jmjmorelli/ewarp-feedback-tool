using System.Text.Json;
using System.Text.RegularExpressions;

namespace FeedbackTool.Data;

// The respondent's DIU role, read from the survey's role question, so scores can be split per role
// (sponsor 2026-10-22: "count once per role"). Saved in responses.respondent_role; every `group` the API
// returns or filters on is this role. respondent_group keeps the old three values (pm / sponsor / other)
// for rows saved before roles existed. RespondentRoleBackfill re-reads every saved response's role on startup.
public static class RespondentGroups
{
    public const string Other = "other";

    // In the order the survey lists them ("What is your primary role at DIU?"), then the two that don't come from it.
    public static readonly string[] All = ["pm", "congo", "acquisition", "data_cell", "comops", "wit", "pa", "pd", "sponsor", Other];

    // Names shown wherever a group appears (filters, charts, Settings → weights, manual feedback).
    public static readonly IReadOnlyDictionary<string, string> Labels = new Dictionary<string, string>
    {
        ["pm"] = "Project Manager", ["congo"] = "CONGO", ["acquisition"] = "Acquisitions", ["data_cell"] = "Data Cell",
        ["comops"] = "CommOps", ["wit"] = "WIT", ["pa"] = "Portfolio Analyst", ["pd"] = "Portfolio Director",
        ["sponsor"] = "Sponsor's team", [Other] = "Other",
    };

    public static bool IsValid(string? group) => group is null || All.Contains(group);

    public static string Legacy(string role) => role is "pm" or "sponsor" ? role : Other;

    public static string FromAnswers(JsonElement answers)
    {
        foreach (var answer in SurveyAnswerExtractor.EnumerateLeafAnswers(answers))
        {
            if (!answer.Question.Contains("your role", StringComparison.OrdinalIgnoreCase)
                && !answer.Question.Contains("primary role", StringComparison.OrdinalIgnoreCase))
                continue;
            // a multi-select role comes in as a list: the first role picked is the group
            var value = answer.Value.ValueKind switch
            {
                JsonValueKind.String => answer.Value.GetString(),
                JsonValueKind.Array when answer.Value.GetArrayLength() > 0 => answer.Value[0].ToString(),
                _ => null,
            };
            return FromRole(value);
        }
        return Other;
    }

    public static string FromRole(string? role)
    {
        if (string.IsNullOrWhiteSpace(role))
            return Other;
        var text = role.ToLowerInvariant();
        var words = Regex.Split(text, "[^a-z]+").Where(w => w.Length > 0).ToHashSet();
        bool Word(params string[] any) => any.Any(words.Contains);
        bool Phrase(params string[] any) => any.Any(text.Contains);

        if (Word("pm", "pms") || Phrase("project manager", "program manager")) return "pm";
        if (Word("congo") || Phrase("congress")) return "congo";
        if (Phrase("acquisition")) return "acquisition";
        if (Phrase("data cell")) return "data_cell";
        if (Word("commops", "comops") || Phrase("communication", "commercial")) return "comops";
        if (Word("wit") || Phrase("warfighter")) return "wit";
        if (Word("pa", "pas") || Phrase("portfolio analyst")) return "pa";
        if (Word("pd", "pds") || Phrase("portfolio director")) return "pd";
        if (Phrase("sponsor")) return "sponsor";
        return Other;
    }
}
