using System.ComponentModel.DataAnnotations;
using System.Globalization;
using Microsoft.AspNetCore.Mvc;
using PersonalFinance.Api.Http;
using PersonalFinance.BuildingBlocks.Application.Messaging;
using PersonalFinance.BuildingBlocks.Domain;
using PersonalFinance.Modules.Integrations.Application;
using PersonalFinance.Modules.Integrations.Domain;

namespace PersonalFinance.Api.Controllers.Integrations;

public sealed class MapBluecoinsAccountRequest
{
    /// <summary>The id of the account in Bluecoins, as the preview gives it.</summary>
    [Required, RegularExpression("^-?[0-9]{1,18}$")]
    public string? ExternalId { get; init; }

    /// <summary>One of the person's accounts. Left out with nothing to create, the choice is taken back.</summary>
    public Guid? AccountId { get; init; }

    /// <summary>An empty account to open for it.</summary>
    public NewBluecoinsAccountRequest? Create { get; init; }
}

public sealed class NewBluecoinsAccountRequest
{
    [Required, StringLength(120, MinimumLength = 1)]
    public string? Name { get; init; }

    [Required]
    public NewAccountType? Type { get; init; }

    [Required, StringLength(3, MinimumLength = 3)]
    public string? Currency { get; init; }
}

public sealed class NewBluecoinsCategoryRequest
{
    [Required, StringLength(120, MinimumLength = 1)]
    public string? Name { get; init; }

    /// <summary>The category it goes under, created too when missing.</summary>
    [StringLength(120)]
    public string? Group { get; init; }
}

public sealed class ConnectBluecoinsRequest
{
    /// <summary>The address of the folder in Google Drive, or its id.</summary>
    [Required, StringLength(500)]
    public string? Folder { get; init; }
}

public sealed class TurnBluecoinsRequest
{
    [Required]
    public bool? IsEnabled { get; init; }
}

public sealed class RequestBluecoinsSyncRequest
{
    /// <summary>What to do with what looks already registered here. Left out, it waits.</summary>
    public BluecoinsMatches? Matches { get; init; }

    /// <summary>The number of movements that would be taken away, as the preview tells it.</summary>
    [Range(0, int.MaxValue)]
    public int? ConfirmedRemovals { get; init; }
}

public sealed class MapBluecoinsCategoryRequest
{
    /// <summary>The id of the category in Bluecoins, as the preview gives it.</summary>
    [Required, RegularExpression("^-?[0-9]{1,18}$")]
    public string? ExternalId { get; init; }

    /// <summary>Whether it is for the income or for the expenses of that category: there, one may have both.</summary>
    [Required]
    public bool? IsIncome { get; init; }

    /// <summary>One of the person's categories. Left out with nothing to create, the choice is taken back.</summary>
    public Guid? CategoryId { get; init; }

