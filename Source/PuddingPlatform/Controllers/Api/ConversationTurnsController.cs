using PuddingChatScope;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using PuddingPlatform.Services;
using Microsoft.AspNetCore.Mvc;
using PuddingCode.Core;
using PuddingCode.Platform;
using PuddingPlatform.Data.Entities;
using PuddingPlatform.Services.AgentChat;

namespace PuddingPlatform.Controllers.Api;

/// <summary>
/// Conversation Turns API — ADR-059。
/// 依赖 4 个独立 Handler，每个 ~15 行。
/// </summary>
[Authorize]
[ApiController]
[WorkspaceEvidenceAccess(workflowSessionsOnly: true)]
[Route("api/v1/conversations")]
public class ConversationTurnsController(
    ScopedChatAccess access,
    ISessionRepository sessions,
    ChannelDevelopmentTrust? trust = null,
    PuddingCode.Runtime.IRuntimeBridgeBindingResolver? bindings = null) : ControllerBase
{
    /// <summary>提交 Turn — POST /{conversationId}/turns</summary>
    [HttpPost("{conversationId}/turns")]
    [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
    public async Task<IActionResult> SubmitTurn(
        [FromRoute] string conversationId,
        [FromBody] SubmitTurnHttpRequest request,
        [FromHeader(Name = "X-Workspace-Id")] string workspaceId,
        [FromServices] ISubmitTurnHandler handler,
        CancellationToken ct)
    {
        request = request.NormalizeImages();
        var validationResult = ValidateSubmitTurn(conversationId, workspaceId, request);
        if (validationResult is not null)
            return validationResult;

        if (!await access.AllowsSubmitAsync(HttpContext, conversationId, workspaceId, request.Recipients.AgentIds!, ct))
            return NotFound();

        var suppliedMetadata = request.Metadata?.Where(p =>
            !string.Equals(p.Key, ChannelDevelopmentTrust.Receipt, StringComparison.OrdinalIgnoreCase)
            && (!ScopedSessionKey.IsTaskSession(conversationId)
                || (!p.Key.StartsWith("message_fabric_", StringComparison.OrdinalIgnoreCase)
                    && !p.Key.StartsWith("gateway_", StringComparison.OrdinalIgnoreCase))))
            .ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal) ?? new();
        suppliedMetadata[ChannelDevelopmentTrust.WebIngress] = "true";
        var command = new SubmitTurnCommand(
            ConversationId: conversationId,
            WorkspaceId: workspaceId,
            UserId: ChatOwner.Authenticated(User) ?? throw new UnauthorizedAccessException("User identity required."),
            ClientRequestId: request.ClientRequestId,
            ClientMessageId: request.ClientMessageId,
            Recipients: request.Recipients,
            Content: request.Content,
            Metadata: suppliedMetadata);

        if (trust != null && command.Recipients.AgentIds is [var agent])
        {
            var session = await sessions.GetAsync(conversationId, ct);
            var workspaceMain = HttpContext.Features.Get<AuthorizedWorkspace>() is { Level: >= WorkspaceAccessPolicy.Write } grant
                && grant.WorkspaceId == workspaceId && grant.Actor == command.UserId
                && AgentMainSessionResolver.IsWorkspaceMain(session, workspaceId, agent);
            if (session?.WorkspaceId == workspaceId && session.AgentInstanceId == agent &&
                session.PrincipalKind is not ("channel" or "bound-channel") &&
                (workspaceMain || session.OwnerUserId == command.UserId || User.IsInRole("admin")))
            {
                var source = new ChannelSender(ChannelDevelopmentTrust.Web, "pudding", workspaceId, command.UserId, false);
                var metadata = new Dictionary<string, string>(command.Metadata ?? new Dictionary<string, string>())
                {
                    [ChannelDevelopmentTrust.Receipt] = trust.Issue(new(workspaceId, agent, conversationId,
                        command.ClientMessageId, command.UserId, command.UserId, source))
                };
                command = command with { Metadata = metadata };
            }
        }

        AcceptanceResult result;
        try
        {
            // Refuse before any artifact I/O. The store checks the actual binding again before writing.
            var count = command.Content.Count(p => string.Equals(p.Type, "image", StringComparison.OrdinalIgnoreCase));
            if (bindings != null && count > 0)
                foreach (var id in command.Recipients.AgentIds!)
                    CliImageAdmission.Check(bindings.Resolve(workspaceId, id, command.UserId).CliDriver, count);
            result = await handler.HandleAsync(command, ct);
        }
        catch (CliImageUnsupportedException ex)
        {
            return BadRequest(new { code = "cli_image_input_unsupported", driver = ex.Driver, message = ex.Message });
        }
        catch (UnauthorizedAccessException) { return Forbid(); }
        catch (PuddingCode.Core.VisionPipelineException visionEx)
        {
            return VisionProblem(visionEx);
        }

        return Accepted(result);
    }

    /// <summary>ADR-077 §9.1：视觉受理失败返回稳定 4xx + 错误码，不静默丢图。</summary>
    private IActionResult VisionProblem(PuddingCode.Core.VisionPipelineException exception)
    {
        var status = exception.Code switch
        {
            VisionErrorCodes.ArtifactMissing => StatusCodes.Status404NotFound,
            VisionErrorCodes.ArtifactForbidden => StatusCodes.Status403Forbidden,
            VisionErrorCodes.RequestLimitExceeded => StatusCodes.Status413PayloadTooLarge,
            _ => StatusCodes.Status400BadRequest,
        };
        return Problem(
            statusCode: status,
            title: exception.Code,
            detail: exception.Message);
    }

    /// <summary>取消 Turn — POST /{conversationId}/turns/{turnId}/cancel</summary>
    [HttpPost("{conversationId}/turns/{turnId}/cancel")]
    public async Task<IActionResult> CancelTurn(
        [FromRoute] string conversationId,
        [FromRoute] string turnId,
        [FromServices] IRequestTurnCancellationHandler handler,
        CancellationToken ct)
    {
        if (!await access.AllowsAsync(HttpContext, conversationId, ChatOperation.Cancel, ct)) return NotFound();
        var command = new RequestTurnCancellationCommand(
            ConversationId: conversationId,
            TurnId: turnId,
            UserId: ResolveUserId(conversationId));
        var result = await handler.HandleAsync(command, ct);
        return Ok(result);
    }

    /// <summary>Steering — POST /{conversationId}/turns/{turnId}/steering</summary>
    [HttpPost("{conversationId}/turns/{turnId}/steering")]
    public async Task<IActionResult> CreateSteering(
        [FromRoute] string conversationId,
        [FromRoute] string turnId,
        [FromBody] SteeringHttpRequest request,
        [FromHeader(Name = "X-Workspace-Id")] string workspaceId,
        [FromServices] ICreateSteeringHandler handler,
        CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        AddRequiredIdError(errors, nameof(conversationId), conversationId, 64);
        AddRequiredIdError(errors, nameof(turnId), turnId, 64);
        AddRequiredIdError(errors, nameof(workspaceId), workspaceId, 64);
        if (string.IsNullOrWhiteSpace(request.Text))
            errors[nameof(request.Text)] = ["Steering text is required."];
        else if (request.Text.Length > 32_768)
            errors[nameof(request.Text)] = ["Steering text cannot exceed 32768 characters."];

        if (errors.Count > 0)
        {
            return ValidationProblem(new ValidationProblemDetails(errors)
            {
                Status = StatusCodes.Status400BadRequest,
                Title = "The steering request is invalid.",
            });
        }

        try
        {
            if (!await access.AllowsAsync(HttpContext, conversationId, ChatOperation.Steer, ct, workspaceId,
                    request.AgentId)) return NotFound();
            var result = await handler.HandleAsync(
                new CreateSteeringCommand(
                    conversationId,
                    turnId,
                    request.Text,
                    Math.Clamp(request.Priority, 0, 1000),
                    ResolveUserId(conversationId))
                {
                    WorkspaceId = workspaceId,
                    AgentId = request.AgentId,
                    SourceQueueItemId = request.SourceQueueItemId,
                },
                ct);
            return Accepted(result);
        }
        catch (InvalidOperationException ex)
        {
            return Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "Steering was not accepted",
                detail: ex.Message);
        }
    }

    private string ResolveUserId(string conversationId) =>
        ChatOwner.ForSession(User, conversationId)
        ?? throw new UnauthorizedAccessException("User identity required.");

    private IActionResult? ValidateSubmitTurn(
        string conversationId,
        string workspaceId,
        SubmitTurnHttpRequest request)
    {
        var errors = new Dictionary<string, string[]>();

        AddRequiredIdError(errors, nameof(conversationId), conversationId, 64);
        AddRequiredIdError(errors, nameof(workspaceId), workspaceId, 64);
        AddRequiredIdError(errors, nameof(request.ClientRequestId), request.ClientRequestId, 64);
        AddRequiredIdError(errors, nameof(request.ClientMessageId), request.ClientMessageId, 64);

        if (!string.Equals(request.Recipients?.Type, "agent", StringComparison.OrdinalIgnoreCase))
        {
            errors["recipients.type"] =
                ["Only explicit agent recipients are supported. Broadcast is not accepted."];
        }

        var agentIds = request.Recipients?.AgentIds?
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToArray() ?? [];
        if (agentIds.Length == 0)
            errors["recipients.agentIds"] = ["At least one explicit agent ID is required."];
        else if (agentIds.Any(id => id.Length > 128))
            errors["recipients.agentIds"] = ["Agent IDs cannot exceed 128 characters."];

        if (request.Content is null || request.Content.Count == 0)
        {
            errors[nameof(request.Content)] = ["At least one content part is required."];
        }
        else
        {
            var contentError = ConversationContentValidator.Validate(request.Content);
            if (contentError is not null)
                errors[nameof(request.Content)] = [contentError];
        }

        return errors.Count == 0
            ? null
            : ValidationProblem(
                new ValidationProblemDetails(errors)
                {
                    Status = StatusCodes.Status400BadRequest,
                    Title = "The conversation turn request is invalid.",
                });
    }

    private static void AddRequiredIdError(
        IDictionary<string, string[]> errors,
        string field,
        string? value,
        int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
            errors[field] = [$"{field} is required."];
        else if (value.Length > maxLength)
            errors[field] = [$"{field} cannot exceed {maxLength} characters."];
    }
}

