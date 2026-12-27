namespace Pegasus.Core.Tests.Intake.ThirdPartyReports;

/// <summary>Invented values in the document shapes of a GT Estimate Audit pack.</summary>
internal static class VmgPack
{
    internal const string EngineerReport = """
        Created: 02/12/2026 Page 1 | 7 Claim Id: 3000001
        Claim Summary
        Company Work Provider
        EXAMPLE WORK PROVIDER LTD Work Provider 010
        Claim Number Policy Number
        VMG-100001
        Accident Date Repairer
        17/09/2026 EXAMPLE REPAIRER LTD
        Addresses
        Eng. Company
        AUDAGLASS ENGINEERING LTD, 1 EXAMPLE ROAD, CV1 1AA, COVENTRY
        Estimate Details
        Estimate ID Estimate Version
        CLM3000001 1
        Estimate Status Status Date
        Authorised 17/11/2026 08:54
        First Rec. Date Engineer
        23/09/2026 16:41 Example Engineer
        Engineer Report w/o Images
        Claim Number: VMG-100001
        Created: 02/12/2026 Page 2 | 7 Claim Id: 3000001
        Repair&Vehicle Details
        Vehicle Details
        Miles 40,881
        Make - Model FORD FOCUS
        Registration No AB16CDE
        VIN WF0AXXGCDA1A23456
        Market Value £15,170.00
        GtEstimate Web | Estimate ID: CLM3000001
        """;

    internal const string Estimate = """
        Estimate Report w/o images
        Claim Number: VMG-100001
        Created: 02/12/2026
        GtEstimate Web | Estimate ID: CLM3000001
        """;

    internal const string Authority = """
        Authority Details
        Estimate ID Estimate Version Calculation Date Authorised Date
        CLM3000001 1 17/11/2026 08:53 17/11/2026 08:54
        Claim Summary
        Vehicle Details
        Estimate Summary
        Totals
        Grand Total Exc. VAT £1,870.82
        Authority Note
        Claim Number: VMG-100001
        Created: 02/12/2026 Page 2 | 2 Claim Id: 3000001
        Supplementary costs are controlled, and a total loss is avoided.
        """;

    internal const string Invoice = """
        Tax Invoice
        Bill to
        EXAMPLE WORK PROVIDER LTD
        vMobility Group Limited
        Amount due
        £2,244.99
        Invoice number
        INV-100001
        Reference
        MEM600001
        Description Quantity Price Tax Amount
        VMG-100001 MEM600001 Example Driver Labour 1 971.00 20% 971.00
        VMG-100001 MEM600001 Example Driver Parts 1 176.04 20% 176.04
        VMG-100001 MEM600001 Example Driver Paint & Materials 1 592.73 20% 592.73
        VMG-100001 MEM600001 Example Driver Additional charges 1 131.05 20% 131.05
        Subtotal 1,870.82
        Total VAT 20% 374.17
        Total 2,244.99
        Amount due £2,244.99
        """;

    internal const string FeeInvoice = """
        Tax Invoice
        Bill to
        EXAMPLE WORK PROVIDER LTD
        vMobility Group Limited
        Amount due
        £48.00
        Invoice number
        INV-100002
        Reference
        MEM600001 Eng Fees
        Description Quantity Price Tax Amount
        VMG-100001 MEM600001 Example Driver Engineering Fees 1 40.00 20% 40.00
        Subtotal 40.00
        Total VAT 20% 8.00
        Total 48.00
        Amount due £48.00
        """;

    internal const string PhotoReport = """
        Photo-Report
        Page 1 of 2
        PHOTO_001.jpg PHOTO_002.jpg
        Page 2 of 2
        PHOTO_003.jpg PHOTO_004.jpg
        """;
}
