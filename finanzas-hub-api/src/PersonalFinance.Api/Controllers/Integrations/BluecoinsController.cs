using System.ComponentModel.DataAnnotations;
using System.Globalization;
using Microsoft.AspNetCore.Mvc;
using PersonalFinance.Api.Http;
using PersonalFinance.BuildingBlocks.Application.Messaging;
using PersonalFinance.BuildingBlocks.Domain;
using PersonalFinance.Modules.Integrations.Application;

namespace PersonalFinance.Api.Controllers.Integrations;

public sealed class MapBluecoinsAccountRequest
{
    /// <summary>The id of the account in Bluecoins, as the preview gives it.</summary>
    [Required, RegularExpression("^-?[0-9]{1,18}$")]
    public string? ExternalId { get; init; }

    /// <summary>One of the person's accounts. Left out, the choice is taken back.</summary>
    public Guid? AccountId { get; init; }
}

public sealed class MapBluecoinsCategoryRequest
{
    /// <summary>The id of the category in Bluecoins, as the preview gives it.</summary>
    [Required, RegularExpression("^-?[0-9]{1,18}$")]
    public string? ExternalId { get; init; }

    /// <summary>Whether it is for the income or for the expenses of that category: there, one may have both.</summary>
    [Required]
    public bool? IsIncome { get; init; }

    /// <summary>One of the person's categories. Left out, the choice is taken back.</summary>
    public Guid? CategoryId { get; init; }
}

public sealed class MapBluecoinsRequest
{
    [MaxLength(500)]
    public IReadOnlyList<MapBluecoinsAccountRequest> Accounts { get; init; } = [];

    [MaxLength(1000)]
    public IReadOnlyList<MapBluecoinsCategoryRequest> Categories { get; init; } = [];
}

/// <summary>
/// Brings the movements the signed-in person registers in Bluecoins into their own books, from a copy of its database.
/// Bluecoins is where they are corrected; here they can only be read.
/// </summary>
[Tags("Bluecoins")]
[Route("api/v1/workspaces/{workspaceId:guid}/bluecoins")]
[Problem(StatusCodes.Status400BadRequest)]
[Problem(StatusCodes.Status401Unauthorized)]
[Problem(StatusCodes.Status404NotFound)]
public sealed class BluecoinsController : ApiControllerBase
{
    /// <summary>Less than the reader takes: a copy with a year of movements is under half a megabyte.</summary>
    private const int MaxCopyBytes = 8 * 1024 * 1024;

    /// <summary>
    /// What a copy would change, with its accounts and categories and how the balances compare. The body is the copy
    /// itself (<c>.fydb</c>). Nothing is written, and the copy is not kept.
    /// </summary>
    [HttpPost("preview", Name = "PreviewBluecoins")]
    [Consumes("application/octet-stream")]
    [RequestSizeLimit(MaxCopyBytes)]
    [ProducesResponseType<BluecoinsPreviewResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Preview(
        Guid workspaceId, [FromServices] IQueryHandler<PreviewBluecoinsQuery, BluecoinsPreviewResponse> handler, CancellationToken cancellationToken) =>
        ToActionResult(await handler.HandleAsync(new PreviewBluecoinsQuery(await ReadBodyAsync(cancellationToken)), cancellationToken), Ok);

    /// <summary>Says which account and which category of the person each one of Bluecoins is. The ones not named stay as they were.</summary>
    [HttpPut("mappings", Name = "MapBluecoins")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [Problem(StatusCodes.Status409Conflict)]
    [Problem(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Map(
        Guid workspaceId, MapBluecoinsRequest request, [FromServices] ICommandHandler<MapBluecoinsCommand, Unit> handler, CancellationToken cancellationToken) =>
        ToActionResult(
            await handler.HandleAsync(
                new MapBluecoinsCommand(
                    request.Accounts.Select(account => new BluecoinsAccountChoice(Id(account.ExternalId), account.AccountId)).ToList(),
                    request.Categories.Select(category => new BluecoinsCategoryChoice(Id(category.ExternalId), category.IsIncome!.Value, category.CategoryId)).ToList()),
                cancellationToken),
            _ => NoContent());

    /// <summary>
    /// Registers, edits and voids what the copy says. The body is the copy itself. The same copy again changes nothing,
    /// an older one is refused, and so is one that would take away too many movements until that number is confirmed.
    /// </summary>
    /// <param name="copiedAt">When the copy was made: the date the file was last changed.</param>
    /// <param name="matches">What to do with what looks already registered here: hold (when left out), link or register.</param>
    /// <param name="confirmedRemovals">The number of movements that would be taken away, as the preview tells it.</param>
    [HttpPost("sync", Name = "SyncBluecoins")]
    [Consumes("application/octet-stream")]
    [RequestSizeLimit(MaxCopyBytes)]
    [ProducesResponseType<BluecoinsSyncResponse>(StatusCodes.Status200OK)]
    [Problem(StatusCodes.Status409Conflict)]
    [Problem(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Sync(
        Guid workspaceId, [FromQuery, Required] DateTimeOffset? copiedAt, [FromQuery] BluecoinsMatches matches, [FromQuery] int? confirmedRemovals,
        [FromHeader(Name = IdempotencyKeyHeader)] string? idempotencyKey, [FromServices] ICommandHandler<SyncBluecoinsCommand, BluecoinsSyncResponse> handler,
        CancellationToken cancellationToken)
    {
        if (!TryReadIdempotencyKey(idempotencyKey, out var key, out var problem))
        {
            return problem;
        }

        var copy = await ReadBodyAsync(cancellationToken);
        return ToActionResult(await handler.HandleAsync(new SyncBluecoinsCommand(copy, copiedAt!.Value, matches, confirmedRemovals, key), cancellationToken), Ok);
    }

    private static long Id(string? externalId) => long.Parse(externalId!, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);

    private async Task<byte[]> ReadBodyAsync(CancellationToken cancellationToken)
    {
        using var content = new MemoryStream();
        await Request.Body.CopyToAsync(content, cancellationToken);
        return content.ToArray();
    }
}
