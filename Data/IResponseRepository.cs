using FeedbackTool.Models;

namespace FeedbackTool.Data;

public interface IResponseRepository
{
    // includeNames: fill RespondentName from the raw submission. Pass true only for admins.
    Task<ResponseListDto?> ListAsync(string projectId, ResponseListQuery query, bool includeNames, CancellationToken cancellationToken);
    Task<ResponseDetailDto?> GetAsync(string projectId, string responseId, bool includeExcluded, bool includeNames, CancellationToken cancellationToken);
}
