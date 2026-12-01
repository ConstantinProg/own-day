using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace OwnDay.Infrastructure.Persistence.Migrations;

[DbContext(typeof(OwnDayDbContext))]
[Migration("20261201120000_ScopeGoalAssessmentsToRoute")]
public sealed class ScopeGoalAssessmentsToRoute : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.AddColumn<int>("GoalAssessmentRouteVersion", "learning_lessons", type: "integer", nullable: true);

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DO $$ BEGIN
                IF EXISTS (SELECT 1 FROM learning_lessons WHERE "GoalAssessmentRouteVersion" IS NOT NULL) THEN
                    RAISE EXCEPTION 'Goal assessment records require a compatible reader.';
                END IF;
            END $$;
            """);
        migrationBuilder.DropColumn("GoalAssessmentRouteVersion", "learning_lessons");
    }
}
