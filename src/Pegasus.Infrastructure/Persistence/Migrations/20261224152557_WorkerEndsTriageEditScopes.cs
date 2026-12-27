using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pegasus.Infrastructure.Persistence.Migrations
{
    /// <summary>Lets the Worker end the edit left on a Triage its automatic link closes.</summary>
    public partial class WorkerEndsTriageEditScopes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            if (ActiveProvider == "Microsoft.EntityFrameworkCore.SqlServer")
            {
                migrationBuilder.Sql("GRANT SELECT, DELETE ON OBJECT::[dbo].[EditScopes] TO [pegasus_worker_runtime_role];");
            }
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            if (ActiveProvider == "Microsoft.EntityFrameworkCore.SqlServer")
            {
                migrationBuilder.Sql("REVOKE SELECT, DELETE ON OBJECT::[dbo].[EditScopes] FROM [pegasus_worker_runtime_role];");
            }
        }
    }
}
