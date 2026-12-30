using Microsoft.AspNetCore.Mvc;

namespace Listenarr.Api.Features.Library;

[ApiController]
[Route("api/v{version:apiVersion}/library/{audiobookId:int}/search-history")]
[Tags("Library")]
public sealed class AutomaticSearchDiagnosticsController(
    IAutomaticSearchDiagnosticQueryService queryService) : ControllerBase
{
    [HttpPost("~/api/v{version:apiVersion}/library/search-checks")]
    public async Task<IActionResult> LatestChecks([FromBody] int[] ids,
        [FromServices] IAutomaticSearchDiagnosticRepository repository, CancellationToken ct)
    {
        if (ids.Length > 250) return BadRequest();
        var checks = await repository.LatestChecksAsync(ids, ct);
        return Ok(checks.Select(d => d with
        {
            SearchTimestamp = DateTime.SpecifyKind(d.SearchTimestamp, DateTimeKind.Utc),
            NextRetryAt = d.NextRetryAt is DateTime retry ? DateTime.SpecifyKind(retry, DateTimeKind.Utc) : null
        }));
    }

    [HttpGet]
    public async Task<IActionResult> GetRecent(
        int audiobookId,
        [FromQuery] int limit = 25,
        CancellationToken cancellationToken = default)
    {
        var records = await queryService.GetRecentAsync(audiobookId, limit, cancellationToken);
        return records is null ? NotFound() : Ok(records);
    }
}
