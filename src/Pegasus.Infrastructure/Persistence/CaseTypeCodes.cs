using Pegasus.Core.Cases;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// The one persisted vocabulary of <see cref="CaseType"/>. Parsing is exact:
/// a code that is not one of these three is corrupt data.
/// </summary>
internal static class CaseTypeCodes
{
    public const string Inspection = "inspection";
    public const string Audit = "audit";
    public const string Triage = "triage";

    public static string ToCode(CaseType value) => value switch
    {
        CaseType.Inspection => Inspection,
        CaseType.Audit => Audit,
        CaseType.Triage => Triage,
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, "Unknown case type.")
    };

    public static CaseType Parse(string value) => value switch
    {
        Inspection => CaseType.Inspection,
        Audit => CaseType.Audit,
        Triage => CaseType.Triage,
        _ => throw new InvalidDataException($"Unknown persisted case type '{value}'.")
    };
}
