using System.Security.Claims;
using Altinn.Correspondence.Common.Helpers;
using Altinn.Correspondence.Core.Models.Enums;
using Altinn.Correspondence.Core.Repositories;
using Microsoft.Extensions.Logging;
using OneOf;

namespace Altinn.Correspondence.Application.ForwardCorrespondence;

public class CanCorrespondenceBeForwardedHandler(
    ICorrespondenceRepository correspondenceRepository,
    ForwardingAttachmentAccessHelper forwardingAttachmentAccessHelper,
    ILogger<CanCorrespondenceBeForwardedHandler> logger
) : IHandler<Guid, CanCorrespondenceBeForwardedResponse>
{
    public async Task<OneOf<CanCorrespondenceBeForwardedResponse, Error>> Process(Guid correspondenceId, ClaimsPrincipal? user, CancellationToken cancellationToken)
    {
        if (user is null)
        {
            logger.LogError("Forwarding check attempted without authenticated user context");
            return AuthorizationErrors.NoAccessToResource;
        }
        var callingAsMaintainer = user.CallingAsMaintainer();
        var allowForwarding = await correspondenceRepository.DoesCorrespondenceAllowForwarding(correspondenceId, cancellationToken);
        if (allowForwarding is null)
        {
            logger.LogWarning("Correspondence {CorrespondenceId} not found", correspondenceId);
            return CorrespondenceErrors.CorrespondenceNotFound;
        }
        if (!allowForwarding.Value && !callingAsMaintainer)
        {
            return new CanCorrespondenceBeForwardedResponse
            {
                AllowForwarding = false,
                ForwardingConstraints = ForwardingConstraints.None
            };
        }
        if (!allowForwarding.Value)
        {
            logger.LogInformation("Maintainer token grants the right to forward correspondence {CorrespondenceId} even though forwarding is not allowed for recipients", correspondenceId);
        }
        var correspondence = await correspondenceRepository.GetCorrespondenceById(correspondenceId, false, true, false, cancellationToken);
        if (correspondence is null)
        {
            logger.LogWarning("Correspondence {CorrespondenceId} not found", correspondenceId);
            return CorrespondenceErrors.CorrespondenceNotFound;
        }
        return new CanCorrespondenceBeForwardedResponse
        {
            AllowForwarding = true,
            ForwardingConstraints = await forwardingAttachmentAccessHelper.GetForwardingConstraints(correspondence, user, cancellationToken)
        };
    }
}
