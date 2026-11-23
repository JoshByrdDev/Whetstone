using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Whetstone.Migrations
{
    /// <summary>
    /// A peer review on a project of several repos is of every repo its branch is in, not one
    /// (ReviewTarget.Repos), and each staged comment says which repo it is about (ReviewComment.Repo).
    /// The one repo a review already named becomes its list of one, and every comment on a file of it
    /// is that repo's - the only repo it could have been about.
    /// </summary>
    public partial class ReviewOfSeveralRepos : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.RenameColumn(
                name: "Repo",
                table: "ReviewTargets",
                newName: "Repos");

            migrationBuilder.AddColumn<string>(
                name: "Repo",
                table: "ReviewComments",
                type: "TEXT",
                maxLength: 128,
                nullable: true);

            migrationBuilder.Sql(
                "UPDATE ReviewComments SET Repo = (SELECT r.Repos FROM ReviewTargets r WHERE r.TicketId = ReviewComments.TicketId) "
                + "WHERE FilePath IS NOT NULL AND FilePath <> ''");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Repo",
                table: "ReviewComments");

            migrationBuilder.RenameColumn(
                name: "Repos",
                table: "ReviewTargets",
                newName: "Repo");
        }
    }
}
