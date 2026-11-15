using Microsoft.AspNetCore.Mvc;
using NuvioDownloader.Application.Movies;

namespace NuvioDownloader.Web.Api;

[ApiController, Route("api/v1/library")]
public sealed class LibraryController(MovieLibraryService movies) : ControllerBase
{
    [HttpGet("status")]
    public async Task<IActionResult> Status(CancellationToken ct) => Ok(await movies.GetStatusAsync(ct));
    [HttpPost("checks")]
    public async Task<IActionResult> Check(CancellationToken ct) => Accepted(value: await movies.CheckNowAsync(ct));
}
