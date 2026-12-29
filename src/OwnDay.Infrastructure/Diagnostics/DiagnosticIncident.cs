using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OwnDay.Application.Learning.Requests;
using OwnDay.Domain;
using OwnDay.Infrastructure.Persistence;

namespace OwnDay.Infrastructure.Diagnostics;

internal static class DiagnosticIncident
{
    internal const string Code = "behavioral_incident";

    internal static async Task<Guid> RegisterAsync(OwnDayDbContext db, UserId owner, DateTime now, string arguments,
        DiagnosticText? text, ApplicationVersion build, CancellationToken token)
    {
        var requestId = await db.Set<LearningRequest>().Where(row => row.UserId == owner && row.ReceivedAt <= now)
            .OrderByDescending(row => row.ReceivedAt).ThenByDescending(row => row.Sequence)
            .Select(row => (Guid?)row.Id).FirstOrDefaultAsync(token);
        var fence = await db.Set<DiagnosticFence>().AsNoTracking().SingleOrDefaultAsync(row => row.OwnerId == owner.Value, token);
        var id = Guid.CreateVersion7();
        var value = arguments.Trim();
        var comment = value.Length is > 0 and <= 1024 ? text?.Filter(value) : null;
        var commentStatus = value.Length switch
        {
            0 => "absent",
            > 1024 => "size_limit",
            _ => comment is null ? "excluded" : "present"
        };
        var data = JsonSerializer.Serialize(new
        {
            detail = new { comment, commentStatus, build, selection = "latest_learning_receipt" }
        }, JsonSerializerOptions.Web);
        db.Add(new DiagnosticEvent(id, owner.Value, fence?.Generation ?? Guid.Empty, now, "feedback", Code,
            "info", requestId ?? id, requestId, null, null, 1, "tester", data, fence?.DetailGeneration ?? Guid.Empty));
        return id;
    }
}