    /// <summary>A category to create for it, or to take when the person already has one with that name.</summary>
    public NewBluecoinsCategoryRequest? Create { get; init; }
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
                    request.Accounts.Select(account => new BluecoinsAccountChoice(
                        Id(account.ExternalId), account.AccountId,
                        account.Create is { } opened ? new BluecoinsNewAccount(opened.Name!, opened.Type!.Value, opened.Currency!) : null)).ToList(),
                    request.Categories.Select(category => new BluecoinsCategoryChoice(
                        Id(category.ExternalId), category.IsIncome!.Value, category.CategoryId,
                        category.Create is { } created ? new BluecoinsNewCategory(created.Name!, created.Group ?? string.Empty) : null)).ToList()),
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

    /// <summary>Whether the folder of Google Drive is connected, and how the last look at it went.</summary>
    [HttpGet("connection", Name = "GetBluecoinsConnection")]
    [ProducesResponseType<BluecoinsConnectionResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> GetConnection(
        Guid workspaceId, [FromServices] IQueryHandler<GetBluecoinsConnectionQuery, BluecoinsConnectionResponse> handler, CancellationToken cancellationToken) =>
        ToActionResult(await handler.HandleAsync(new GetBluecoinsConnectionQuery(), cancellationToken), Ok);

    /// <summary>Sets the folder the copy is in. Another folder, like one of another account of Google, has to be verified again.</summary>
    [HttpPut("connection", Name = "ConnectBluecoins")]
    [ProducesResponseType<BluecoinsConnectionResponse>(StatusCodes.Status200OK)]
    [Problem(StatusCodes.Status409Conflict)]
    [Problem(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Connect(
        Guid workspaceId, ConnectBluecoinsRequest request, [FromServices] ICommandHandler<ConnectBluecoinsCommand, BluecoinsConnectionResponse> handler,
        CancellationToken cancellationToken) =>
        ToActionResult(await handler.HandleAsync(new ConnectBluecoinsCommand(request.Folder), cancellationToken), Ok);

    /// <summary>Turns the synchronisation on or off. Off, the folder is not looked at and what was brought stays.</summary>
    [HttpPatch("connection", Name = "TurnBluecoins")]
    [ProducesResponseType<BluecoinsConnectionResponse>(StatusCodes.Status200OK)]
    [Problem(StatusCodes.Status409Conflict)]
    [Problem(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Turn(
        Guid workspaceId, TurnBluecoinsRequest request, [FromServices] ICommandHandler<TurnBluecoinsCommand, BluecoinsConnectionResponse> handler,
        CancellationToken cancellationToken) =>
        ToActionResult(await handler.HandleAsync(new TurnBluecoinsCommand(request.IsEnabled!.Value), cancellationToken), Ok);

    /// <summary>Looks inside the folder for the one with the code, which shows that it belongs to who asks.</summary>
    [HttpPost("connection/verify", Name = "VerifyBluecoinsFolder")]
    [ProducesResponseType<BluecoinsConnectionResponse>(StatusCodes.Status200OK)]
    [Problem(StatusCodes.Status409Conflict)]
    [Problem(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Verify(
        Guid workspaceId, [FromServices] ICommandHandler<VerifyBluecoinsFolderCommand, BluecoinsConnectionResponse> handler, CancellationToken cancellationToken) =>
        ToActionResult(await handler.HandleAsync(new VerifyBluecoinsFolderCommand(), cancellationToken), Ok);

    /// <summary>What the copy in the folder would change now. Nothing is written, and the copy is not kept.</summary>
    [HttpGet("connection/preview", Name = "PreviewBluecoinsFolder")]
    [ProducesResponseType<BluecoinsPreviewResponse>(StatusCodes.Status200OK)]
    [Problem(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> PreviewFolder(
        Guid workspaceId, [FromServices] IQueryHandler<PreviewBluecoinsFolderQuery, BluecoinsPreviewResponse> handler, CancellationToken cancellationToken) =>
        ToActionResult(await handler.HandleAsync(new PreviewBluecoinsFolderQuery(), cancellationToken), Ok);

    /// <summary>
    /// Asks to synchronise now. It is done in the background within a minute; the first time, it is also the go-ahead
    /// to do it on its own from then on.
    /// </summary>
    [HttpPost("connection/sync", Name = "RequestBluecoinsSync")]
    [ProducesResponseType<BluecoinsConnectionResponse>(StatusCodes.Status202Accepted)]
    [Problem(StatusCodes.Status409Conflict)]
    [Problem(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> RequestSync(
        Guid workspaceId, RequestBluecoinsSyncRequest request, [FromServices] ICommandHandler<RequestBluecoinsSyncCommand, BluecoinsConnectionResponse> handler,
        CancellationToken cancellationToken) =>
        ToActionResult(
            await handler.HandleAsync(new RequestBluecoinsSyncCommand(request.Matches ?? BluecoinsMatches.Hold, request.ConfirmedRemovals), cancellationToken), Accepted);

    /// <summary>
    /// Starts or stops writing in Bluecoins what the person registers here. Only new income, expenses and transfers go;
    /// once there, they are corrected there. The folder has to be shared to edit.
    /// </summary>
    [HttpPut("connection/writing", Name = "TurnBluecoinsWriting")]
    [ProducesResponseType<BluecoinsConnectionResponse>(StatusCodes.Status200OK)]
    [Problem(StatusCodes.Status409Conflict)]
    [Problem(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> TurnWriting(
        Guid workspaceId, TurnBluecoinsRequest request, [FromServices] ICommandHandler<TurnBluecoinsWritingCommand, BluecoinsConnectionResponse> handler,
        CancellationToken cancellationToken) =>
        ToActionResult(await handler.HandleAsync(new TurnBluecoinsWritingCommand(request.IsEnabled!.Value), cancellationToken), Ok);

    /// <summary>What was registered here and the phone does not have yet, and what cannot go and why.</summary>
    [HttpGet("connection/outgoing", Name = "ListBluecoinsOutgoing")]
    [ProducesResponseType<IReadOnlyList<BluecoinsOutgoingResponse>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Outgoing(
        Guid workspaceId, [FromServices] IQueryHandler<ListBluecoinsOutgoingQuery, IReadOnlyList<BluecoinsOutgoingResponse>> handler, CancellationToken cancellationToken) =>
        ToActionResult(await handler.HandleAsync(new ListBluecoinsOutgoingQuery(), cancellationToken), Ok);

    /// <summary>The last copies of the phone, kept from before writing in them.</summary>
    [HttpGet("connection/originals", Name = "ListBluecoinsOriginals")]
    [ProducesResponseType<IReadOnlyList<BluecoinsOriginalResponse>>(StatusCodes.Status200OK)]
    public async Task<IActionResult> Originals(
        Guid workspaceId, [FromServices] IQueryHandler<ListBluecoinsOriginalsQuery, IReadOnlyList<BluecoinsOriginalResponse>> handler, CancellationToken cancellationToken) =>
        ToActionResult(await handler.HandleAsync(new ListBluecoinsOriginalsQuery(), cancellationToken), Ok);

    /// <summary>One of those copies, to restore it in the phone.</summary>
    [HttpGet("connection/originals/{originalId:guid}", Name = "DownloadBluecoinsOriginal")]
    [ProducesResponseType<FileContentResult>(StatusCodes.Status200OK, "application/octet-stream")]
    public async Task<IActionResult> Original(
        Guid workspaceId, Guid originalId, [FromServices] IQueryHandler<GetBluecoinsOriginalQuery, BluecoinsOriginal> handler, CancellationToken cancellationToken) =>
        ToActionResult(
            await handler.HandleAsync(new GetBluecoinsOriginalQuery(originalId), cancellationToken),
            original => File(original.Content, "application/octet-stream", $"Bluecoins_{original.CopiedAt:yyyy-MM-dd_HH_mm_ss}.fydb"));

    private static long Id(string? externalId) => long.Parse(externalId!, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);

    private async Task<byte[]> ReadBodyAsync(CancellationToken cancellationToken)
    {
        using var content = new MemoryStream();
        await Request.Body.CopyToAsync(content, cancellationToken);
        return content.ToArray();
    }
}
