using Altinn.Correspondence.Application;
using Altinn.Correspondence.Application.CheckForwardedCorrespondenceDelivery;
using Altinn.Correspondence.Application.ForwardCorrespondence;
using Altinn.Correspondence.Application.Helpers;
using Altinn.Correspondence.Common.Constants;
using Altinn.Correspondence.Core.Models.Entities;
using Altinn.Correspondence.Core.Models.Enums;
using Altinn.Correspondence.Core.Notifications;
using Altinn.Correspondence.Core.Repositories;
using Altinn.Correspondence.Core.Services;
using Altinn.Correspondence.Tests.Extensions;
using Altinn.Correspondence.Tests.Factories;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Microsoft.Extensions.Logging;
using Moq;
using System.Security.Claims;

namespace Altinn.Correspondence.Tests.TestingHandler;

public class ForwardCorrespondenceHandlerTests
{
    private readonly Mock<IAltinnAuthorizationService> _altinnAuthorizationServiceMock = new();
    private readonly Mock<IAltinnNotificationService> _altinnNotificationServiceMock = new();
    private readonly Mock<ICorrespondenceRepository> _correspondenceRepositoryMock = new();
    private readonly Mock<IAltinnRegisterService> _altinnRegisterServiceMock = new();
    private readonly Mock<IAttachmentRepository> _attachmentRepositoryMock = new();
    private readonly Mock<ICorrespondenceForwardingEventRepository> _forwardingEventRepositoryMock = new();
    private readonly Mock<IStorageRepository> _storageRepositoryMock = new();
    private readonly Mock<IBackgroundJobClient> _backgroundJobClientMock = new();
    private readonly Mock<ILogger<ForwardCorrespondenceHandler>> _loggerMock = new();

    private readonly ForwardCorrespondenceHandler _handler;

    private static readonly Guid PartyUuid = Guid.NewGuid();

    public ForwardCorrespondenceHandlerTests()
    {
        _backgroundJobClientMock
            .Setup(x => x.Create(It.IsAny<Job>(), It.IsAny<IState>()))
            .Returns("job-id");

        _handler = new ForwardCorrespondenceHandler(
            _altinnAuthorizationServiceMock.Object,
            _altinnNotificationServiceMock.Object,
            _correspondenceRepositoryMock.Object,
            _altinnRegisterServiceMock.Object,
            _forwardingEventRepositoryMock.Object,
            new ComposedEmailHelper(_storageRepositoryMock.Object, _altinnRegisterServiceMock.Object, new Mock<ILogger<ComposedEmailHelper>>().Object),
            new ForwardingAttachmentAccessHelper(_altinnAuthorizationServiceMock.Object, _attachmentRepositoryMock.Object, new Mock<ILogger<ForwardingAttachmentAccessHelper>>().Object),
            _backgroundJobClientMock.Object,
            _loggerMock.Object);
    }

    [Fact]
    public async Task Process_UserIsNull_ReturnsNoAccessToResource()
    {
        var request = new ForwardCorrespondenceRequest { CorrespondenceId = Guid.NewGuid(), ForwardTo = "test@example.com" };

        var result = await _handler.Process(request, null, CancellationToken.None);

        Assert.True(result.IsT1);
        Assert.Equal(AuthorizationErrors.NoAccessToResource, result.AsT1);
    }

    [Fact]
    public async Task Process_CorrespondenceNotFound_ReturnsCorrespondenceNotFound()
    {
        var correspondenceId = Guid.NewGuid();
        var request = new ForwardCorrespondenceRequest { CorrespondenceId = correspondenceId, ForwardTo = "test@example.com" };
        _correspondenceRepositoryMock
            .Setup(x => x.GetCorrespondenceById(correspondenceId, true, true, false, It.IsAny<CancellationToken>(), true))
            .ReturnsAsync((CorrespondenceEntity?)null);

        var result = await _handler.Process(request, CreateUser(), CancellationToken.None);

        Assert.True(result.IsT1);
        Assert.Equal(CorrespondenceErrors.CorrespondenceNotFound, result.AsT1);
    }

