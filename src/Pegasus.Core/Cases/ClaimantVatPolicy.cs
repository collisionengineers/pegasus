namespace Pegasus.Core.Cases;

/// <summary>Reads the claimant's VAT registration from an instruction or stored flag.</summary>
public static class ClaimantVatPolicy
{
    public static bool TryParseInstruction(string? text, out bool value)
    {
        var normalized = text?.Trim();
        if (string.Equals(normalized, "Yes", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, "VAT registered", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, "is VAT registered", StringComparison.OrdinalIgnoreCase))
        {
            value = true;
            return true;
        }

        if (string.Equals(normalized, "No", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, "isn't VAT registered", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, "Not VAT registered", StringComparison.OrdinalIgnoreCase))
        {
            value = false;
            return true;
        }

        value = false;
        return false;
    }

    public static bool TryParseFlag(string? text, out bool value) => bool.TryParse(text?.Trim(), out value);
}
