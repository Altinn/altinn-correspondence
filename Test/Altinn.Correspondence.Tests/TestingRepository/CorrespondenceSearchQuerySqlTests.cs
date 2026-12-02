using Altinn.Correspondence.Core.Models.Enums;
using Altinn.Correspondence.Core.Repositories;
using Altinn.Correspondence.Persistence;
using Altinn.Correspondence.Persistence.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Altinn.Correspondence.Tests.TestingRepository;

public class CorrespondenceSearchQuerySqlTests
{
    [Fact]
    public void RecipientAndSender_SplitsPartyFiltersIntoIndexBranches()
    {
        var sql = Sql(
            role: CorrespondencesRoleType.RecipientAndSender,
            from: DateTimeOffset.Parse("2026-11-27T23:00:00Z"),
            to: DateTimeOffset.Parse("2026-11-30T22:59:59.999Z"),
            status: null,
            sendersReference: null);

        Assert.Contains("UNION", sql, StringComparison.Ordinal);
        Assert.Contains("\"ServiceOwnerId\" =", sql, StringComparison.Ordinal);
        Assert.Contains("\"Sender\" =", sql, StringComparison.Ordinal);
        Assert.Contains("\"Recipient\" =", sql, StringComparison.Ordinal);
        Assert.Contains("\"RequestedPublishTime\" >", sql, StringComparison.Ordinal);
        Assert.Contains("\"RequestedPublishTime\" <", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("\"OriginalRequest\"", sql, StringComparison.Ordinal);
        Assert.Equal(4, CountOf(sql, "LIMIT @"));
    }

    [Fact]
    public void Sender_UsesServiceOwnerAndSenderBranchesOnly()
    {
        var sql = Sql(
            role: CorrespondencesRoleType.Sender,
            from: null,
            to: null,
            status: CorrespondenceStatus.Published,
            sendersReference: "ref-1");

        Assert.Contains("\"ServiceOwnerId\" =", sql, StringComparison.Ordinal);
        Assert.Contains("\"Sender\" =", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("\"Recipient\" =", sql, StringComparison.Ordinal);
        Assert.Contains("\"SendersReference\" =", sql, StringComparison.Ordinal);
        Assert.Contains("\"Status\" =", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("\"RequestedPublishTime\" >", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("\"RequestedPublishTime\" <", sql, StringComparison.Ordinal);
        Assert.Equal(3, CountOf(sql, "LIMIT @"));
    }

    [Fact]
    public void Recipient_WithoutStatus_FiltersCurrentStatusOnOneBranch()
    {
        var sql = Sql(
            role: CorrespondencesRoleType.Recipient,
            from: DateTimeOffset.Parse("2026-11-27T23:00:00Z"),
            to: null,
            status: null,
            sendersReference: null);

        Assert.DoesNotContain("UNION", sql, StringComparison.Ordinal);
        Assert.Contains("\"Recipient\" =", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("\"Sender\" =", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("\"ServiceOwnerId\" =", sql, StringComparison.Ordinal);
        Assert.Contains("\"RequestedPublishTime\" >", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("\"RequestedPublishTime\" <", sql, StringComparison.Ordinal);
        Assert.Contains("NOT IN (0, 1, 11)", sql, StringComparison.Ordinal);
        Assert.Equal(2, CountOf(sql, "LIMIT @"));
    }

    [Fact]
    public void Recipient_WithHiddenStatus_DoesNotScanCorrespondences()
    {
        var sql = Sql(
            role: CorrespondencesRoleType.Recipient,
            from: DateTimeOffset.Parse("2026-11-27T23:00:00Z"),
            to: DateTimeOffset.Parse("2026-11-30T22:59:59.999Z"),
            status: CorrespondenceStatus.ReadyForPublish,
            sendersReference: null);

        Assert.Contains("WHERE FALSE", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("\"Recipient\"", sql, StringComparison.Ordinal);
    }

    private static string Sql(
        CorrespondencesRoleType role,
        DateTimeOffset? from,
        DateTimeOffset? to,
        CorrespondenceStatus? status,
        string? sendersReference)
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql("Host=localhost;Database=dummy")
            .Options;
        using var context = new ApplicationDbContext(options);
        var repository = new CorrespondenceRepository(context, NullLogger<ICorrespondenceRepository>.Instance);

        return repository.BuildCorrespondenceSearchQuery(
            "brg-troliv-varsling-correspondence",
            1000,
            from,
            to,
            status,
            "01010058844",
            role,
            sendersReference).ToQueryString();
    }

    private static int CountOf(string text, string value)
    {
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }

        return count;
    }
}