    [Fact]
    public async Task Process_UserLacksRecipientAccess_ReturnsNoAccessToResource()
    {
        var correspondence = BuildReadCorrespondence();
        var request = BuildRequest(correspondence.Id);
        SetupCorrespondence(correspondence);
        _altinnAuthorizationServiceMock
            .Setup(x => x.CheckAccessAsRecipient(It.IsAny<ClaimsPrincipal>(), correspondence, It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        var result = await _handler.Process(request, CreateUser(), CancellationToken.None);

        Assert.True(result.IsT1);
        Assert.Equal(AuthorizationErrors.NoAccessToResource, result.AsT1);
    }

    [Theory]
    [InlineData("not-an-email")]
    [InlineData("")]
    [InlineData("a@b@c.com")]
    [InlineData("missing-domain@")]
    [InlineData("x@y.com\r\nBcc: evil@example.com")]
    [InlineData("x@y.com\nBcc: evil@example.com")]
    public async Task Process_InvalidForwardToEmail_ReturnsInvalidEmailProvided(string forwardTo)
    {
        var correspondence = BuildReadCorrespondence();
        var request = BuildRequest(correspondence.Id, forwardTo: forwardTo);
        SetupCorrespondence(correspondence, hasAccess: true);

        var result = await _handler.Process(request, CreateUser(), CancellationToken.None);

        Assert.True(result.IsT1);
        Assert.Equal(NotificationErrors.InvalidEmailProvided, result.AsT1);
    }

    [Fact]
    public async Task Process_ForwardToEmailIsNull_ReturnsInvalidEmailProvided()
    {
        var correspondence = BuildReadCorrespondence();
        var request = BuildRequest(correspondence.Id, forwardTo: null!);
        SetupCorrespondence(correspondence, hasAccess: true);

        var result = await _handler.Process(request, CreateUser(), CancellationToken.None);

        Assert.True(result.IsT1);
        Assert.Equal(NotificationErrors.InvalidEmailProvided, result.AsT1);
    }

    [Fact]
    public async Task Process_ForwardingNotAllowedOnCorrespondence_ReturnsForwardingNotAllowed()
    {
        var correspondence = new CorrespondenceEntityBuilder()
            .WithAllowForwarding(false)
            .WithStatus(CorrespondenceStatus.Published)
            .WithStatus(CorrespondenceStatus.Read)
            .Build();
        var request = BuildRequest(correspondence.Id);
        SetupCorrespondence(correspondence, hasAccess: true);

        var result = await _handler.Process(request, CreateUser(), CancellationToken.None);

        Assert.True(result.IsT1);
        Assert.Equal(CorrespondenceErrors.ForwardingNotAllowed, result.AsT1);
    }

    [Fact]
    public async Task Process_MaintainerWithoutRecipientAccess_ForwardsCorrespondence()
    {
        var correspondence = BuildReadCorrespondence();
        var request = BuildRequest(correspondence.Id);
        var forwardingEventId = SetupCorrespondence(correspondence, hasAccess: false);
        SetupComposedEmailSuccess();

        var result = await _handler.Process(request, CreateMaintainer(), CancellationToken.None);

        Assert.True(result.IsT0);
        Assert.Equal(forwardingEventId, result.AsT0);
        _altinnAuthorizationServiceMock.Verify(x => x.CheckAccessAsRecipient(
            It.IsAny<ClaimsPrincipal>(), It.IsAny<CorrespondenceEntity>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Process_MaintainerWhenForwardingNotAllowed_ForwardsCorrespondence()
    {
        var correspondence = new CorrespondenceEntityBuilder()
            .WithAllowForwarding(false)
            .WithStatus(CorrespondenceStatus.Published)
            .WithStatus(CorrespondenceStatus.Read)
            .Build();
        var request = BuildRequest(correspondence.Id);
        var forwardingEventId = SetupCorrespondence(correspondence, hasAccess: false);
        SetupComposedEmailSuccess();

        var result = await _handler.Process(request, CreateMaintainer(), CancellationToken.None);

        Assert.True(result.IsT0);
        Assert.Equal(forwardingEventId, result.AsT0);
    }

    [Fact]
    public async Task Process_MaintainerIncludeAttachmentsWithoutAttachmentAccess_ForwardsWithAttachments()
    {
        var correspondence = BuildReadCorrespondenceWithAttachments("a.pdf");
        var request = BuildRequest(correspondence.Id, includeAttachments: true);
        var forwardingEventId = SetupCorrespondence(correspondence, hasAccess: false);
        SetupAttachmentAccess(hasAccess: false);
        SetupTotalAttachmentSize(correspondence.Id, 1);
        SetupComposedEmailSuccess();

        var result = await _handler.Process(request, CreateMaintainer(), CancellationToken.None);

        Assert.True(result.IsT0);
        Assert.Equal(forwardingEventId, result.AsT0);
        VerifyAttachmentAccessNeverChecked();
        _forwardingEventRepositoryMock.Verify(x => x.AddForwardingEventForSync(
            It.Is<CorrespondenceForwardingEventEntity>(e => e.IncludeAttachments == true),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Process_MaintainerIncludeAttachmentsOver10MB_ForwardsWithoutAttachments()
    {
        var correspondence = BuildReadCorrespondenceWithAttachments("a.pdf");
        var request = BuildRequest(correspondence.Id, includeAttachments: true);
        var forwardingEventId = SetupCorrespondence(correspondence, hasAccess: false);
        SetupTotalAttachmentSize(correspondence.Id, 10_000_001);
        SetupComposedEmailSuccess();

        var result = await _handler.Process(request, CreateMaintainer(), CancellationToken.None);

        Assert.True(result.IsT0);
        Assert.Equal(forwardingEventId, result.AsT0);
        VerifyForwardedWithoutAttachments();
        VerifyAttachmentAccessNeverChecked();
    }

    [Fact]
    public async Task Process_ForwardingNotAllowedAndInvalidEmail_ReturnsForwardingNotAllowed()
    {
        var correspondence = new CorrespondenceEntityBuilder()
            .WithAllowForwarding(false)
            .WithStatus(CorrespondenceStatus.Published)
            .WithStatus(CorrespondenceStatus.Read)
            .Build();
        var request = BuildRequest(correspondence.Id, forwardTo: "not-an-email");
        SetupCorrespondence(correspondence, hasAccess: true);

        var result = await _handler.Process(request, CreateUser(), CancellationToken.None);

        Assert.True(result.IsT1);
        Assert.Equal(CorrespondenceErrors.ForwardingNotAllowed, result.AsT1);
    }

    [Fact]
    public async Task Process_IncludeAttachmentsWithAttachmentsOver10MB_ForwardsWithoutAttachments()
    {
        var correspondence = BuildReadCorrespondenceWithAttachments("a.pdf");
        var request = BuildRequest(correspondence.Id, includeAttachments: true);
        var forwardingEventId = SetupCorrespondence(correspondence, hasAccess: true);
        SetupAttachmentAccess(hasAccess: true);
        SetupTotalAttachmentSize(correspondence.Id, 10_000_001);
        SetupComposedEmailSuccess();

        var result = await _handler.Process(request, CreateUser(), CancellationToken.None);

        Assert.True(result.IsT0);
        Assert.Equal(forwardingEventId, result.AsT0);
        VerifyForwardedWithoutAttachments();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(10_000_000)]
    public async Task Process_IncludeAttachmentsWithAttachmentsWithinLimit_ForwardsWithAttachments(long totalAttachmentSize)
    {
        var correspondence = BuildReadCorrespondenceWithAttachments("a.pdf");
        var request = BuildRequest(correspondence.Id, includeAttachments: true);
        var forwardingEventId = SetupCorrespondence(correspondence, hasAccess: true);
        SetupAttachmentAccess(hasAccess: true);
        SetupTotalAttachmentSize(correspondence.Id, totalAttachmentSize);
        SetupComposedEmailSuccess();

        var result = await _handler.Process(request, CreateUser(), CancellationToken.None);

        Assert.True(result.IsT0);
        Assert.Equal(forwardingEventId, result.AsT0);
        _forwardingEventRepositoryMock.Verify(x => x.AddForwardingEventForSync(
            It.Is<CorrespondenceForwardingEventEntity>(e => e.IncludeAttachments == true),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Process_IncludeAttachmentsWithoutAttachmentsOnCorrespondence_ForwardsWithoutAttachmentsAndSkipsConstraintChecks()
    {
        var correspondence = BuildReadCorrespondence();
        var request = BuildRequest(correspondence.Id, includeAttachments: true);
        var forwardingEventId = SetupCorrespondence(correspondence, hasAccess: true);
        SetupComposedEmailSuccess();

        var result = await _handler.Process(request, CreateUser(), CancellationToken.None);

        Assert.True(result.IsT0);
        Assert.Equal(forwardingEventId, result.AsT0);
        VerifyForwardedWithoutAttachments();
        _attachmentRepositoryMock.Verify(x => x.GetTotalAttachmentSizeByCorrespondence(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(null)]
    public async Task Process_IncludeAttachmentsNotSetWithAttachmentsOver10MB_SkipsSizeCheck(bool includeAttachments)
    {
        var correspondence = BuildReadCorrespondence();
        var request = BuildRequest(correspondence.Id, includeAttachments: includeAttachments);
        var forwardingEventId = SetupCorrespondence(correspondence, hasAccess: true);
        SetupTotalAttachmentSize(correspondence.Id, 20_000_000);
        SetupComposedEmailSuccess();

        var result = await _handler.Process(request, CreateUser(), CancellationToken.None);

        Assert.True(result.IsT0);
        Assert.Equal(forwardingEventId, result.AsT0);
        _attachmentRepositoryMock.Verify(x => x.GetTotalAttachmentSizeByCorrespondence(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Process_ValidRequest_PersistsIncludeAttachments(bool includeAttachments)
    {
        var correspondence = BuildReadCorrespondenceWithAttachments("a.pdf");
        var request = BuildRequest(correspondence.Id, includeAttachments: includeAttachments);
        SetupCorrespondence(correspondence, hasAccess: true);
        SetupAttachmentAccess(hasAccess: true);
        SetupTotalAttachmentSize(correspondence.Id, 0);
        SetupComposedEmailSuccess();

        var result = await _handler.Process(request, CreateUser(), CancellationToken.None);

        Assert.True(result.IsT0);
        _forwardingEventRepositoryMock.Verify(x => x.AddForwardingEventForSync(
            It.Is<CorrespondenceForwardingEventEntity>(e => e.IncludeAttachments == includeAttachments),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Process_IncludeAttachmentsWithoutAccessToAttachmentResource_ForwardsWithoutAttachments()
    {
        var correspondence = BuildReadCorrespondenceWithAttachments("a.pdf");
        var request = BuildRequest(correspondence.Id, includeAttachments: true);
        var forwardingEventId = SetupCorrespondence(correspondence, hasAccess: true);
        SetupAttachmentAccess(hasAccess: false);
        SetupComposedEmailSuccess();

        var result = await _handler.Process(request, CreateUser(), CancellationToken.None);

        Assert.True(result.IsT0);
        Assert.Equal(forwardingEventId, result.AsT0);
        VerifyForwardedWithoutAttachments();
    }

    [Fact]
    public async Task Process_IncludeAttachmentsWithExpiringAttachment_ForwardsWithoutAttachments()
    {
        var correspondence = BuildReadCorrespondenceWithAttachments("a.pdf");
        correspondence.Content.Attachments[0].ExpirationTime = DateTimeOffset.UtcNow.AddDays(30);
        var request = BuildRequest(correspondence.Id, includeAttachments: true);
        var forwardingEventId = SetupCorrespondence(correspondence, hasAccess: true);
        SetupAttachmentAccess(hasAccess: true);
        SetupComposedEmailSuccess();

        var result = await _handler.Process(request, CreateUser(), CancellationToken.None);

        Assert.True(result.IsT0);
        Assert.Equal(forwardingEventId, result.AsT0);
        VerifyForwardedWithoutAttachments();
    }

    [Fact]
    public async Task Process_WithoutAttachmentsAndExpiringAttachment_ReturnsForwardingEventId()
    {
        var correspondence = BuildReadCorrespondenceWithAttachments("a.pdf");
        correspondence.Content.Attachments[0].ExpirationTime = DateTimeOffset.UtcNow.AddDays(30);
        var request = BuildRequest(correspondence.Id, includeAttachments: false);
        var forwardingEventId = SetupCorrespondence(correspondence, hasAccess: true);
        SetupComposedEmailSuccess();

        var result = await _handler.Process(request, CreateUser(), CancellationToken.None);

        Assert.True(result.IsT0);
        Assert.Equal(forwardingEventId, result.AsT0);
    }

    [Fact]
    public async Task Process_IncludeAttachmentsWithSharedAttachmentResource_ChecksAccessOncePerResource()
    {
        var correspondence = BuildReadCorrespondenceWithAttachments("a.pdf", "b.pdf");
        var otherResourceAttachment = new CorrespondenceEntityBuilder().WithAttachment("c.pdf").Build().Content.Attachments[0];
        otherResourceAttachment.Attachment!.ResourceId = "other-attachment-resource-id";
        correspondence.Content.Attachments.Add(otherResourceAttachment);
        var request = BuildRequest(correspondence.Id, includeAttachments: true);
        SetupCorrespondence(correspondence, hasAccess: true);
        SetupAttachmentAccess(hasAccess: true);
        SetupTotalAttachmentSize(correspondence.Id, 0);
        SetupComposedEmailSuccess();

        var result = await _handler.Process(request, CreateUser(), CancellationToken.None);

        Assert.True(result.IsT0);
        _altinnAuthorizationServiceMock.Verify(x => x.CheckAttachmentAccessAsRecipient(
            It.IsAny<ClaimsPrincipal>(), correspondence, It.Is<AttachmentEntity>(a => a.ResourceId == "test-attachment-resource-id"), It.IsAny<CancellationToken>()), Times.Once);
        _altinnAuthorizationServiceMock.Verify(x => x.CheckAttachmentAccessAsRecipient(
            It.IsAny<ClaimsPrincipal>(), correspondence, It.Is<AttachmentEntity>(a => a.ResourceId == "other-attachment-resource-id"), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Process_IncludeAttachmentsWithAttachmentOnCorrespondenceResource_SkipsAttachmentAccessCheck()
    {
        var correspondence = BuildReadCorrespondenceWithAttachments("a.pdf");
        correspondence.Content.Attachments[0].Attachment!.ResourceId = correspondence.ResourceId;
        var request = BuildRequest(correspondence.Id, includeAttachments: true);
        SetupCorrespondence(correspondence, hasAccess: true);
        SetupTotalAttachmentSize(correspondence.Id, 0);
        SetupComposedEmailSuccess();

        var result = await _handler.Process(request, CreateUser(), CancellationToken.None);

        Assert.True(result.IsT0);
        VerifyAttachmentAccessNeverChecked();
    }

    [Fact]
    public async Task Process_AttachmentsNotIncluded_SkipsAttachmentAccessCheck()
    {
        var correspondence = BuildReadCorrespondenceWithAttachments("a.pdf");
        var request = BuildRequest(correspondence.Id, includeAttachments: false);
        SetupCorrespondence(correspondence, hasAccess: true);
        SetupComposedEmailSuccess();

        var result = await _handler.Process(request, CreateUser(), CancellationToken.None);

        Assert.True(result.IsT0);
        VerifyAttachmentAccessNeverChecked();
    }

    [Fact]
    public async Task Process_ForwardingTextTooLong_ReturnsForwardingTextTooLong()
    {
        var correspondence = BuildReadCorrespondence();
        var request = BuildRequest(correspondence.Id, forwardingText: new string('a', 201));
        SetupCorrespondence(correspondence, hasAccess: true);

        var result = await _handler.Process(request, CreateUser(), CancellationToken.None);

        Assert.True(result.IsT1);
        Assert.Equal(CorrespondenceErrors.ForwardingTextTooLong, result.AsT1);
    }

    [Fact]
    public async Task Process_ForwardingTextIsNotPlainText_ReturnsForwardingTextIsNotPlainText()
    {
        var correspondence = BuildReadCorrespondence();
        var request = BuildRequest(correspondence.Id, forwardingText: "<b>hei</b>");
        SetupCorrespondence(correspondence, hasAccess: true);

        var result = await _handler.Process(request, CreateUser(), CancellationToken.None);

        Assert.True(result.IsT1);
        Assert.Equal(CorrespondenceErrors.ForwardingTextIsNotPlainText, result.AsT1);
    }

    [Fact]
    public async Task Process_CorrespondenceHasNotBeenRead_ReturnsForwardBeforeRead()
    {
        var correspondence = new CorrespondenceEntityBuilder()
            .WithAllowForwarding(true)
            .WithStatus(CorrespondenceStatus.Published)
            .Build();
        var request = BuildRequest(correspondence.Id);
        SetupCorrespondence(correspondence, hasAccess: true);

        var result = await _handler.Process(request, CreateUser(), CancellationToken.None);

        Assert.True(result.IsT1);
        Assert.Equal(CorrespondenceErrors.ForwardBeforeRead, result.AsT1);
    }

    [Fact]
    public async Task Process_AlreadyForwardedToRecipient_ReturnsCorrespondenceAlreadyForwardedToRecipient()
    {
        var correspondence = BuildReadCorrespondence();
        var request = BuildRequest(correspondence.Id);
        SetupCorrespondence(correspondence, hasAccess: true);
        _forwardingEventRepositoryMock
            .Setup(x => x.HasCorrespondenceBeenForwardedToRecipient(correspondence.Id, request.ForwardTo, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var result = await _handler.Process(request, CreateUser(), CancellationToken.None);

        Assert.True(result.IsT1);
        Assert.Equal(CorrespondenceErrors.CorrespondenceAlreadyForwardedToRecipient(false), result.AsT1);
        _forwardingEventRepositoryMock.Verify(x => x.AddForwardingEventForSync(It.IsAny<CorrespondenceForwardingEventEntity>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Process_AlreadyForwardedToRecipientWithDifferentCasing_ReturnsCorrespondenceAlreadyForwardedToRecipient()
    {
        var correspondence = BuildReadCorrespondence();
        var request = BuildRequest(correspondence.Id, forwardTo: "Recipient@Example.COM");
        SetupCorrespondence(correspondence, hasAccess: true);
        _forwardingEventRepositoryMock
            .Setup(x => x.HasCorrespondenceBeenForwardedToRecipient(correspondence.Id, "recipient@example.com", false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var result = await _handler.Process(request, CreateUser(), CancellationToken.None);

        Assert.True(result.IsT1);
        Assert.Equal(CorrespondenceErrors.CorrespondenceAlreadyForwardedToRecipient(false), result.AsT1);
        _forwardingEventRepositoryMock.Verify(x => x.AddForwardingEventForSync(It.IsAny<CorrespondenceForwardingEventEntity>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Process_AlreadyForwardedToRecipientWithOtherAttachmentOption_ReturnsForwardingEventId(bool includeAttachments)
    {
        var correspondence = BuildReadCorrespondenceWithAttachments("a.pdf");
        var request = BuildRequest(correspondence.Id, includeAttachments: includeAttachments);
        var forwardingEventId = SetupCorrespondence(correspondence, hasAccess: true);
        SetupAttachmentAccess(hasAccess: true);
        SetupTotalAttachmentSize(correspondence.Id, 0);
        SetupComposedEmailSuccess();
        _forwardingEventRepositoryMock
            .Setup(x => x.HasCorrespondenceBeenForwardedToRecipient(correspondence.Id, request.ForwardTo, !includeAttachments, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var result = await _handler.Process(request, CreateUser(), CancellationToken.None);

        Assert.True(result.IsT0);
        Assert.Equal(forwardingEventId, result.AsT0);
    }

    [Fact]
    public async Task Process_AlreadyForwardedWithoutAttachmentsAndConstraintBlocksAttachments_ReturnsCorrespondenceAlreadyForwardedToRecipient()
    {
        var correspondence = BuildReadCorrespondenceWithAttachments("a.pdf");
        var request = BuildRequest(correspondence.Id, includeAttachments: true);
        SetupCorrespondence(correspondence, hasAccess: true);
        SetupAttachmentAccess(hasAccess: true);
        SetupTotalAttachmentSize(correspondence.Id, 10_000_001);
        _forwardingEventRepositoryMock
            .Setup(x => x.HasCorrespondenceBeenForwardedToRecipient(correspondence.Id, request.ForwardTo, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var result = await _handler.Process(request, CreateUser(), CancellationToken.None);

        Assert.True(result.IsT1);
        Assert.Equal(CorrespondenceErrors.CorrespondenceAlreadyForwardedToRecipient(false), result.AsT1);
        _forwardingEventRepositoryMock.Verify(x => x.AddForwardingEventForSync(It.IsAny<CorrespondenceForwardingEventEntity>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Process_ValidRequestWithMixedCaseEmail_PersistsNormalizedEmailAddress()
    {
        var correspondence = BuildReadCorrespondence();
        var request = BuildRequest(correspondence.Id, forwardTo: "Recipient@Example.COM");
        SetupCorrespondence(correspondence, hasAccess: true);
        _altinnNotificationServiceMock
            .Setup(x => x.CreateComposedEmail(It.IsAny<ComposedEmailRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ComposedEmailResponse
            {
                NotificationOrderId = Guid.NewGuid(),
                Notification = new ComposedEmailNotificationResponse { ShipmentId = Guid.NewGuid() }
            });

        var result = await _handler.Process(request, CreateUser(), CancellationToken.None);

        Assert.True(result.IsT0);
        _forwardingEventRepositoryMock.Verify(x => x.AddForwardingEventForSync(
            It.Is<CorrespondenceForwardingEventEntity>(e => e.ForwardedToEmailAddress == "recipient@example.com"),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Process_CouldNotFindPartyUuidForCaller_ReturnsCouldNotFindPartyUuid()
    {
        var correspondence = BuildReadCorrespondence();
        var request = BuildRequest(correspondence.Id);
        SetupCorrespondence(correspondence, hasAccess: true);
        _altinnRegisterServiceMock
            .Setup(x => x.LookUpPartyById(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Altinn.Register.Contracts.Party?)null);

        var result = await _handler.Process(request, CreateUser(), CancellationToken.None);

        Assert.True(result.IsT1);
        Assert.Equal(AuthorizationErrors.CouldNotFindPartyUuid, result.AsT1);
    }

    [Fact]
    public async Task Process_AddForwardingEventLosesRace_ReturnsCorrespondenceAlreadyForwardedToRecipient()
    {
        var correspondence = BuildReadCorrespondence();
        var request = BuildRequest(correspondence.Id);
        SetupCorrespondence(correspondence, hasAccess: true);
        _forwardingEventRepositoryMock
            .Setup(x => x.AddForwardingEventForSync(It.IsAny<CorrespondenceForwardingEventEntity>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Guid.Empty);

        var result = await _handler.Process(request, CreateUser(), CancellationToken.None);

        Assert.True(result.IsT1);
        Assert.Equal(CorrespondenceErrors.CorrespondenceAlreadyForwardedToRecipient(false), result.AsT1);
        _altinnNotificationServiceMock.Verify(x => x.CreateComposedEmail(It.IsAny<ComposedEmailRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Process_ComposedEmailCreationFails_DeletesForwardingEventAndReturnsForwardingNotAllowed()
    {
        var correspondence = BuildReadCorrespondence();
        var request = BuildRequest(correspondence.Id);
        var forwardingEventId = SetupCorrespondence(correspondence, hasAccess: true);
        _altinnNotificationServiceMock
            .Setup(x => x.CreateComposedEmail(It.IsAny<ComposedEmailRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ComposedEmailResponse)null!);

        var result = await _handler.Process(request, CreateUser(), CancellationToken.None);

        Assert.True(result.IsT1);
        Assert.Equal(NotificationErrors.CreateComposedEmailFailed, result.AsT1);
        _forwardingEventRepositoryMock.Verify(x => x.DeleteForwardingEvent(forwardingEventId, It.IsAny<CancellationToken>()), Times.Once);
        _backgroundJobClientMock.Verify(x => x.Create(
            It.Is<Job>(job => job.Type == typeof(CheckForwardedCorrespondenceDeliveryHandler)),
            It.IsAny<IState>()), Times.Never);
    }

    [Fact]
    public async Task Process_NotificationServiceThrows_DeletesForwardingEventAndRethrows()
    {
        var correspondence = BuildReadCorrespondence();
        var request = BuildRequest(correspondence.Id);
        var forwardingEventId = SetupCorrespondence(correspondence, hasAccess: true);
        _altinnNotificationServiceMock
            .Setup(x => x.CreateComposedEmail(It.IsAny<ComposedEmailRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("boom"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => _handler.Process(request, CreateUser(), CancellationToken.None));

        _forwardingEventRepositoryMock.Verify(x => x.DeleteForwardingEvent(forwardingEventId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Process_ValidRequest_PersistsForwardingEventAndSchedulesDeliveryCheck_ReturnsForwardingEventId()
    {
        var correspondence = BuildReadCorrespondence();
        var request = BuildRequest(correspondence.Id, forwardingText: "Please see attached");
        var forwardingEventId = SetupCorrespondence(correspondence, hasAccess: true);
        var shipmentId = Guid.NewGuid();
        _altinnNotificationServiceMock
            .Setup(x => x.CreateComposedEmail(It.IsAny<ComposedEmailRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ComposedEmailResponse
            {
                NotificationOrderId = Guid.NewGuid(),
                Notification = new ComposedEmailNotificationResponse { ShipmentId = shipmentId }
            });

        var result = await _handler.Process(request, CreateUser(), CancellationToken.None);

        Assert.True(result.IsT0);
        Assert.Equal(forwardingEventId, result.AsT0);
        _forwardingEventRepositoryMock.Verify(x => x.SetNotificationShipmentId(forwardingEventId, shipmentId, It.IsAny<CancellationToken>()), Times.Once);
        _forwardingEventRepositoryMock.Verify(x => x.DeleteForwardingEvent(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
        _backgroundJobClientMock.Verify(x => x.Create(
            It.Is<Job>(job =>
                job.Type == typeof(CheckForwardedCorrespondenceDeliveryHandler) &&
                job.Method.Name == nameof(CheckForwardedCorrespondenceDeliveryHandler.Process) &&
                (Guid)job.Args[0] == shipmentId &&
                (Guid)job.Args[1] == forwardingEventId),
            It.Is<IState>(state => state is EnqueuedState)), Times.Once);
    }

    private static CorrespondenceEntity BuildReadCorrespondence()
    {
        return new CorrespondenceEntityBuilder()
            .WithAllowForwarding(true)
            .WithStatus(CorrespondenceStatus.Published)
            .WithStatus(CorrespondenceStatus.Read)
            .Build();
    }

    private static CorrespondenceEntity BuildReadCorrespondenceWithAttachments(params string[] attachmentNames)
    {
        var builder = new CorrespondenceEntityBuilder()
            .WithAllowForwarding(true)
            .WithStatus(CorrespondenceStatus.Published)
            .WithStatus(CorrespondenceStatus.Read);
        foreach (var attachmentName in attachmentNames)
        {
            builder = builder.WithAttachment(attachmentName);
        }
        return builder.Build();
    }

    private void SetupAttachmentAccess(bool hasAccess)
    {
        _altinnAuthorizationServiceMock
            .Setup(x => x.CheckAttachmentAccessAsRecipient(It.IsAny<ClaimsPrincipal>(), It.IsAny<CorrespondenceEntity>(), It.IsAny<AttachmentEntity>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(hasAccess);
    }

    private void VerifyAttachmentAccessNeverChecked()
    {
        _altinnAuthorizationServiceMock.Verify(x => x.CheckAttachmentAccessAsRecipient(
            It.IsAny<ClaimsPrincipal>(), It.IsAny<CorrespondenceEntity>(), It.IsAny<AttachmentEntity>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private static ForwardCorrespondenceRequest BuildRequest(Guid correspondenceId, string forwardTo = "recipient@example.com", string? forwardingText = null, bool includeAttachments = false)
    {
        return new ForwardCorrespondenceRequest
        {
            CorrespondenceId = correspondenceId,
            ForwardTo = forwardTo,
            ForwardingText = forwardingText,
            IncludeAttachments = includeAttachments
        };
    }

    private void SetupTotalAttachmentSize(Guid correspondenceId, long totalAttachmentSize)
    {
        _attachmentRepositoryMock
            .Setup(x => x.GetTotalAttachmentSizeByCorrespondence(correspondenceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(totalAttachmentSize);
    }

    private void VerifyForwardedWithoutAttachments()
    {
        _forwardingEventRepositoryMock.Verify(x => x.AddForwardingEventForSync(
            It.Is<CorrespondenceForwardingEventEntity>(e => e.IncludeAttachments == false),
            It.IsAny<CancellationToken>()), Times.Once);
        _altinnNotificationServiceMock.Verify(x => x.CreateComposedEmail(
            It.Is<ComposedEmailRequest>(r => r.Recipient!.EmailSettings!.Attachments!.Count == 0),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    private void SetupComposedEmailSuccess()
    {
        _altinnNotificationServiceMock
            .Setup(x => x.CreateComposedEmail(It.IsAny<ComposedEmailRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ComposedEmailResponse
            {
                NotificationOrderId = Guid.NewGuid(),
                Notification = new ComposedEmailNotificationResponse { ShipmentId = Guid.NewGuid() }
            });
    }

    private Guid SetupCorrespondence(CorrespondenceEntity correspondence, bool hasAccess = true)
    {
        _correspondenceRepositoryMock
            .Setup(x => x.GetCorrespondenceById(correspondence.Id, true, true, false, It.IsAny<CancellationToken>(), true))
            .ReturnsAsync(correspondence);
        _altinnAuthorizationServiceMock
            .Setup(x => x.CheckAccessAsRecipient(It.IsAny<ClaimsPrincipal>(), correspondence, It.IsAny<CancellationToken>()))
            .ReturnsAsync(hasAccess);
        _forwardingEventRepositoryMock
            .Setup(x => x.HasCorrespondenceBeenForwardedToRecipient(correspondence.Id, It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        _altinnRegisterServiceMock
            .Setup(x => x.LookUpPartyById(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(RegisterServiceMockExtensions.BuildOrganization(PartyUuid, "991825827", partyId: 123));

        var forwardingEventId = Guid.NewGuid();
        _forwardingEventRepositoryMock
            .Setup(x => x.AddForwardingEventForSync(It.IsAny<CorrespondenceForwardingEventEntity>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(forwardingEventId);
        return forwardingEventId;
    }

    private static ClaimsPrincipal CreateUser()
    {
        var identity = new ClaimsIdentity([new Claim("c", $"{UrnConstants.PersonIdAttribute}:01819012012")], "TestAuthType");
        return new ClaimsPrincipal(identity);
    }

    private static ClaimsPrincipal CreateMaintainer()
    {
        var identity = new ClaimsIdentity(
        [
            new Claim("scope", AuthorizationConstants.MaintenanceScope),
            new Claim("c", $"{UrnConstants.PersonIdAttribute}:01819012012")
        ], "TestAuthType");
        return new ClaimsPrincipal(identity);
    }
}
