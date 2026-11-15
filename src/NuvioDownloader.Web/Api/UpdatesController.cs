using Microsoft.AspNetCore.Mvc;
using NuvioDownloader.Core.Abstractions;
using NuvioDownloader.Core.Settings;

namespace NuvioDownloader.Web.Api;

[ApiController, Route("api/v1/updates")]
public sealed class UpdatesController(IUpdateControlClient updates) : ControllerBase
{
    [HttpGet("status")]
    public async Task<IActionResult> Status(CancellationToken ct) => Ok(await updates.ReadStatusAsync(ct));
    [HttpPost("checks")]
    public async Task<IActionResult> Check(CancellationToken ct) => Accepted(value: new { requestId = await updates.RequestCheckAsync(ct), status = "Requested" });
    [HttpPost("applications")]
    public async Task<IActionResult> Apply([FromBody] UpdateApply input, CancellationToken ct) => Accepted(value: new { requestId = await updates.RequestApplyAsync(input.Digest, ct), status = "Requested" });
    public sealed record UpdateApply(string Digest);
}
