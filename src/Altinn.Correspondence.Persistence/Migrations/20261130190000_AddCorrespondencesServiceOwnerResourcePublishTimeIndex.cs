using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Altinn.Correspondence.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddCorrespondencesServiceOwnerResourcePublishTimeIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Lets the service-owner branch of GetCorrespondences satisfy ServiceOwnerId, ResourceId
            // and ORDER BY RequestedPublishTime DESC LIMIT from one index, matching the sender and recipient indexes.
            migrationBuilder.Sql(
                "CREATE INDEX CONCURRENTLY IF NOT EXISTS \"IX_Correspondences_ServiceOwnerId_ResourceId_PublishTime\" " +
                "ON correspondence.\"Correspondences\" (\"ServiceOwnerId\", \"ResourceId\", \"RequestedPublishTime\" DESC, \"Id\");",
                suppressTransaction: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                "DROP INDEX CONCURRENTLY IF EXISTS correspondence.\"IX_Correspondences_ServiceOwnerId_ResourceId_PublishTime\";",
                suppressTransaction: true);
        }
    }
}
