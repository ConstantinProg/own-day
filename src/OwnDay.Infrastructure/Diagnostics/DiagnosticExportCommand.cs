namespace OwnDay.Infrastructure.Diagnostics;

internal static class DiagnosticExportCommand
{
    internal static bool TryParse(string arguments, out DiagnosticExportMode mode) =>
        TryParse(arguments, out mode, out _);

    internal static bool TryParse(string arguments, out DiagnosticExportMode mode, out Guid? incidentId)
    {
        incidentId = null;
        if (arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries) is [var command, var value] &&
            command.Equals("incident", StringComparison.OrdinalIgnoreCase) && Guid.TryParseExact(value, "D", out var id))
        {
            mode = DiagnosticExportMode.Incident;
            incidentId = id;
            return true;
        }
        switch (arguments.Trim().ToLowerInvariant())
        {
            case "":
                mode = DiagnosticExportMode.Full;
                return true;
            case "recent":
                mode = DiagnosticExportMode.Recent;
                return true;
            case "last":
                mode = DiagnosticExportMode.Last;
                return true;
            default:
                mode = default;
                return false;
        }
    }
}
