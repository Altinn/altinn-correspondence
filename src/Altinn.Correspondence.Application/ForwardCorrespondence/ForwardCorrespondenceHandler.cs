using System.Security.Claims;
using System.Text.RegularExpressions;
using Altinn.Correspondence.Application.CheckForwardedCorrespondenceDelivery;
using Altinn.Correspondence.Application.Helpers;
using Altinn.Correspondence.Common.Helpers;
using Altinn.Correspondence.Core.Models.Entities;
using Altinn.Correspondence.Core.Models.Enums;
using Altinn.Correspondence.Core.Notifications;
using Altinn.Correspondence.Core.Repositories;
using Altinn.Correspondence.Core.Services;
using Hangfire;
using Microsoft.Extensions.Logging;
using OneOf;

namespace Altinn.Correspondence.Application.ForwardCorrespondence;

public class ForwardCorrespondenceHandler(
    IAltinnAuthorizationService altinnAuthorizationService,
    IAltinnNotificationService altinnNotificationService,
    ICorrespondenceRepository correspondenceRepository,
    IAltinnRegisterService altinnRegisterService,
    ICorrespondenceForwardingEventRepository correspondenceForwardingEventRepository,
    ComposedEmailHelper composedEmailHelper,
    ForwardingAttachmentAccessHelper forwardingAttachmentAccessHelper,
    IBackgroundJobClient backgroundJobClient,
    ILogger<ForwardCorrespondenceHandler> logger
) : IHandler<ForwardCorrespondenceRequest, Guid>
{

    private static readonly Regex emailRegex = new Regex(@"^((""[^""]+"")|(([a-zA-Z0-9æøåÆØÅ!#$%&'*+\-=?\^_`{|}~])+(\.([a-zA-Z0-9æøåÆØÅ!#$%&'*+\-=?\^_`{|}~])+)*))@((((([a-zA-Z0-9æøåÆØÅ]([a-zA-Z0-9\-æøåÆØÅ]{0,61})[a-zA-Z0-9æøåÆØÅ]\.)|[a-zA-Z0-9æøåÆØÅ]\.){1,9})([a-zA-Z]{2,14}))|((\d{1,3})\.(\d{1,3})\.(\d{1,3})\.(\d{1,3})))$");

    public async Task<OneOf<Guid, Error>> Process(ForwardCorrespondenceRequest request, ClaimsPrincipal? user, CancellationToken cancellationToken)
    {
        if (user is null)
        {
            logger.LogError("Forwarding operation attempted without authenticated user context");
            return AuthorizationErrors.NoAccessToResource;
        }
        var correspondence = await correspondenceRepository.GetCorrespondenceById(request.CorrespondenceId, true, true, false, cancellationToken, true);

        if (correspondence == null)
        {
            logger.LogWarning("Correspondence {CorrespondenceId} not found", request.CorrespondenceId);
            return CorrespondenceErrors.CorrespondenceNotFound;
        }
        var callingAsMaintainer = user.CallingAsMaintainer();
        if (callingAsMaintainer)
        {
            logger.LogInformation("Maintainer token grants the right to forward correspondence {CorrespondenceId}", request.CorrespondenceId);
        }
        else
        {
            var userHasAccess = await altinnAuthorizationService.CheckAccessAsRecipient(user, correspondence, cancellationToken);
            if (!userHasAccess)
            {
                logger.LogWarning("Access denied for correspondence {CorrespondenceId} - user does not have recipient access", request.CorrespondenceId);
                return AuthorizationErrors.NoAccessToResource;
            }
            if (!correspondence.AllowForwarding)
            {
                logger.LogWarning("Correspondence {CorrespondenceId} does not allow forwarding", request.CorrespondenceId);
                return CorrespondenceErrors.ForwardingNotAllowed;
            }
        }
        var forwardWithAttachments = false;
        if (request.IncludeAttachments && correspondence.Content.Attachments.Any())
        {
            var forwardingConstraint = await forwardingAttachmentAccessHelper.GetForwardingConstraints(correspondence, user, cancellationToken);
            forwardWithAttachments = forwardingConstraint == ForwardingConstraints.None;
            if (!forwardWithAttachments)
            {
                // If the user requested to include attachments but there are constraints preventing it, we log a warning and forward the request without attachments.
                // The specific constraints will be returned in the /forward/check endpoint, and we expect this to be called before the actual forward operation.
                logger.LogWarning("Correspondence {CorrespondenceId} cannot be forwarded with attachments due to constraint {ForwardingConstraint}. Correspondence is forwarded without attachments", request.CorrespondenceId, forwardingConstraint);
            }
        }
        if (request.ForwardTo is null || !emailRegex.IsMatch(request.ForwardTo))
        {
            logger.LogWarning("Invalid email address provided for forwarding correspondence {CorrespondenceId}", request.CorrespondenceId);
            return NotificationErrors.InvalidEmailProvided;
        }
        if (request.ForwardTo.Length > 1000)
        {
            logger.LogWarning("Email address provided for forwarding correspondence {CorrespondenceId} exceeds 1000 characters", request.CorrespondenceId);
            return NotificationErrors.ForwardToEmailAddressTooLong;
        }

        if (request.ForwardingText is not null)
        {
            if (request.ForwardingText.Length > 200)
            {
                logger.LogWarning("Forwarding text for correspondence {CorrespondenceId} exceeds 200 characters", request.CorrespondenceId);
                return CorrespondenceErrors.ForwardingTextTooLong;
            }
            if (!TextValidation.ValidatePlainText(request.ForwardingText))
            {
                logger.LogWarning("Forwarding text for correspondence {CorrespondenceId} is not plain text", request.CorrespondenceId);
                return CorrespondenceErrors.ForwardingTextIsNotPlainText;
            }
        }

        var normalizedForwardTo = request.ForwardTo.Trim().ToLowerInvariant();
        var hasBeenRead = correspondence.StatusHasBeen(CorrespondenceStatus.Read);
        if (!hasBeenRead)
        {
            logger.LogWarning("Correspondence {CorrespondenceId} has not been read and cannot be forwarded", request.CorrespondenceId);
            return CorrespondenceErrors.ForwardBeforeRead;
        }
        var alreadyForwardedToRecipient = await correspondenceForwardingEventRepository.HasCorrespondenceBeenForwardedToRecipient(request.CorrespondenceId, normalizedForwardTo, forwardWithAttachments, cancellationToken);
        if (alreadyForwardedToRecipient)
        {
            logger.LogWarning("Correspondence {CorrespondenceId} has already been forwarded to {ForwardTo}", request.CorrespondenceId, request.ForwardTo.SanitizeForLogging());
            return CorrespondenceErrors.CorrespondenceAlreadyForwardedToRecipient(forwardWithAttachments);
        }

        var caller = user.GetCallerPartyUrn();
        var party = await altinnRegisterService.LookUpPartyById(caller, cancellationToken);
        if (party?.Uuid is not Guid partyUuid)
        {
            logger.LogError("Could not find party UUID for caller {Caller}", caller.SanitizeForLogging());
            return AuthorizationErrors.CouldNotFindPartyUuid;
        }

        var forwardingEvent = new CorrespondenceForwardingEventEntity
        {
            Id = Guid.NewGuid(),
            ForwardedOnDate = DateTimeOffset.UtcNow,
            ForwardedByPartyUuid = partyUuid,
            ForwardedByUserUuid = partyUuid,
            ForwardedToEmailAddress = normalizedForwardTo,
            ForwardingText = request.ForwardingText,
            IncludeAttachments = forwardWithAttachments,
            CorrespondenceId = request.CorrespondenceId,
            Correspondence = correspondence
        };
        var forwardingEventId = await correspondenceForwardingEventRepository.AddForwardingEventForSync(forwardingEvent, cancellationToken);
        if (forwardingEventId == Guid.Empty)
        {
            logger.LogWarning("Correspondence {CorrespondenceId} has already been forwarded to {ForwardTo}", request.CorrespondenceId, request.ForwardTo.SanitizeForLogging());
            return CorrespondenceErrors.CorrespondenceAlreadyForwardedToRecipient(forwardWithAttachments);
        }

        logger.LogInformation("Forwarding correspondence {CorrespondenceId} to {ForwardTo}", request.CorrespondenceId, request.ForwardTo.SanitizeForLogging());
        ComposedEmailResponse composedEmailResponse;
        try
        {
            var composedEmailRequest = await composedEmailHelper.MapToComposedEmailRequest(correspondence, request.ForwardTo, partyUuid, request.ForwardingText, forwardWithAttachments, cancellationToken);
            var response = await altinnNotificationService.CreateComposedEmail(composedEmailRequest, cancellationToken);
            if (response == null)
            {
                logger.LogError("Failed to create composed email for correspondence {CorrespondenceId}", request.CorrespondenceId);
                await correspondenceForwardingEventRepository.DeleteForwardingEvent(forwardingEventId, CancellationToken.None);
                return NotificationErrors.CreateComposedEmailFailed;
            }
            composedEmailResponse = response;
        }
        catch
        {
            await correspondenceForwardingEventRepository.DeleteForwardingEvent(forwardingEventId, CancellationToken.None);
            throw;
        }

        try
        {
            await correspondenceForwardingEventRepository.SetNotificationShipmentId(forwardingEventId, composedEmailResponse.Notification.ShipmentId, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to persist notification shipment id {ShipmentId} for forwarding event {ForwardingEventId}", composedEmailResponse.Notification.ShipmentId, forwardingEventId);
        }

        backgroundJobClient.Enqueue<CheckForwardedCorrespondenceDeliveryHandler>(x =>
            x.Process(composedEmailResponse.Notification.ShipmentId, forwardingEventId, CancellationToken.None));
        return forwardingEventId;
    }
}