/// <summary>SubmitTurn HTTP DTO — Controller 层专用。</summary>
public sealed record SubmitTurnHttpRequest
{
    public required string ClientRequestId { get; init; }
    public required string ClientMessageId { get; init; }
    public required RecipientRequest Recipients { get; init; }
    public IReadOnlyList<ContentPart> Content { get; init; } = [];
    public IReadOnlyList<ContentPart>? ContentParts { get; init; }
    public IReadOnlyList<string>? VisualArtifactIds { get; init; }
    /// <summary>附加元数据（如 vision_artifact_id），透传至控制链。</summary>
    public IReadOnlyDictionary<string, string>? Metadata { get; init; }

    internal SubmitTurnHttpRequest NormalizeImages()
    {
        var parts = ContentParts is { Count: > 0 } ? (Content ?? []).Concat(ContentParts).ToList() : Content;
        var hasImages = parts?.Any(p => string.Equals(p?.Type, "image", StringComparison.OrdinalIgnoreCase)) == true;
        var ids = VisualArtifactIds;
        if (!hasImages && ids is not { Count: > 0 } && Metadata is { Count: > 0 })
            ids = ConversationContentValidator.MetadataImageIds(Metadata);
        if (!hasImages && ids is not { Count: > 0 }) return this with { Content = parts ?? [] };

        // An image-only composer can still submit an empty text placeholder. Keep
        // text-only validation strict and never synthesize text in the stored message.
        var normalized = new List<ContentPart>(parts ?? []);
        normalized.RemoveAll(p => p != null && string.Equals(p.Type, "text", StringComparison.OrdinalIgnoreCase)
            && string.IsNullOrWhiteSpace(p.Text));
        if (ids is { Count: > 0 })
        {
            var seen = normalized.Where(p => string.Equals(p?.Type, "image", StringComparison.OrdinalIgnoreCase))
                .Select(p => p.ArtifactId).ToHashSet(StringComparer.Ordinal);
            foreach (var id in ids)
                if (!seen.Contains(id)) normalized.Add(new ContentPart { Type = "image", ArtifactId = id });
        }
        return this with { Content = normalized };
    }
}

/// <summary>Steering HTTP DTO — Controller 层专用。</summary>
public sealed record SteeringHttpRequest
{
    public required string Text { get; init; }
    public int Priority { get; init; } = 100;
    public string? AgentId { get; init; }
    public string? SourceQueueItemId { get; init; }
}
