using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations;

/// <summary>Retains work mileage sources and their successive decisions.</summary>
[DbContext(typeof(PegasusDbContext))]
[Migration("20261206030000_WorkMileageCandidates")]
public partial class WorkMileageCandidates : Migration
{
    private static readonly string[] DecisionSequenceColumns = ["CandidateId", "Sequence"];
    private static readonly string[] CandidateIdentityColumns = ["WorkId", "SourceKind", "SourceIdentity", "Occurrence"];
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "WorkMileageCandidates",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                WorkId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                SourceKind = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: false),
                Rank = table.Column<int>(type: "int", nullable: false),
                SourceIdentity = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: false),
                DataSourceKind = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                DataSourceLabel = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                Occurrence = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                Value = table.Column<long>(type: "bigint", nullable: true),
                Unit = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: true),
                RawText = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: true),
                ObservedAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                Qualifier = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: false),
                Registration = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: true),
                ArrivedWithInstruction = table.Column<bool>(type: "bit", nullable: false),
                PolicyKey = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                PolicyVersion = table.Column<int>(type: "int", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_WorkMileageCandidates", item => item.Id);
                table.ForeignKey("FK_WorkMileageCandidates_CaseWorks_WorkId", item => item.WorkId, "CaseWorks", "Id", onDelete: ReferentialAction.Restrict);
            });
        migrationBuilder.CreateIndex(
            name: "IX_WorkMileageCandidates_WorkId_SourceKind_SourceIdentity_Occurrence",
            table: "WorkMileageCandidates",
            columns: CandidateIdentityColumns,
            unique: true);
        migrationBuilder.CreateTable(
            name: "WorkMileageEmptyStates",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                WorkId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                Reason = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                RecordedAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_WorkMileageEmptyStates", item => item.Id);
                table.ForeignKey("FK_WorkMileageEmptyStates_CaseWorks_WorkId", item => item.WorkId, "CaseWorks", "Id", onDelete: ReferentialAction.Restrict);
            });
        migrationBuilder.CreateIndex(name: "IX_WorkMileageEmptyStates_WorkId", table: "WorkMileageEmptyStates", column: "WorkId");
        migrationBuilder.CreateTable(
            name: "WorkMileageDecisions",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                CandidateId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                Sequence = table.Column<int>(type: "int", nullable: false),
                CheckOutcome = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: false),
                CheckReason = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                ObservationId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                Decision = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: false),
                DecisionReason = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                DecidedAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_WorkMileageDecisions", item => item.Id);
                table.ForeignKey("FK_WorkMileageDecisions_WorkMileageCandidates_CandidateId", item => item.CandidateId, "WorkMileageCandidates", "Id", onDelete: ReferentialAction.Restrict);
            });
        migrationBuilder.CreateIndex(name: "IX_WorkMileageDecisions_CandidateId_Sequence", table: "WorkMileageDecisions", columns: DecisionSequenceColumns, unique: true);
        migrationBuilder.Sql("""
            GRANT SELECT, INSERT ON OBJECT::[dbo].[WorkMileageCandidates] TO [pegasus_web_runtime_role];
            GRANT SELECT, INSERT ON OBJECT::[dbo].[WorkMileageCandidates] TO [pegasus_worker_runtime_role];
            DENY UPDATE, DELETE ON OBJECT::[dbo].[WorkMileageCandidates] TO [pegasus_web_runtime_role];
            DENY UPDATE, DELETE ON OBJECT::[dbo].[WorkMileageCandidates] TO [pegasus_worker_runtime_role];
            GRANT SELECT, INSERT ON OBJECT::[dbo].[WorkMileageEmptyStates] TO [pegasus_web_runtime_role];
            GRANT SELECT, INSERT ON OBJECT::[dbo].[WorkMileageEmptyStates] TO [pegasus_worker_runtime_role];
            DENY UPDATE, DELETE ON OBJECT::[dbo].[WorkMileageEmptyStates] TO [pegasus_web_runtime_role];
            DENY UPDATE, DELETE ON OBJECT::[dbo].[WorkMileageEmptyStates] TO [pegasus_worker_runtime_role];
            GRANT SELECT, INSERT ON OBJECT::[dbo].[WorkMileageDecisions] TO [pegasus_web_runtime_role];
            GRANT SELECT, INSERT ON OBJECT::[dbo].[WorkMileageDecisions] TO [pegasus_worker_runtime_role];
            DENY UPDATE, DELETE ON OBJECT::[dbo].[WorkMileageDecisions] TO [pegasus_web_runtime_role];
            DENY UPDATE, DELETE ON OBJECT::[dbo].[WorkMileageDecisions] TO [pegasus_worker_runtime_role];
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "WorkMileageDecisions");
        migrationBuilder.DropTable(name: "WorkMileageEmptyStates");
        migrationBuilder.DropTable(name: "WorkMileageCandidates");
    }
}
