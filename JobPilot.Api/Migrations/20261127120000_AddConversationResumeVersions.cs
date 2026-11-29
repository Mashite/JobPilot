using JobPilot.Api.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace JobPilot.Api.Migrations;

[DbContext(typeof(JobPilotDbContext))]
[Migration("20261127120000_AddConversationResumeVersions")]
public sealed class AddConversationResumeVersions : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<Guid>("ConversationId", "AgentWorkflows", nullable: true);
        migrationBuilder.AddColumn<int>("ResumeVersion", "AgentWorkflows", nullable: true);
        migrationBuilder.AddColumn<int>("JobApplicationId", "AgentWorkflows", nullable: true);
        migrationBuilder.AddColumn<string>("Employer", "AgentWorkflows", maxLength: 200, nullable: true);
        migrationBuilder.CreateIndex("IX_AgentWorkflows_ConversationId_ResumeVersion", "AgentWorkflows",
            new[] { "ConversationId", "ResumeVersion" }, unique: true,
            filter: "[ConversationId] IS NOT NULL AND [ResumeVersion] IS NOT NULL");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex("IX_AgentWorkflows_ConversationId_ResumeVersion", "AgentWorkflows");
        migrationBuilder.DropColumn("ConversationId", "AgentWorkflows");
        migrationBuilder.DropColumn("ResumeVersion", "AgentWorkflows");
        migrationBuilder.DropColumn("JobApplicationId", "AgentWorkflows");
        migrationBuilder.DropColumn("Employer", "AgentWorkflows");
    }
}
