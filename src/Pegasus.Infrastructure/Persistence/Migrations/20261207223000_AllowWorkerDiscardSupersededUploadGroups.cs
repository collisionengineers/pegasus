using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations;

/// <summary>Additive: allow the Worker role to discard superseded manual-upload groups and record their history row.</summary>
[DbContext(typeof(PegasusDbContext))]
[Migration("20261207223000_AllowWorkerDiscardSupersededUploadGroups")]
public partial class AllowWorkerDiscardSupersededUploadGroups : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("GRANT UPDATE ON OBJECT::[dbo].[IntakeSubmissionGroups] TO [pegasus_worker_runtime_role];");
        migrationBuilder.Sql("GRANT INSERT ON OBJECT::[dbo].[IntakeSubmissionGroupHistory] TO [pegasus_worker_runtime_role];");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("REVOKE INSERT ON OBJECT::[dbo].[IntakeSubmissionGroupHistory] FROM [pegasus_worker_runtime_role];");
        migrationBuilder.Sql("REVOKE UPDATE ON OBJECT::[dbo].[IntakeSubmissionGroups] FROM [pegasus_worker_runtime_role];");
    }
}
