using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations
{
    /// <summary>Lets both runtime roles update a kept mileage figure; neither may delete one.</summary>
    public partial class PermitMileageCandidateUpdates : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            if (ActiveProvider == "Microsoft.EntityFrameworkCore.SqlServer")
            {
                migrationBuilder.Sql("""
                    REVOKE UPDATE ON OBJECT::[dbo].[WorkMileageCandidates] FROM [pegasus_web_runtime_role];
                    REVOKE UPDATE ON OBJECT::[dbo].[WorkMileageCandidates] FROM [pegasus_worker_runtime_role];
                    GRANT UPDATE ON OBJECT::[dbo].[WorkMileageCandidates] TO [pegasus_web_runtime_role];
                    GRANT UPDATE ON OBJECT::[dbo].[WorkMileageCandidates] TO [pegasus_worker_runtime_role];
                    """);
            }
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            if (ActiveProvider == "Microsoft.EntityFrameworkCore.SqlServer")
            {
                migrationBuilder.Sql("""
                    REVOKE UPDATE ON OBJECT::[dbo].[WorkMileageCandidates] FROM [pegasus_web_runtime_role];
                    REVOKE UPDATE ON OBJECT::[dbo].[WorkMileageCandidates] FROM [pegasus_worker_runtime_role];
                    DENY UPDATE ON OBJECT::[dbo].[WorkMileageCandidates] TO [pegasus_web_runtime_role];
                    DENY UPDATE ON OBJECT::[dbo].[WorkMileageCandidates] TO [pegasus_worker_runtime_role];
                    """);
            }
        }
    }
}
