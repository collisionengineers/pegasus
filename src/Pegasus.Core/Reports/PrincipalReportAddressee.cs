using Pegasus.Core.Cases;

namespace Pegasus.Core.Reports;

public enum PrincipalReportAddresseeMode { PrincipalNameAndAddress, TypedLines }

/// <summary>The Principal's addressee on its reports and fee notes.</summary>
public sealed record PrincipalReportAddressee(
    PrincipalReportAddresseeMode Mode = PrincipalReportAddresseeMode.PrincipalNameAndAddress,
    string? TypedLines = null,
    bool ReportFaoTheCourt = true,
    bool FeeNoteFaoTheCourt = false)
{
    public static PrincipalReportAddressee Default { get; } = new();

    public static PrincipalReportAddressee Normalize(PrincipalReportAddressee value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (!Enum.IsDefined(value.Mode)) throw new ArgumentException("Unknown addressee mode.", nameof(value));
        if (value.Mode == PrincipalReportAddresseeMode.PrincipalNameAndAddress) return value with { TypedLines = null };
        var lines = (value.TypedLines ?? string.Empty).Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var text = string.Join('\n', lines);
        if (text.Length == 0 || text.Length > ContactDirectoryPolicy.MaximumAddressLength)
            throw new ArgumentException("Enter at least one addressee line within the address length limit.", nameof(value));
        return value with { TypedLines = text };
    }
}
