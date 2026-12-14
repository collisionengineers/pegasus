using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Pegasus.Core.Cases;
using Pegasus.Core.Intake;
using Pegasus.Infrastructure.Intake;

namespace Pegasus.IntegrationTests;

/// <summary>
/// The top-15 instruction profiles against their own immutable originals, read
/// through the real reader, selected by the real document-profile selector and
/// extracted by the real policy.
///
/// One row per original. A batch that adds a profile adds ROWS here — its
/// samples, their recorded hashes, the identity an independent labeller read
/// off the document, and the neighbouring values that must never be mistaken
/// for it. It does not add a test.
///
/// What this asserts, and deliberately no more:
///
/// <list type="number">
/// <item>Every cited original resolves under the reference pack and hashes to
/// what the pack records. An expectation about bytes nobody has is not
/// evidence.</item>
/// <item>The document, and nothing about how it arrived, selects the profile
/// the labeller assigned it.</item>
/// <item>Zero WRONG identity. Where the labeller read a claimant, a
/// reference, a registration or a date off the original, extraction either
/// agrees or has nothing to say; it never confidently says something else.
/// That is the acceptance gate each method file proposes.</item>
/// <item>No neighbouring party's, address's or date's value ever arrives as
/// the claimant's identity.</item>
/// </list>
///
/// The broad inventory does not assert a coverage floor. The exact-field tests
/// below do require every independently labelled value in their bounded fixtures;
/// an absent expected field is a failure, not safe abstention. Five samples per
/// principal prove examples, not production accuracy, and the implementation
/// plan is explicit that no accuracy threshold may be claimed without
/// operator-labelled holdouts. So recall, ambiguity and missing counts are
/// MEASURED and written to
/// <c>artifacts/evaluation/v1-intake/top15-instruction-corpus.md</c> as a
/// per-profile, per-field matrix for the owner to read, rather than being
/// turned into a number a passing test would imply had been accepted.
///
/// A sample that cannot be read completely is recorded INCONCLUSIVE with its
/// reason. Inconclusive is not a pass and is never counted as one.
/// </summary>
[Trait("Category", "Corpus")]
public sealed class Top15InstructionCorpusTests
{
    private static readonly DateTimeOffset ProcessedAtUtc =
        new(2026, 9, 6, 12, 0, 0, TimeSpan.Zero);

    /// <summary>
    /// The least text a read must recover before its result means anything.
    /// Every original in this corpus is a page or more of correspondence; a
    /// couple of hundred characters is a floor no genuine one is near.
    /// </summary>
    private const int MinimumRecoveredCharacters = 200;

    /// <summary>
    /// The identity an independent labeller read off one original, in the
    /// canonical form the pipeline produces: a name and a reference as
    /// printed, a registration with its spacing removed, dates as dates.
    /// A null means the labeller recorded the field as absent or ambiguous —
    /// nothing is asserted about it beyond the negatives below.
    /// </summary>
    internal sealed record ExpectedIdentity(
        string? ClaimantName,
        string? ClaimNumber,
        string? VehicleRegistration,
        DateOnly? DateOfIncident);

    /// <summary>
    /// A value printed on the original under a DIFFERENT label, and the field
    /// it must never arrive as. <c>Field</c> null means it must not arrive as
    /// any of the identity fields.
    /// </summary>
    internal sealed record NeighbouringValue(string? Field, string Value, string Why);

    internal sealed record SampleExpectation(
        string Profile,
        string PackRelativePath,
        string Sha256,
        ExpectedIdentity Identity,
        NeighbouringValue[] Negatives);

    private sealed record FwExpectation(
        string PackRelativePath,
        string Sha256,
        string Claimant,
        string Reference,
        string Registration,
        string Vehicle,
        DateOnly IncidentDate,
        string AccidentLocation,
        string? InspectionLocation,
        string Circumstances);

    private sealed record QclExpectation(
        string PackRelativePath,
        string Sha256,
        string Claimant,
        string Reference,
        string Registration,
        string Vehicle,
        DateOnly IncidentDate,
        string Location);

    private sealed record OakExpectation(
        string PackRelativePath,
        string Sha256,
        string Claimant,
        string Reference,
        string Registration,
        string? Model,
        DateOnly IncidentDate,
        string InspectionAddress,
        string Circumstances,
        string Source);

    private const string CorpusRoot = "principal-docs/original-mapper-instruction-corpus";

    /// <summary>
    /// Batch 1: QDOS and PCH. The remaining thirteen profiles' rows are added
    /// by their own batches, against the same four assertions.
    ///
    /// The QDOS identity comes from each letter's clean page-one header. Three
    /// of the five originals have genuine source-level row shift in their
    /// details table — labels and values zippered from different rows,
    /// confirmed against the rendered pages — so the labeller used the header
    /// where it gave an unambiguous corroborating value and recorded the rest
    /// ambiguous rather than reassigning it. The scrambled rows are the
    /// negatives.
    /// </summary>
    internal static readonly SampleExpectation[] Expectations =
    [
        new(
            "QDOS",
            $"{CorpusRoot}/QDOS 01.pdf",
            "21ad661ea450a7d05a082da8742f5ea0d6bb6917db5b5b290ab2dabe78c04ede",
            new("Ms Angela Feetham", "LR/ND/45143/1", "NG22FVH", new(2026, 5, 2)),
            [
                new("Vehicle registration", "NJ63YOF", "TP Registration: the third party's."),
                new("Claimant name", "Ageas Insurance Limited", "TP Representative Name."),
                new(
                    "Vehicle description",
                    "NISSAN X-TRAIL TEKNA DCI",
                    "TP Vehicle: the third party's vehicle."),
                new(
                    "Accident circumstances",
                    "Damage Area",
                    "Damage is not an account of how the accident happened.")
            ]),
        new(
            "QDOS",
            $"{CorpusRoot}/QDOS 02.pdf",
            "854ad91f463010780fc91e9c08961546d05c5c6f29cdf8320ae0fdad52d94d91",
            new("Mr Timothy Lewis", "AKH/ND/45078/1", "GO13UCS", new(2026, 5, 1)),
            [
                new("Vehicle registration", "RA75OZP", "TP Registration."),
                new(
                    "Vehicle description",
                    "VOLVO XC40 PLUS PRO B4 MHEV AUTO",
                    "TP Vehicle."),
                new("Claimant name", "AIG UK LTD", "TP Representative Name."),
                new(
                    "Accident circumstances",
                    "Damage Area",
                    "Damage is not an account of how the accident happened.")
            ]),
        new(
            "QDOS",
            $"{CorpusRoot}/QDOS 03.pdf",
            "f6961bc33ec46f3e6312f9818f12b1b116a1645407f7e342c0d41806be88efef",
            // The reference row prints "MW/45101/1"; the details table is row
            // shifted and the header is the ground truth.
            new("Mr Andrew Adams", "MW/45101/1", "PY07FWD", new(2026, 5, 2)),
            [
                new(
                    "Vehicle registration",
                    "Wear and tear",
                    "The row-shifted TP Registration slot; not a registration despite the label."),
                new(
                    "Vehicle description",
                    "KIA SPORTAGE KX-1 CRDI",
                    "A TP vehicle description in the TP Representative slot."),
                new(null, "Undriveable", "Vehicle status, not an identity or a circumstance.")
            ]),
        new(
            "QDOS",
            $"{CorpusRoot}/QDOS 04.pdf",
            "c78c2dcf87c3f2949cbe446840cbaa17cd54098b89b9972a43a84309d2cdc56b",
            new("Mr Thomas Wilson", "MW/45117/1", "CK62TXA", new(2026, 5, 3)),
            [
                new("Vehicle description", "VAUXHALL CORSA SPORT", "A TP vehicle description."),
                new(null, "Undriveable", "Vehicle status, not an identity or a circumstance.")
            ]),
        new(
            "QDOS",
            $"{CorpusRoot}/QDOS 05.pdf",
            "080bec20fd211188ca8e19404ff518ed8396c348e381c6d2a2fda53fd0f0af94",
            // "Our Ref" prints as "/45160/1" with no initials prefix, unlike
            // every other original. Flagged by the labeller rather than
            // corrected, so nothing is asserted about the reference here.
            new("Mr Jamie Elder", null, "FD70ONU", new(2026, 5, 2)),
            [
                new(
                    "Vehicle description",
                    "PEUGEOT EXPERT S STANDARD BLUE HDI",
                    "A TP vehicle description."),
                new(
                    "Inspection address",
                    "Gordon Marshall Coachworks",
                    "A repairer address does not prove a physical inspection.")
            ]),
        new(
            "PCH",
            $"{CorpusRoot}/PCH 01.DOC",
            "87181b81f0fd3c59001178be782bcdfdb0efd504bb311491329d50896dbb94a4",
            new("Mrs Adam Bielecka", "573942", "VN20XFC", new(2026, 3, 31)),
            [
                new("Claim number", "MRPC0103479703-LS", "Insurer Policy No, a different party's."),
                new("Claimant name", "Hannah Hammill", "The sender of the instruction message."),
                new(null, "01/04/2026", "Hire Out Date: when a replacement car was supplied."),
                new(
                    "Claimant address",
                    "1210 Centre Park Square",
                    "The supplier's footer address.")
            ]),
        new(
            "PCH",
            $"{CorpusRoot}/PCH 02.DOC",
            "66f29af7613f63cc6c8ce13286db9905e6456574ebdb8aa9308806ca494746bd",
            new("Ms Angela Abdallah", "573425", "XS02ANG", new(2026, 3, 20)),
            [
                new("Claim number", "MS1000743098Y0", "Insurer Policy No."),
                new("Claimant name", "Hannah Hammill", "The sender of the instruction message."),
                new(null, "23/03/2026", "Hire Out Date.")
            ]),
        new(
            "PCH",
            $"{CorpusRoot}/PCH 03.DOC",
            "e9242909d2e4be91e35a4c90ada904f2d832fca3e126d2ea224bc1d0cc4d6a27",
            new("Mr Daniel Broome", "572566", "BD69NJY", new(2026, 3, 4)),
            [
                // The clearest evidence in the corpus that driver and claimant
                // are two roles: two different people, one surname.
                new("Claimant name", "Mrs Nicky Broome", "Driver: a separate labelled role."),
                new("Claim number", "P68716723-1", "Insurer Policy No."),
                new(
                    "Inspection address",
                    "in use",
                    "A statement about whether the car is driven, not a place.")
            ]),
        new(
            "PCH",
            $"{CorpusRoot}/PCH 04.DOC",
            "a2fa3a75cb7aee3fcb634692dc8abc3cdebd56fa7be7fb5471f62439d1aeb80c",
            // A corporate claimant: the field must accept a company name.
            new("Westons Group Ltd", "574289", "BD22GZW", new(2026, 3, 3)),
            [
                new(
                    "Claimant name",
                    "Miss Carolann Hughes",
                    "The driver of the corporate claimant's vehicle."),
                new("Claim number", "NM050028493", "Insurer Policy No.")
            ]),
        new(
            "PCH",
            $"{CorpusRoot}/PCH 05.DOC",
            "e5e6a84abe062fc5130d77b950a7fb5465f46560eb99879fc9171f0e4bafca05",
            new("Mr Junior Cover", "573923", "JR07CVR", new(2026, 3, 31)),
            [
                new("Claim number", "LN92101512821", "Insurer Policy No."),
                new(null, "02/04/2026", "Hire Out Date.")
            ]),
        new(
            "FW",
            $"{CorpusRoot}/FW 01.msg",
            "448cb639dffea48acb76c3cc68d3457028e7c600c06caa4e166d236266503512",
            new("Mr Dan-gabriel Ilie", "29679-01", "BA69UMG", new(2026, 5, 5)),
            [
                new("Claimant name", "MrMartin", "Third Party Name."),
                new("Vehicle registration", "FG19VFL", "Third Party Reg."),
                new("Vehicle make", "Ford TRANSIT CONNECT", "The third party's vehicle.")
            ]),
        new(
            "FW",
            $"{CorpusRoot}/FW 02.msg",
            "db2572722d94ead8f15337368eec36ea6cfaa72f1a62f1d07bb6fbfc7f8e4d50",
            new("Catalin Anghelache", "29626-01", "KS21JUW", new(2026, 4, 15)),
            [
                new("Vehicle registration", "RE71KFD", "Third Party Reg."),
                new("Vehicle make", "Ford TRANSIT CONNECT", "The third party's vehicle.")
            ]),
        new(
            "FW",
            $"{CorpusRoot}/FW 03.msg",
            "34e712ed176dc36135ed4e55badea0ff3c9897a8ea6d25fbad976e590223e45f",
            new("Mr Mohammed Zafran", "29667-01", "RX66FLG", new(2026, 4, 30)),
            [
                new("Vehicle registration", "VO69MKZ", "Third Party Reg."),
                new("Vehicle make", "Mercedes-Benz GLA", "The third party's vehicle.")
            ]),
        new(
            "FW",
            $"{CorpusRoot}/FW 04.msg",
            "071dd9a8f16c16b368d52742848fae65fb1d79912e176a4abc49163a76b724d1",
            new("Mr Mebrahtom Debesay", "29680-01", "KP22LRL", new(2026, 5, 5)),
            [
                new("Vehicle registration", "BG06UYX", "Third Party Reg."),
                new("Vehicle make", "Ford KA COLLECTION", "The third party's vehicle.")
            ]),
        new(
            "FW",
            $"{CorpusRoot}/FW 05.msg",
            "cd6df4397aec439baa5223bb549a4e0579ab9e6c09fc935e5159f3ac10a5bfa3",
            new("Mr Yunus Mohammed Abdul Amin", "29674-01", "RE05XEX", new(2026, 5, 4)),
            [
                new("Claimant name", "Asaad", "Third Party Name."),
                new("Vehicle registration", "AP10FBF", "Third Party Reg."),
                new("Vehicle make", "Toyota VERSO", "The third party's vehicle.")
            ]),
        new(
            "QCL",
            $"{CorpusRoot}/QCL 01.docx",
            "cb6b0f120d2e8d06a2e79e0b97f6326ab12395a1c9cfc60cc3f8ad6e1744bac7",
            new("Mr Hamza Ahmad", "225880.TA", "AY19LTW", new(2026, 5, 4)),
            [
                new("Claimant name", "Complex Reports", "The intermediary named in the address block.")
            ]),
        new(
            "QCL",
            $"{CorpusRoot}/QCL 02.docx",
            "94f1c9c9af4881d20a18a6ba3819970273dc1c66ebe71b18f8d29ed6807131c7",
            new("Mr Masroor Amjad", "225882.TA", "SC67LBV", new(2026, 4, 29)),
            [new("Claimant name", "Complex Reports", "The intermediary named in the address block.")]),
        new(
            "QCL",
            $"{CorpusRoot}/QCL 03.docx",
            "a0cc054eb8060172428cad0cc8621cd019c45efa929fb453d42960782dbff474",
            new("Mr Syed Azhar Hussain", "225873.TA", "LY63XKP", new(2026, 4, 30)),
            [new("Claimant name", "Complex Reports", "The intermediary named in the address block.")]),
        new(
            "QCL",
            $"{CorpusRoot}/QCL 04.docx",
            "e37143b3f73ada187db9ff4e196778f40ddd4ca7f302508d5285cdcae7170a2e",
            new("Mr Bilal Hussain", "225871.TA", "FG70UJS", new(2026, 4, 30)),
            [new("Claimant name", "Complex Reports", "The intermediary named in the address block.")]),
        new(
            "QCL",
            $"{CorpusRoot}/QCL 05.docx",
            "4cee9b8ef41dccdbc2db90685ec1fef3fc00eba13dd28da8b09d44503259433a",
            new("Mr Chaudhary Ameer", "225870.TA", "MX67PXS", new(2026, 4, 29)),
            [
                new("Claimant name", "Complex Reports", "The intermediary named in the address block.")
            ]),
        new(
            "OAK",
            $"{CorpusRoot}/OAK 01.DOC",
            "2253a09ce674ef3e52548694f14d9b00e989789212acb210f4766ecd35979da7",
            new("Mr Sam Graham", "TJD/GRAHAM/S486562.001", "B24SRG", new(2026, 5, 5)),
            [
                new("Claimant name", "O'malley Recovery", "The separately labelled Source/Introducer."),
                new("Claim reference", "05/05/26", "The aligned header Date is not Our Ref.")
            ]),
        new(
            "OAK",
            $"{CorpusRoot}/OAK 02.DOC",
            "22395559092263e89dd7440e61e26521a0f693e87355ccdaf5f64bae77b06d4e",
            new("Ms Anna Pachla", "TJD/PACHLA/S486035.001", "EN18KEJ", new(2026, 4, 27)),
            [new("Claimant name", "Hfdrz Ltd Taxi", "The separately labelled Source/Introducer.")]),
        new(
            "OAK",
            $"{CorpusRoot}/OAK 03.DOC",
            "c48c8702830036066d21ddacc9f3d224a0bfe5db15d5d68ad45d76a42a46f19a",
            new("Mr Lewis Morgan", "JAA/MORGAN/S486439.001", "CV68OVM", new(2026, 5, 4)),
            [new("Claimant name", "Wilson Breakdown Recovery", "The separately labelled Source/Introducer.")]),
        new(
            "OAK",
            $"{CorpusRoot}/OAK 04.DOC",
            "191ac025ab19d0174375e8bf831ea6083f1ed2ef61be182e4055fe01cd5cfaa2",
            new("Mr Mohammad Butt", "GHE/BUTT/S486424.001", "SG12BLS", new(2026, 5, 3)),
            [new("Claimant name", "Undent It", "The separately labelled Source/Introducer.")]),
        new(
            "OAK",
            $"{CorpusRoot}/OAK 05.DOC",
            "70424671cf11e236e570db5bf0f806a23499d7d663f857f0a2c73c67e3c89b41",
            new("Mr James O'Donnell", "JPS/O'DONNELL/S486079.001", "MF17WYH", new(2026, 4, 17)),
            [
                new("Claimant name", "Spray Tek Accident Repair Centre Ltd", "The separately labelled Source/Introducer."),
                new(null, "cost of replacement if beyond repair", "Requested work is not an accepted report outcome.")
            ]),
        new(
            "BLACK", $"{CorpusRoot}/BLACK 01.pdf",
            "bf9f91b87f71dec6ecbea3f77d54c0522867c9a446599a1ebf5f03d859fa4385",
            new("Mr Abraham Huruy", "261436SA", "BF16FOT", new(2026, 4, 30)),
            [new("Inspection address", "Flat 1-2, 24 Potter Street, Newport Gwent, NP20 2DB", "Claimant address has its own role.")]),
        new(
            "BLACK", $"{CorpusRoot}/BLACK 02.pdf",
            "7deb35748a1bff7f8804f312b1cee297c0abfdc4323474ab9e3142cf909fb834",
            new("Mr Osman Ifow", "261435SA", "BX66SZV", new(2026, 5, 3)),
            [new("Inspection address", "Brewery Street, Aston, Birmingham, B6 4JB", "Claimant address has its own role.")]),
        new("AX", $"{CorpusRoot}/AX 01.pdf", "58e6bdf408d46c547efe6bf4c168fe878b028b8ff9c8692fa78ecbe37180df3f", new("Ms Stephanie Scouller", "1063856", "S90LLR", new(2026, 5, 5)), []),
        new("AX", $"{CorpusRoot}/AX 02.pdf", "74a6f73c862efc079208f816727ddff5a4e16f1114290e7c74743ccf37a2e992", new("Mr Muhammad A Qadri", "1061903", "SG75CEU", new(2026, 4, 21)), []),
        new("AX", $"{CorpusRoot}/AX 03.pdf", "c94df8b20c8e7bc90d2c910099ed62fcd3e1fd2cbf2dafec7db06eaab33cca5a", new("Mr Callum McGregor", "1063495", "DA67YKH", new(2026, 4, 30)), []),
        new("AX", $"{CorpusRoot}/AX 04.pdf", "2d8e3e0eced74dc915b028f6b8a4ef064efffc27f63c1be7741f8dae1dad4985", new("Mr slawomir Kluska", "1063506", "SH20ZFM", new(2026, 5, 2)), []),
        new("AX", $"{CorpusRoot}/AX 05.pdf", "0f6cde6ed6caf12f30305afd530333f0b7d580e8affe0ecd0491400cbc9ec777", new("Miss Stevie-Leigh Reynolds", "1063118", "PN64WBO", new(2026, 4, 29)), []),
        new(
            "BLACK", $"{CorpusRoot}/BLACK 03.pdf",
            "201fb07ae667c1300ca773f24c6dee1e66e8eb63364e30932ff626e660e98071",
            new("Mr Hassan Butt", "261434SA", "BR19SRX", new(2026, 4, 30)),
            [new("Inspection address", "Brewery Street, Aston, Birmingham, B6 4JB", "Claimant address has its own role.")]),
        new(
            "BLACK", $"{CorpusRoot}/BLACK 04.pdf",
            "89aaec4f52eb417ed7207319a8e7d2171b70d364f5f944b494b3e222de60afcd",
            new("Mr Jamal Khan", "261425SA", "CB11DCB", new(2026, 4, 22)),
            [new("Inspection address", "13 Oregon Avenue, London, E12 5JE", "Claimant address has its own role.")]),
        new(
            "BLACK", $"{CorpusRoot}/BLACK 05.pdf",
            "a0a1ae68d7f000d2d0fcf0e2db9e8185c53edc9a9a67b30c37466e95ec855419",
            new("Mr Afjol Hussain", "261422SA", "BX67RZU", new(2026, 4, 26)),
            [new("Inspection address", "Brewery Street, Aston, Birmingham, B6 4JB", "Claimant address has its own role.")]),
        new(
            "SBL", $"{CorpusRoot}/SBL 01.pdf",
            "fa2d7e6abe04830ac29bd5faa7b9452212a6bc91d636cfddf10510c821780fc8",
            new("Mr Craig Motorhome Escapes", "SBL-B0470099", "SK24KYF", new(2026, 4, 6)),
            [new("Claimant name", "C.A.R.S Collision Accident Recovery Service Ltd", "Introducer, not policyholder."), new("Inspection address", "Block 1 Whiteside Industrial Estate, Bathgate EH48 2RX", "Repairer address has its own role.")]),
        new(
            "SBL", $"{CorpusRoot}/SBL 02.pdf",
            "7cd71550bb2d0d782885928036c23818b6db877cac97db30d55e76ca47d62866",
            new("Mr EDSB Ltd EDSB Ltd", "SBL-B0558371", "DA75JCU", new(2026, 4, 26)),
            [new("Claimant name", "MAGNA ACCIDENT SERVICES LIMITED", "Introducer, not policyholder."), new("Inspection address", "Watling St Hinckley", "Repairer address has its own role.")]),
        new(
            "SBL", $"{CorpusRoot}/SBL 03.pdf",
            "d5106d2067f7576c6873527db59f8868ed8617f2f1334faf22f5a65caf36adee",
            new("Ms Jacklyn Gurney", "SBL-B0427818", "L777GUR", new(2026, 2, 12)),
            [new("Claimant name", "C.A.R.S Collision Accident Recovery Service Ltd", "Introducer, not policyholder."), new("Inspection address", "36 Speirs Wharf, Glasgow G4 9TG", "Repairer address has its own role.")]),
        new(
            "SBL", $"{CorpusRoot}/SBL 04.pdf",
            "3fd4d9cd2f7895579f51afcaf055f43e465038125543f198046109fd313dd99b",
            new("Miss Arabella Christie", "SBL-B0423796", "AJ17FNL", new(2026, 4, 25)),
            [new("Claimant name", "Fleet Mitigation Solutions", "Introducer, not policyholder."), new("Inspection address", "Unit C2, Rhymes Lane, Fairford, GL7 4BU", "Repairer address has its own role.")]),
        new(
            "SBL", $"{CorpusRoot}/SBL 05.pdf",
            "436db268cf7cb824ef089e08399879b4f7f78a65bf3c2b0f515d043c44bb3e00",
            new("Mr Yoni Sherer", "SBL-B0484837", "VX71YDO", new(2026, 4, 13)),
            [new("Claimant name", "Parkhouse Assist", "Introducer, not policyholder."), new("Inspection address", "Unit 1, Leo Industrial Estate, Mosley Rd, Trafford Park, Stretford, Manchester M17 1JS", "Repairer address has its own role.")])
        ,new("RJS", $"{CorpusRoot}/RJS 01.DOC", "2df5be4f88b9830b456169601b01baf73cd8a3a514304507db4d87f09989f467", new("Mr Maheswaran Ratnam", "119986AA.001/LDB/LDB", "BU16AYT", new(2026, 4, 28)), [new("Inspection address", "35 Leicester Road Luton Bedfordshire LU4 8SF", "Claimant contact address has its own role.")])
        ,new("RJS", $"{CorpusRoot}/RJS 02.DOC", "20a755f5fa2d5b8229665e3bee136b0148bf1aa218eda5c976403cd669cb3e8d", new("Mr Haroon Ahmed Mahroof", "101805.002/LDB/BN", "YH15CVF", new(2026, 4, 30)), [new("Inspection address", "27 Dale Road Luton LU1 1LJ", "Claimant contact address has its own role.")])
        ,new("RJS", $"{CorpusRoot}/RJS 03.DOC", "a8718e95523dd99230583153d03236984d95a5b12cd63f02b1cc78320ccd215d", new("Mr Mohamad Rizaf Mohamad Ilyas", "126170.001/LG/LG", "SF16EFM", new(2026, 4, 29)), [new("Inspection address", "14 St. Edmunds Close Crawley RH11 7SR", "Claimant contact address has its own role.")])
        ,new("RJS", $"{CorpusRoot}/RJS 04.DOC", "bd1b55ea9ea8861665e252697a78fd04113f5032efc5c2127e372ebf51c4d118", new("Mr Abdul Malik", "126068.001/LG/LDB", "EA21YFN", new(2026, 4, 21)), [new("Inspection address", "113 Dallow Road Luton LU1 1NP", "Claimant contact address has its own role.")])
        ,new("RJS", $"{CorpusRoot}/RJS 05.DOC", "4e789343422d0d79c4fa1b021b06ba2acdf318e72018e2732384bef31a220b26", new("Mrs Amna Ali", "125950.001/BN/BN", "YG67SZR", new(2026, 4, 21)), [new("Inspection address", "250 Selbourne Road LU4 8LU", "Claimant contact address has its own role.")])
        ,new("DFD", $"{CorpusRoot}/DFD 01.pdf", "a8eebc6d0c4088cd8d7a1ccff8dc690a5f8a13c96457d1bc04b1aed7b4930782", new("Samantha Wilson", "RJP/81517", "LS69OYW", new(2026, 4, 28)), [])
        ,new("DFD", $"{CorpusRoot}/DFD 02.pdf", "10f47df9a02a19c111e0ad07d9f739e904b4665fbe8a452640f4f7a1814fb72d", new("Henry Jones", "RJP/81516", "YS19OUA", new(2026, 4, 29)), [])
        ,new("DFD", $"{CorpusRoot}/DFD 03.pdf", "bc276820f055a184e8ca0f977b59e5bcdeb703ed15ebff24772f24511d0760d1", new("Farid Erfani", "RJP/81513", "DA17PGO", new(2026, 4, 24)), [])
        ,new("DFD", $"{CorpusRoot}/DFD 04.pdf", "6b27e492c18fbb4fde08ec059acbc3a79a18e2db4fa5036dfbae32224d96744b", new("Ali Abdul", "RJP/81509", "KJ17HHR", new(2026, 4, 14)), [])
        ,new("DFD", $"{CorpusRoot}/DFD 05.pdf", "ee4fab522c6f4bb5b3fbc693f405ac6282aa166d9af5bf9868f0f9a0d728019d", new("Alan Joseph", "RJP/81508", "GV12RHF", new(2026, 4, 1)), [])
        ,new("KBS", $"{CorpusRoot}/KBS 01.docx", "bcc96a21cb4418349f0a720c1b64545560b058d8ea7d19162bd2e8d1b2397730", new("Mr Muzamal Hussain", "-.303671", "VX17GBU", new(2026, 5, 2)), [])
        ,new("KBS", $"{CorpusRoot}/KBS 02.pdf", "882c6ed6d2c78599b1d5bab4013a25288f1d9cc64b9c3ab0b58b4e68df5e7db8", new("Mr Obaider Khan", "AA.506044", "KA58MMM", new(2026, 5, 3)), [])
        ,new("KBS", $"{CorpusRoot}/KBS 03.pdf", "ab970f4d2b22e4665ba0240f26129f3247e7a091822e734c0a129b7c5b99f22f", new("Mr Saeed Ahmed", "SK.506039", "DX18FCG", new(2026, 3, 27)), [])
        ,new("KBS", $"{CorpusRoot}/KBS 04.pdf", "cbc01789c2808a572006880a02bc97962c3a57252e23b94061bc5a35d0c87b0e", new("Mr Khayam Ahmed", "AA.303669", "GL18EVC", new(2026, 5, 1)), [])
        ,new("KBS", $"{CorpusRoot}/KBS 05.pdf", "7bdd91f82cb2877de5e231bdacf2335f65b8d2e3308c96f479c39eb1a8d4c3fe", new("Mr Aasam Fareed", "AA.506036", "LO21GNN", new(2026, 4, 30)), [])
        ,new("MP", $"{CorpusRoot}/MP PDF 01.pdf", "79097baeec1eac46bb9a34afe67945d398df93a621857179c793f2cff5d5d3f4", new("Mr Ali Ahmed Qurban", "RA6458832", "FG21DGV", new(2026, 4, 15)), [])
        ,new("MP", $"{CorpusRoot}/MP PDF 02.pdf", "bf8092e4bd7e47407590a20784173bc185b5d68b265451a7b71d4a6214eafe82", new("Mr Ali Mohamed Sharif", "RA6458834", "LB18GZE", new(2026, 4, 18)), [])
        ,new("MP", $"{CorpusRoot}/MP PDF 03.pdf", "b33f7e55b179a8a12b2f1a59d2360f12f8b1e49fd65b673e8b7544ce913967f5", new("Mr Nukadin Ali Adan", "RA6458839", "GV70OVZ", new(2026, 4, 20)), [])
        ,new("MP", $"{CorpusRoot}/MP PDF 04.pdf", "6f799851135947ec05c90d464eb6266bad570f0fe1a7e13ae9992b1b6071e917", new("Mr David Busuioc", "RA6458838", null, new(2026, 4, 20)), [])
        ,new("MP", $"{CorpusRoot}/MP Weird 01.pdf", "277b0531273e350ebd60f5820024e9a40e45b71d7d5e0157d11c84c1ac9a0541", new("Mr Mohamed Patel", "RA6458842", "OW75EHD", new(2026, 4, 23)), [])
        ,new("MP", $"{CorpusRoot}/MP Weird 02.pdf", "89413ad58022e75f3592c377d0c0f572d8ba8325722090775334178ca94be098", new("Mr Ali Nuuh", "RA6458827", "JAV8R", new(2026, 4, 7)), [])
        ,new("MP", $"{CorpusRoot}/MP Word 01.doc", "fcd72fbe7d3058f27c1552c2e91d910b055a15834e22177e27c1c67e1fda83d3", new("Miss Shakila Hussain", "RA6458825", "GF14RUC", new(2026, 4, 7)), [])
        ,new("MP", $"{CorpusRoot}/MP Word 02.doc", "cd2b104f88a4674ba99251e1940268c709ff1c78a90eba4a7dfdb4ff5e66e0f3", new("Mr Dubow Ali", "RA6458845", "EN70EAE", new(2026, 4, 29)), [])
        ,new("MP", $"{CorpusRoot}/MP Word 03.doc", "18fa98723d35429de6ff75e955beaee59cdd63c87b3169092566178b2f43b654", new("MONTREAL PRESTIGE LTD", "RA6458812", "MA22CHZ", new(2026, 3, 22)), [])
        ,new("MP", $"{CorpusRoot}/MP Word 04.doc", "b494d5e063beb991b4ab4239f11465dc189a3d8ec29afcebb7976490b357ad56", new("Miss Waseema Kola", "RA6458668", "WA55KYK", new(2025, 9, 22)), [])
        ,new("MP", $"{CorpusRoot}/MP Word 05.doc", "c0aa299d0affab6ef2696ac11b7e5edb83d504d4ffcb5893874161c9159d53b5", new("Mr Sukhchain Singh", "RA6458806", "SF15GXT", new(2026, 3, 6)), [])
        ,new("YML", $"{CorpusRoot}/HDUK 01.pdf", "37f70f707fa710d81c09abb3ccda02c61292a37fa3665d4dccc4ce20c6c8cfc6", new("Ahmad Doshi", "HD4009", "OV20ZYT", new(2026, 5, 4)), [])
        ,new("YML", $"{CorpusRoot}/HDUK 02.pdf", "1567e1393f0a1d7c3cd609664b58fa4697cc30cfe57a8feb60ae741240f06e69", new("Stacey Lewis", "HD4010", "RV61VBC", new(2026, 5, 3)), [])
        ,new("YML", $"{CorpusRoot}/HDUK 03.pdf", "f1540a0c96e4d32d703b4faab7ed1ed2621e755d7395bd426da3288693688db2", new("Lee Hornby", "HD4008", "ML16NGJ", new(2026, 4, 14)), [])
        ,new("YML", $"{CorpusRoot}/HDUK 04.pdf", "8dc9d4b59b85feb64eed9fc7a3dbc020170f002c82363372af5768411aa888b9", new("Arshad Bibi", "HD3982", "CX15LKK", new(2026, 3, 20)), [])
        ,new("YML", $"{CorpusRoot}/HDUK 05.pdf", "6708f0e9f46186a4ef7a5972271b05ac7ed8873d628b42940a5ef323bdf6d906", new("Mohammed Haroon", "HD3992", "FG69DHZ", new(2026, 4, 27)), [])
        ,new("ALS", $"{CorpusRoot}/ALS 01.DOC", "573a1db2e96f1c3d924fd04fceff5d24378d34a070f884b030a5f95a44de3f35", new("Mrs Arleen Weatherall", "158981", "KW18ZWE", new(2026, 4, 19)), [new("Claimant name","Mrs Catherine Carruthers","Vehicle owner column.")])
        ,new("ALS", $"{CorpusRoot}/ALS 02.DOC", "1d27d037ad10f3ff84abe9b82b1389100a73f713d2ac4feade8db6ff20439578", new("Mr Jonathan Binley", "159035", "E8JNO", new(2026, 4, 3)), [])
        ,new("ALS", $"{CorpusRoot}/ALS 03.DOC", "a70a4e486150780f7ea05c3776aeea696091c3b80cc369659786b8c38be94911", new("Mrs Lisa Bell", "159133", "EF15AOS", new(2026, 4, 20)), [new("Claimant name","Peter Bell","Vehicle owner column.")])
        ,new("ALS", $"{CorpusRoot}/ALS 04.DOC", "ed85af2000f47314f4b0d3a6620b62e8a316b0de8dab98e9d50ce607bbf4c7be", new("Mr Lee Kennedy", "158920", "KE54DYS", new(2026, 4, 19)), [])
        ,new("ALS", $"{CorpusRoot}/ALS 05.DOC", "f53eaceac1c0b31b8052af04ecda4272be0e0030aac996d25ead38b471c0586b", new("Mr David Bennett", "158804", "MM72GNY", new(2026, 4, 8)), [new("Claimant name","Miss Donna Cameron","Vehicle owner column.")])
        ,new("BC", $"{CorpusRoot}/BC 01.DOC", "a917a59c8ac78c4f5887f14544497899612b8503f443b7841601e66567f65544", new("Mr Sabih Tariq", "RTA135646.001/NE/Usayd Ibrahim", "FM18UUS", new(2026, 4, 29)), [])
        ,new("BC", $"{CorpusRoot}/BC 02.DOC", "44b4f5665b21723befa2e13712a553d236e23d862ed2061f964212477eb33adf", new("Mr Arslan Tariq", "RTA135650.001/NE/Usayd Ibrahim", "BR19AYT", new(2026, 4, 20)), [])
        ,new("BC", $"{CorpusRoot}/BC 03.DOC", "b031745bb46d740cad472cc4be29705a338e819ebf3c7981033fad447cbd3809", new("Mr Humayun Tufail", "RTA135633.001/NE/Usayd Ibrahim", "NL22HNZ", new(2026, 4, 30)), [])
        ,new("BC", $"{CorpusRoot}/BC 04.DOC", "4240c22b2de79ba94dbbe87aeab675e329b9c8507af864bd2250ce35b664a87c", new("Mr Muhammad Aon", "RTA135598.001/NE/Usayd Ibrahim", "DE61CYJ", new(2026, 4, 24)), [])
        ,new("BC", $"{CorpusRoot}/BC 05.DOC", "1363d914b187c57d6a75f26da31c183c61ce30862c160b9120926153aae1efe5", new("Mr Muhammad Shahid Ramzan", "RTA135610.001/NE/Usayd Ibrahim", "LH12BKD", new(2026, 4, 28)), [])
        // KERR prints its file reference only in the subject; the claimant's
        // address and the third party's insurer sit in the same labelled block.
        ,new("KERR", $"{CorpusRoot}/KERR 01.msg", "73c0d6cdaac90c7392c24ed7ec1f38fd30e45ec664b4fcccadfaff0bbebe550f", new("Samual Stephen", "AD/VRL/1/5241", "YD72KZX", new(2026, 2, 28)), [new(null, "Covea", "TPI: the third party's insurer."), new("Claimant name", "Scot Morton", "The sender of the instruction message.")])
        ,new("KERR", $"{CorpusRoot}/KERR 02.msg", "ee086c4a796f271f1b1d773784fa86d3f09736cc90f99e41056d007768d2cf41", new("Patrick Conaghan", "AD/SR/VRL/1/5254", "YF12JBO", new(2026, 3, 21)), [new(null, "Ageas", "TPI: the third party's insurer."), new("Claimant name", "Stephen Robertson", "The sender of the instruction message.")])
        ,new("KERR", $"{CorpusRoot}/KERR 03.msg", "60807a55b75d7511e98bb721f286a113f7662926444e5002c325b2e6bba2a2c2", new("Steven Maguire", "SR/VRL/1/5257", "SE66LJK", new(2026, 3, 21)), [new(null, "Acorn/Haven", "TPI: the third party's insurer.")])
        ,new("KERR", $"{CorpusRoot}/KERR 04.msg", "754e165a6d9c0075aef20c06c3394e993aec615e1d1e95720e8fc7a8afef8db4", new("Mrs Roseann Dean", "SR/VRL/1/5274", "KM60OCB", new(2026, 4, 9)), [new("Claimant name", "Stephen Robertson", "The sender of the instruction message.")])
        ,new("KERR", $"{CorpusRoot}/KERR 05.msg", "78813ea0d2fa5bb10e73d2cc4c623ccdd0ca0e24738de5e97256890320306dc7", new("Muhammad Junaid", "CH/LEG/3/3818", "WD74HLC", new(2026, 2, 10)), [new(null, "Hastings Direct", "TPI: the third party's insurer."), new("Claimant name", "Caitlin Hart", "The sender of the instruction message.")])
        // SWAN dates the letter above its title and prints the accident date
        // after an "RTA -" prefix in the labelled block.
        ,new("SWAN", $"{CorpusRoot}/SWAN 01.docx", "d8eab26c5a7c522c17901c2d81be4729f74b628159df0c7c48f8bb9c4cc74d89", new("Mr Muhammed Tahmid Nadim Ahmed", "01239- Muhammed.Ahmed", "PN19VUA", new(2026, 4, 10)), [new("Incident date", "24/04/2026", "Date: the letter's own date.")])
        ,new("SWAN", $"{CorpusRoot}/SWAN 02.docx", "c9ef76a0a46d95bc8a31257444534a16c1d850d898c45134faca64131cf793e9", new("Mr Shahid Yaseen", "01214- Shahid.Yaseen", "BH17PKC", new(2026, 3, 26)), [new("Incident date", "02/04/2026", "Date: the letter's own date.")])
        ,new("SWAN", $"{CorpusRoot}/SWAN 03.docx", "81ebf171fe46979ef9fa3effbe61e16789b4b6f5e8f7044bdc445d87c4206111", new("Miss Anna Jammeh", "01200- Anna.Jammeh", "KY70RLZ", new(2026, 3, 18)), [new("Incident date", "01/04/2026", "Date: the letter's own date.")])
        ,new("SWAN", $"{CorpusRoot}/SWAN 04.docx", "4929e82195367e24c89fa5491c2f91688c7b2c74d49fde67f3555688a2dc4e48", new("Mr Souhail Elhamdanhy", "01186- Souhail.Elhamdanhy", "LX20HUH", new(2026, 3, 10)), [new("Incident date", "13/03/2026", "Date: the letter's own date.")])
        ,new("SWAN", $"{CorpusRoot}/SWAN 05.docx", "8723a19be7759b81dec2ddc905c74ff42464f4a740ca925a2a5ab770396cc7d2", new("Mr Washim Saddik Mirza", "01169- Washim.Mirza", "GX64VEM", new(2026, 2, 27)), [new("Incident date", "06/03/2026", "Date: the letter's own date.")])
        // TEN prints the labelled block at the head of the message body, with
        // the inspection contact and the signer below it.
        ,new("TEN", $"{CorpusRoot}/TEN 01.msg", "aaf2aad0843e9af2dea3071c51d0dba3751001d38b9f9626de422c4c07b04f96", new("Mr Farkh Jaweed", "AM.8373.VD", "LL61FZF", new(2025, 11, 23)), [new("Claimant name", "Samia Arif", "The sender of the instruction message.")])
        ,new("TEN", $"{CorpusRoot}/TEN 02.msg", "6bb564894574ce70f207f2b935ed17ce19c5687cd19c24196e33151530cae080", new("Miss Kayleigh Booth", "JM.8385.PI", "PN18VKC", new(2026, 4, 17)), [new("Claimant name", "Samia Arif", "The sender of the instruction message.")])
        ,new("TEN", $"{CorpusRoot}/TEN 03.msg", "7367847b975ce2df915976c6468f0fe97f1decf00470d014065d6cf2c1e18ec4", new("Mr Mohammad Ilyas", "NV.8391.VD", "MO51NUK", new(2026, 4, 27)), [new("Claimant name", "Samia Arif", "The sender of the instruction message."), new("Claimant name", "Mr Arif", "The inspection contact.")])
        ,new("TEN", $"{CorpusRoot}/TEN 04.msg", "1379514b350f47312fc3ea405033f4abe87f6babffea4e19c46f23c1e25e4b44", new("Mr Shamshad Ahmed", "NV.8400.VD", "BL15LBO", new(2026, 4, 29)), [new("Claimant name", "Samia Arif", "The sender of the instruction message."), new("Claimant name", "Mr Arif", "The inspection contact.")])
        ,new("TEN", $"{CorpusRoot}/TEN 05.msg", "1cf3dd85a35c30250eece4a684b204f3a8285bee1e2a3fa6b39feda4620ad3dc", new("Mrs Grace Maliti", "NV.8405.VD", "MW12RXF", new(2026, 4, 30)), [new("Claimant name", "Nizam Vaid", "The sender of the instruction message."), new("Claimant name", "Mr Arif", "The inspection contact.")])
        // AMS dates the letter in words above the salutation and prints the
        // labelled block below it; the fee earner signs above the firm's name.
        ,new("AMS", $"{CorpusRoot}/AMS 01.DOC", "30ba3639d8b2804010f077e125f287c0ffe9e763aee1224b44f5596a2cd447f6", new("Mr Bilal Ali", "100085.002/RSY/SQ", "AV59DXR", new(2026, 4, 29)), [new("Incident date", "29th April 2026", "Date: the letter's own date."), new("Claimant name", "Raja Yousaf", "The fee earner who signs the letter.")])
        ,new("AMS", $"{CorpusRoot}/AMS 02.DOC", "d17d499ae88bc9185b3a8b6a29966ff090568860f41be08d27e1d445af0ee1e1", new("Mr Intikhab Alam", "100627.001/AU/SWA", "ME17DWM", new(2026, 4, 24)), [new("Incident date", "27th April 2026", "Date: the letter's own date."), new("Claimant name", "Adam Urquhart", "The fee earner who signs the letter.")])
        ,new("AMS", $"{CorpusRoot}/AMS 03.DOC", "2f8f667454834c8e296c77e21af27f5eb5ed0978ddd398771dd95090f0434d62", new("Mr Ahmed Mansour A Daleel", "100623.001/AU/SWA", "MX16SYJ", new(2026, 4, 23)), [new("Incident date", "27th April 2026", "Date: the letter's own date."), new("Claimant name", "Adam Urquhart", "The fee earner who signs the letter.")])
        ,new("AMS", $"{CorpusRoot}/AMS 04.DOC", "6876f5bf0884c0ae7dc036acf11336091309568aae2ef75166a152a098472d10", new("Mr Ahmed Younis Bashir", "100621.001/RSY/SWA", "MX67RFN", new(2026, 4, 18)), [new("Incident date", "24th April 2026", "Date: the letter's own date."), new("Claimant name", "Raja Yousaf", "The fee earner who signs the letter.")])
        ,new("AMS", $"{CorpusRoot}/AMS 05.DOC", "2766088b7daffbf1e179222df7bbe85634c0eff014a3785b190eac8245b40102", new("Mr Tekleab Angosom Araya", "100615.001/RSY/SWA", "BT69BRF", new(2026, 4, 21)), [new("Incident date", "23rd April 2026", "Date: the letter's own date."), new("Claimant name", "Raja Yousaf", "The fee earner who signs the letter.")])
        // ALISON dates the letter in words above the salutation, prints the
        // claimant's address after the name on the Our Client line and a number
        // in the footer. PDF 02 and WORD 01 print no Our Ref; WORD 02 and
        // WORD 05 leave Vehicle Reg blank.
        ,new("ALISON", $"{CorpusRoot}/ALISON PDF 01.pdf", "d70b613c47138d65af56aeb3313ba86d416742e29d12f5275b9474175fcdf263", new("Nisa Dakhrun", "HA:MA:BFD/25/42518.001", "SJ12MRY", new(2025, 10, 8)), [new("Incident date", "17 October 2025", "The letter's own date."), new("Claimant name", "Worthington Street", "The claimant's address on the Our Client line."), new("Claim reference", "183434", "The number in the letter's footer.")])
        ,new("ALISON", $"{CorpusRoot}/ALISON PDF 02.pdf", "4245ad8fb9d0216bbc3a6e91ac7b79a4729ab5496963fca2e06ba9b597781b72", new("Mohammed Tausif", null, "BD65XRZ", new(2025, 10, 6)), [new("Incident date", "10 October 2025", "The letter's own date."), new("Claimant name", "Lady Royd Gate", "The claimant's address on the Our Client line."), new("Claim reference", "183146", "The number in the letter's footer.")])
        ,new("ALISON", $"{CorpusRoot}/ALISON PDF 03.pdf", "7bb3cace40cd619269c36ac7f2f1777d96a8b32b50fd1b8e6d45167fc0d91201", new("Everett Omar Henry", "HA:HH:BFD/25/42505.001", "LK75FHY", new(2025, 9, 10)), [new("Incident date", "18 September 2025", "The letter's own date."), new("Claimant name", "Bexley Gardens", "The claimant's address on the Our Client line."), new("Claim reference", "182269", "The number in the letter's footer.")])
        ,new("ALISON", $"{CorpusRoot}/ALISON PDF 04.pdf", "c9c48af52fbb4fdd8b5d1583d46113ab40e54e3d79372609b4037bd296bb462e", new("Patrick Doherty", "KM:HH:BFD/25/42502.001", "AF15UHS", new(2025, 9, 2)), [new("Incident date", "12 September 2025", "The letter's own date."), new("Claimant name", "Fryston Road", "The claimant's address on the Our Client line."), new("Claim reference", "182009", "The number in the letter's footer.")])
        ,new("ALISON", $"{CorpusRoot}/ALISON PDF 05.pdf", "e6c1d1888d9b00b708cac9ed61f375dfb4a2809daea6495b2ef7d49c914f710b", new("Mohammed Uzair Azhar", "HA:HH:BFD/25/42498.001", "KE17ZSO", new(2025, 9, 6)), [new("Incident date", "10 September 2025", "The letter's own date."), new("Claimant name", "Card House", "The claimant's address on the Our Client line."), new("Claim reference", "181904", "The number in the letter's footer.")])
        ,new("ALISON", $"{CorpusRoot}/ALISON WORD 01.docx", "0bb5640eadfe71c8fa7bca3cf03fdb123ae1d05dd2c6bac61e2054bdba389367", new("Uzair Khan", null, "YH14AMK", new(2025, 9, 12)), [new("Incident date", "18 September 2025", "The letter's own date."), new("Claimant name", "Blenheim Rd", "The claimant's address on the Our Client line."), new("Claim reference", "181571", "The number in the letter's footer.")])
        ,new("ALISON", $"{CorpusRoot}/ALISON WORD 02.docx", "b3b79b5001145457e06af78998174fa2be4608b474d6c8ede9117c52fd0702b6", new("Hamza Aziz", "MS:MA:BFD/24/42269.001", null, new(2025, 9, 3)), [new("Incident date", "4 September 2025", "The letter's own date."), new("Claimant name", "Whetley Hill", "The claimant's address on the Our Client line."), new("Claim reference", "181571", "The number in the letter's footer.")])
        ,new("ALISON", $"{CorpusRoot}/ALISON WORD 03.docx", "ceb3b496e36c9d4ca749982fc008df4a49f500b15b5c7c4f8636deb200e64bf8", new("Uzmaa Patel", "MS:MA:BFD/25/42474.001", "P8UHX", new(2025, 8, 8)), [new("Incident date", "12 August 2025", "The letter's own date."), new("Claimant name", "Whytecroft", "The claimant's address on the Our Client line."), new("Claim reference", "180223", "The number in the letter's footer.")])
        ,new("ALISON", $"{CorpusRoot}/ALISON WORD 04.docx", "1ca54f46c1d2c46f09d47343dc86f28b9fdbbd048b21812e450002e973183c2c", new("Asifah Nasur", "HA:HH:BFD/25/42486.001", "NJ10OXC", new(2025, 7, 28)), [new("Incident date", "1 August 2025", "The letter's own date."), new("Claimant name", "Lees Hall Road", "The claimant's address on the Our Client line."), new("Claim reference", "179685", "The number in the letter's footer.")])
        ,new("ALISON", $"{CorpusRoot}/ALISON WORD 05.docx", "05415183569f8b71fcd899e5385b6be6e24fb5f5ad90d43daee107b684d3f7fd", new("Raja Khan", "MS:HH:BFD/25/42426.001", null, new(2025, 6, 20)), [new("Incident date", "26 June 2025", "The letter's own date."), new("Claimant name", "Calder Road", "The claimant's address on the Our Client line."), new("Claim reference", "175105", "The number in the letter's footer.")])
        // KMR dates the letter above Our Reference, names the registration in
        // its prose, and on four letters follows the client's name with a dash
        // and the registration. The director and company number are in the
        // footer.
        ,new("KMR", $"{CorpusRoot}/KMR 01.pdf", "d7dd8d77204b224f7f5a212b5dc64ad868bd040da71de87d93a0d8947480011a", new("Aqeel Arshad", "01071-Arshad", "MJ25TPU", new(2026, 4, 17)), [new("Incident date", "27 April, 2026", "The letter's own date."), new("Claimant name", "Rehman", "The firm's director in the footer."), new("Claim reference", "13275578", "The firm's company number in the footer.")])
        ,new("KMR", $"{CorpusRoot}/KMR 02.pdf", "57d9ce853f2559f641a2da5ababe19288f00b68b47931556369a4d94dd3e7f9f", new("Streetrax Ltd", "01068-Streetrax Ltd – PN22 THG", "PN22THG", new(2026, 4, 24)), [new("Incident date", "27 April, 2026", "The letter's own date."), new("Claimant name", "PN22 THG", "The registration after the client's name."), new("Claimant name", "Rehman", "The firm's director in the footer."), new("Claim reference", "13275578", "The firm's company number in the footer.")])
        ,new("KMR", $"{CorpusRoot}/KMR 03.pdf", "75eae4d900a747e6cac9cccfaa976b1cf010f79d15eb2bc4b82aab6ae622eac1", new("Streetrax Ltd", "01066-Streetrax Ltd – EX23 LKD", "EX23LKD", new(2026, 4, 21)), [new("Incident date", "23 April, 2026", "The letter's own date."), new("Claimant name", "EX23 LKD", "The registration after the client's name."), new("Claimant name", "Rehman", "The firm's director in the footer."), new("Claim reference", "13275578", "The firm's company number in the footer.")])
        ,new("KMR", $"{CorpusRoot}/KMR 04.pdf", "900ca6d59ba3902aee61527aa84953d0c52842da487cd71a08057703fb5954cb", new("Streetrax Ltd", "00987-Streetrax Ltd – ET23 XJM", "ET23XJM", new(2025, 10, 17)), [new("Incident date", "9 March, 2026", "The letter's own date."), new("Claimant name", "ET23 XJM", "The registration after the client's name."), new("Claimant name", "Rehman", "The firm's director in the footer."), new("Claim reference", "13275578", "The firm's company number in the footer.")])
        ,new("KMR", $"{CorpusRoot}/KMR 05.pdf", "c62f1592bd495c43495074d5307ee0502efc949bdf68c9da0ed94e421de7a3d3", new("Streetrax Ltd", "01058-Streetrax Ltd – MT69 UBW", "MT69UBW", new(2026, 3, 31)), [new("Incident date", "9 April, 2026", "The letter's own date."), new("Claimant name", "MT69 UBW", "The registration after the client's name."), new("Claimant name", "Rehman", "The firm's director in the footer."), new("Claim reference", "13275578", "The firm's company number in the footer.")])
    ];

    private static readonly FwExpectation[] FwExpectations =
    [
        new(
            $"{CorpusRoot}/FW 01.msg",
            "448cb639dffea48acb76c3cc68d3457028e7c600c06caa4e166d236266503512",
            "Mr Dan-gabriel Ilie", "29679-01", "BA69UMG", "Toyota PRIUS",
            new(2026, 5, 5), "Ashby Rd B5493 Near Kings Ln",
            "Somstar Recovery & Storage Land Of Rea Street & Moseley Street Birmingham B5 6JX 07462530375",
            "Our Client Was Travelling Along The Main Road Behind The Third Party 2 Vehicle. FH61EDO Who Slowed Due To A Broken Down Vehicle On The Left Hand Side And Oncoming Vehicles. Our Client Slowed , The Third Party Came From Behind, Hit Our Client In The Rear Which Shunted Our Client Into The Third Party 2 Vehicle. The Vehicle Front Reg: FH61EDO"),
        new(
            $"{CorpusRoot}/FW 02.msg",
            "db2572722d94ead8f15337368eec36ea6cfaa72f1a62f1d07bb6fbfc7f8e4d50",
            "Catalin Anghelache", "29626-01", "KS21JUW", "Mercedes-Benz E 220 AMG LNE NGT ED PRM + D A",
            new(2026, 4, 15), "A3", null,
            "On April 15, 2026, I Was Traveling From Guildford To Gatwick. On The A3 - Junction 10 / Cobham - Wisley M25. There Are Two Lanes Allocated To Gatwick At Junction 10. At The Time Of The Incident, I Was In The Right-hand Lane In The Direction Of Travel. I Also Note That There Are Three Traffic Lights In The Same Direction. After The Second Traffic Light Changed Color To Green, I Continued Moving Forward At A Speed Of Approximately 5 Miles / H Because I Noticed That The Last Traffic Light Was Red. At That Moment, I Noticed That A Mini Van Appeared On My Left And Suddenly Entered In Front Of Me. My Only Reaction Was To Move My Car To The Right And Apply The Brakes. I Must Say That The Other Driver Not Only Had A Much Higher Speed But Also Did Not Signal His Intention To Change Direction. If I Hadn't Had The Presence Of Mind To Pull The Steering Wheel To The Right And Apply The Brake, I Think The Damage Would Have Been Greater."),
        new(
            $"{CorpusRoot}/FW 03.msg",
            "34e712ed176dc36135ed4e55badea0ff3c9897a8ea6d25fbad976e590223e45f",
            "Mr Mohammed Zafran", "29667-01", "RX66FLG", "Toyota PRIUS",
            new(2026, 4, 30), "Soho Avenue, Brimingham", null,
            "Our Client Stopped behind a Vehicle in traffic when tp reversed and hit Our Clients Vehicle on the Front Driverside he reversed as he went over the lane for opposite traffic"),
        new(
            $"{CorpusRoot}/FW 04.msg",
            "071dd9a8f16c16b368d52742848fae65fb1d79912e176a4abc49163a76b724d1",
            "Mr Mebrahtom Debesay", "29680-01", "KP22LRL", "Toyota COROLLA DESIGN HEV CVT",
            new(2026, 5, 5), "Water Orton Lane",
            "Somstar Recovery & Storage Land Of Rea Street & Moseley Street Birmingham B5 6JX 07462530375",
            "Our Client Was Driving In Their Lane When They Saw Another Vehicle Attempting To Overtake A Stationary Bus And And Move Into Their Path. Our Client Slowed Down And Came To A Stop To Avoid A Collision. However, Tp Continued Driving In Our Client's Lane And Hit Our Client's Vehicle Head On. Dashcam Footage Available."),
        new(
            $"{CorpusRoot}/FW 05.msg",
            "cd6df4397aec439baa5223bb549a4e0579ab9e6c09fc935e5159f3ac10a5bfa3",
            "Mr Yunus Mohammed Abdul Amin", "29674-01", "RE05XEX", "Honda CIVIC TYPE R",
            new(2026, 5, 4), "Lancefield St",
            "Somstar Recovery & Storage Land Of Rea Street & Moseley Street Birmingham B5 6JX 07462530375",
            "Our Clients Vehicle Was Parked On Lancefield St When Tp Drove By And Hit His Rear Passenger Side On Our Clients Front Side Causing Damage To The Vehicle And Client Seen The Whole Thing As He Was Not Far From The Vehicle")
    ];

    private static readonly QclExpectation[] QclExpectations =
    [
        new(
            $"{CorpusRoot}/QCL 01.docx",
            "cb6b0f120d2e8d06a2e79e0b97f6326ab12395a1c9cfc60cc3f8ad6e1744bac7",
            "Mr Hamza Ahmad", "225880.TA", "AY19LTW", "BMW X3",
            new(2026, 5, 4),
            "54 Street Austell Drive Heald Green Cheadle SK8 3EG"),
        new(
            $"{CorpusRoot}/QCL 02.docx",
            "94f1c9c9af4881d20a18a6ba3819970273dc1c66ebe71b18f8d29ed6807131c7",
            "Mr Masroor Amjad", "225882.TA", "SC67LBV", "Hyundai Ioniq",
            new(2026, 4, 29),
            "8 Dunley Close Manchester M12 4TE"),
        new(
            $"{CorpusRoot}/QCL 03.docx",
            "a0cc054eb8060172428cad0cc8621cd019c45efa929fb453d42960782dbff474",
            "Mr Syed Azhar Hussain", "225873.TA", "LY63XKP", "Toyota Prius Hybrid",
            new(2026, 4, 30),
            "Flat 5 Dale House 204 London Road Hazel Grove Stockport SK7 4DF"),
        new(
            $"{CorpusRoot}/QCL 04.docx",
            "e37143b3f73ada187db9ff4e196778f40ddd4ca7f302508d5285cdcae7170a2e",
            "Mr Bilal Hussain", "225871.TA", "FG70UJS", "Toyota Corolla Icon",
            new(2026, 4, 30),
            "333 Brinnington Road Stockport SK5 8AF"),
        new(
            $"{CorpusRoot}/QCL 05.docx",
            "4cee9b8ef41dccdbc2db90685ec1fef3fc00eba13dd28da8b09d44503259433a",
            "Mr Chaudhary Ameer", "225870.TA", "MX67PXS", "Toyota Prius",
            new(2026, 4, 29),
            "34 Avon Way Colchester CO4 3TP")
    ];

    private static readonly OakExpectation[] OakExpectations =
    [
        new($"{CorpusRoot}/OAK 01.DOC", "2253a09ce674ef3e52548694f14d9b00e989789212acb210f4766ecd35979da7", "Mr Sam Graham", "TJD/GRAHAM/S486562.001", "B24SRG", null, new(2026, 5, 5), "17 Powdermill Brae, Gorebridge, EH23 4HX", "CL in the left lane of a roundabout then TP moved into CL's lane and hit CL's vehicle..", "O'malley Recovery"),
        new($"{CorpusRoot}/OAK 02.DOC", "22395559092263e89dd7440e61e26521a0f693e87355ccdaf5f64bae77b06d4e", "Ms Anna Pachla", "TJD/PACHLA/S486035.001", "EN18KEJ", null, new(2026, 4, 27), "19 J Annandale Street, Edinburgh, EH21 7AH", "Client was driving her Taxi in the left lane. TP was going in same direction in right hand lane. Suddenly TP changed into the clients lane and collided with the clients vehicle. She thinks his intention was to turn left..", "Hfdrz Ltd Taxi"),
        new($"{CorpusRoot}/OAK 03.DOC", "c48c8702830036066d21ddacc9f3d224a0bfe5db15d5d68ad45d76a42a46f19a", "Mr Lewis Morgan", "JAA/MORGAN/S486439.001", "CV68OVM", null, new(2026, 5, 4), "41 Moffat Crescent, Lochgelly, KY5 9NY", "CL stationary on the road due to traffic when the oncoming TP hit CL's vehicle and proceed down the road.", "Wilson Breakdown Recovery"),
        new($"{CorpusRoot}/OAK 04.DOC", "191ac025ab19d0174375e8bf831ea6083f1ed2ef61be182e4055fe01cd5cfaa2", "Mr Mohammad Butt", "GHE/BUTT/S486424.001", "SG12BLS", "TOYOTA YARIS VVT-I SR", new(2026, 5, 3), "15 Greenacres Drive, Glasgow, G53 7BB", "that our client was proceeding correctly through a green light at a cross road when the defendant ran a red light, cutting across them to turn right, colliding with our client’s vehicle.", "Undent It"),
        new($"{CorpusRoot}/OAK 05.DOC", "70424671cf11e236e570db5bf0f806a23499d7d663f857f0a2c73c67e3c89b41", "Mr James O'Donnell", "JPS/O'DONNELL/S486079.001", "MF17WYH", null, new(2026, 4, 17), "99 Littleton Park, Barrhead, Glasgow, G78 2FA", "Clients was progressing down the narrow road as the tp initially was stationary in the passing place (photos attached). Tp all of a sudden pulled out of the passing place giving the client no where to go and colliding with the side of clients vehicle also pushing the vehicle into the hedges..", "Spray Tek Accident Repair Centre Ltd")
    ];

    private static IInstructionExtractionPolicy[] Policies() =>
        [
            new QdosInstructionExtractionPolicy(),
            new PchInstructionExtractionPolicy(),
            new AxInstructionExtractionPolicy(),
            new FwInstructionExtractionPolicy(),
            new QclInstructionExtractionPolicy(),
            new OakInstructionExtractionPolicy(),
            new SblInstructionExtractionPolicy(),
            new BlackInstructionExtractionPolicy(),
            new RjsInstructionExtractionPolicy(),
            new DfdInstructionExtractionPolicy(),
            new KbsInstructionExtractionPolicy(),
            new KerrInstructionExtractionPolicy(),
            new MpInstructionExtractionPolicy(),
            new YmlInstructionExtractionPolicy(),
            new AlsInstructionExtractionPolicy(),
            new BcInstructionExtractionPolicy(),
            new SwanInstructionExtractionPolicy(),
            new TenInstructionExtractionPolicy(),
            new AmsInstructionExtractionPolicy(),
            new AlisonInstructionExtractionPolicy(),
            new KmrInstructionExtractionPolicy(),
            new AbrahamsInstructionExtractionPolicy()
        ];

    [ReferencePackFact]
    public async Task OneGenuineInstructionPerPrincipalProvesSelectedWorkTypeAndMatchKeys()
    {
        var reader = new MimeKitPdfPigOpenXmlIntakeSourceReader(TimeProvider.System);
        var selector = new InstructionExtractionPolicySelector(Policies());
        var representatives = Expectations.GroupBy(sample => sample.Profile).Select(group => group.First()).ToArray();
        Assert.Equal(21, representatives.Length);
        foreach (var sample in representatives)
        {
            var bytes = await File.ReadAllBytesAsync(Path.Combine(PackRoot(), sample.PackRelativePath));
            var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
            Assert.Equal(sample.Sha256, hash);
            var read = await reader.ReadAsync(Source(bytes, Path.GetFileName(sample.PackRelativePath), hash), CancellationToken.None);
            Assert.Equal(IntakeSourceReadStatus.Readable, read.Status);
            Assert.False(read.IsIncomplete);
            if (sample.Profile == "MP")
            {
                Assert.True(read.RequiresOcr, "The genuine MP PDF is a scan, not an embedded-text instruction.");
                Assert.Equal(1, Assert.Single(read.ScannedPdfPages).PageNumber);
                const string ocrPath = "astra_output/reports/principals/MP/sources/6ca905773ea2.txt";
                const string ocrHash = "bf3ebed1dbca26fd20fe4b6ffa15737da8d6844ba91bf10deab859f1c47748d6";
                var ocrBytes = await File.ReadAllBytesAsync(Path.Combine(PackRoot(), ocrPath));
                Assert.Equal(ocrHash, Convert.ToHexStringLower(SHA256.HashData(ocrBytes)));
                var supplied = Encoding.UTF8.GetString(ocrBytes);
                Assert.Contains($"Source: {sample.PackRelativePath}", supplied, StringComparison.Ordinal);
                Assert.Contains($"SHA256: {hash}", supplied, StringComparison.Ordinal);
                var pageStart = supplied.IndexOf("[OCR page 1]", StringComparison.Ordinal);
                Assert.True(pageStart >= 0, "The supplied MP OCR evidence must identify its page.");
                // This is the supplied, hash-bound corpus OCR result, not an
                // Azure request or invented provider operation/response.
                read = IntakeOcrText.ReadResult(
                    $"uploaded {Path.GetFileName(sample.PackRelativePath)}",
                    hash,
                    new(
                        IntakeOcrState.Completed, "supplied-corpus", "astra-ocr", "reference-v1",
                        ResponseSha256: ocrHash, Pages: [new(1, supplied[pageStart..], [], [])]));
                Assert.Equal(hash, Assert.Single(read.Content).Locator?.Sha256);
                Assert.Equal("ocr", Assert.Single(read.Content).Locator?.DocumentRole);
            }
            var selection = selector.Select(read, InstructionDocumentSignature.InstructionRole);
            Assert.True(selection.Outcome == InstructionPolicySelectionOutcome.Selected, $"{sample.Profile}: {Describe(selection)}");
            Assert.Equal(sample.Profile, selection.Policy!.PrincipalCode);
            var instruction = read with { Content = selection.InstructionContent };
            var extracted = selection.Policy.Extract(instruction, ProcessedAtUtc, new(sample.Profile, "corpus-profile", 1));
            Assert.Empty(WrongIdentity(sample.PackRelativePath, sample, extracted));
            Assert.Empty(NeighbouringValuesThatArrived(sample.PackRelativePath, sample, extracted));
            Assert.Equal(InstructionPolicyApplicability.Applicable, extracted.Applicability);
            var classification = new PrincipalMailClassificationPolicy(sample.Profile).Classify(read, selection.InstructionContent);
            Assert.True(classification.Outcome == MailClassificationOutcome.Classified, $"{sample.Profile}: {classification.Reason}");
            // The first QDOS original requests an Audit. The first PCH one
            // says Connexus Audit Report and still starts with Inspection.
            Assert.Equal(sample.Profile == "QDOS" ? CaseType.Audit : CaseType.Inspection, classification.CaseType);
            if (sample.Profile != "QDOS")
            {
                // A controlled reply-context probe over unchanged original
                // document content; this is not claimed as another real email.
                var reply = read with { TransportEvidence = [new(IntakeEvidenceSource.Subject, "RE: instruction")] };
                Assert.Equal(MailClassificationOutcome.Unclassified,
                    new PrincipalMailClassificationPolicy(sample.Profile).Classify(reply, selection.InstructionContent).Outcome);
            }
            var matcher = new PrincipalCaseMatchPolicy(selection.Policy);
            var keys = matcher.ExtractMatchKeys(instruction);
            var draft = Assert.IsType<InstructionDraft>(extracted.InstructionDraft);
            var written = matcher.DeriveIndexKeys(new(draft.ClaimNumber, draft.VehicleRegistration, draft.ClaimantName, draft.DateOfIncident));
            Assert.True(keys.HasAnyKey, $"{sample.Profile}: the original supplied no match key.");
            Assert.Equal(written.DurableClaimToken, keys.DurableClaimToken);
            Assert.Equal(written.NormalizedVrm, keys.NormalizedVrm);
            if (sample.Profile == "YML")
            {
                Assert.Equal(sample.Identity, new ExpectedIdentity(draft.ClaimantName,
                    draft.ClaimNumber, draft.VehicleRegistration, draft.DateOfIncident));
                // A structural boundary probe over the same original output:
                // the issuer letterhead alone cannot stand in for its closing.
                var fragment = Assert.Single(instruction.Content);
                var closing = fragment.Text.LastIndexOf("HD UK Network", StringComparison.Ordinal);
                Assert.True(closing > fragment.Text.IndexOf("Dear Sirs", StringComparison.Ordinal));
                Assert.False(matcher.ExtractMatchKeys(instruction with
                {
                    Content = [fragment with { Text = fragment.Text[..closing] }]
                }).HasAnyKey);
            }
        }
    }

    [ReferencePackFact]
    public async Task EveryLabelledOriginalSelectsItsProfileAndMisidentifiesNothing()
    {
        var root = PackRoot();
        var reader = new MimeKitPdfPigOpenXmlIntakeSourceReader(TimeProvider.System);
        var selector = new InstructionExtractionPolicySelector(Policies());
        var report = new StringBuilder()
            .AppendLine("# Top-15 instruction corpus: per-profile, per-field matrix")
            .AppendLine()
            .AppendLine(CultureInfo.InvariantCulture, $"Pack root read from `{PackRootVariable}`.")
            .AppendLine(
                "Recall and ambiguity are MEASURED here, not asserted: five samples per "
                + "principal prove examples, not production accuracy, and no accuracy "
                + "threshold is claimed without operator-labelled holdouts.")
            .AppendLine();

        var readable = 0;
        var inconclusive = new List<string>();
        var failures = new List<string>();
        var counts = new Dictionary<(string Profile, string Field, string Disposition), int>();

        Assert.Equal(116, Expectations.Length);

        foreach (var expectation in Expectations)
        {
            var absolute = Path.Combine(
                root, expectation.PackRelativePath.Replace('/', Path.DirectorySeparatorChar));
            var name = Path.GetFileName(expectation.PackRelativePath);
            if (!File.Exists(absolute))
            {
                failures.Add($"{name}: the pack does not carry this original.");
                continue;
            }

            // Read once: the same bytes are hashed and handed to the reader, so
            // what was verified is what was measured.
            var bytes = await File.ReadAllBytesAsync(absolute);
            var sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
            if (!string.Equals(sha256, expectation.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                failures.Add(
                    $"{name}: hashes to {sha256}, and the pack records {expectation.Sha256}.");
                continue;
            }

            var readResult = await reader.ReadAsync(
                Source(bytes, name, sha256), CancellationToken.None);
            if (readResult.Status != IntakeSourceReadStatus.Readable || readResult.IsIncomplete)
            {
                inconclusive.Add(
                    $"{name}: {readResult.FailureReason ?? "the reader returned incomplete content"}"
                    + " - INCONCLUSIVE, which is not a pass.");
                continue;
            }

            // A read that recovered almost nothing has given the profile
            // nothing to identify and the policy nothing to extract. That is a
            // reader gap, and calling it a misidentification would blame the
            // wrong thing - so it is recorded as inconclusive, by which nobody
            // is reassured.
            var recovered = readResult.Content.Sum(fragment => fragment.Text.Length);
            if (recovered < MinimumRecoveredCharacters)
            {
                inconclusive.Add(
                    $"{name}: the reader recovered {recovered} characters, below the "
                    + $"{MinimumRecoveredCharacters} this measurement needs - INCONCLUSIVE, "
                    + "which is not a pass.");
                continue;
            }

            readable++;
            var selection = selector.Select(
                readResult, InstructionDocumentSignature.InstructionRole);
            if (selection.Outcome != InstructionPolicySelectionOutcome.Selected
                || !string.Equals(
                    selection.Policy!.PrincipalCode, expectation.Profile, StringComparison.Ordinal))
            {
                failures.Add(
                    $"{name}: the document selected {Describe(selection)}, and the labeller "
                    + $"assigned it {expectation.Profile}.");
                continue;
            }

            var policy = selection.Policy!;
            var profile = (IInstructionDocumentProfile)policy;
            var result = policy.Extract(
                readResult,
                ProcessedAtUtc,
                new(policy.PrincipalCode, profile.DocumentProfileKey, profile.DocumentProfileVersion));

            AppendSample(report, name, sha256, expectation, selection, result, profile, policy);
            Count(counts, expectation.Profile, result);
            failures.AddRange(WrongIdentity(name, expectation, result));
            failures.AddRange(NeighbouringValuesThatArrived(name, expectation, result));
        }

        AppendMatrix(report, counts);
        if (inconclusive.Count > 0)
        {
            report.AppendLine().AppendLine("## Inconclusive").AppendLine();
            foreach (var line in inconclusive)
            {
                report.AppendLine(CultureInfo.InvariantCulture, $"- {line}");
            }
        }

        WriteReport(report.ToString());

        Assert.True(
            readable > 0,
            "No labelled original could be read completely, so nothing was measured.");
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    [ReferencePackFact]
    public async Task PchOriginalsPreserveEveryExplicitVehicleMakeWithoutInventingModelOrMileage()
    {
        // Literal Vehicle Make rows in the five hash-bound originals. PCH calls
        // the whole printed description Make; neither Model nor the blank
        // Mileage row may be inferred by splitting this description.
        (string File, string Vehicle, string[] Variants)[] vehicles =
        [
            ("PCH 01.DOC", "VOLVO Xc90 r-design t8 phev awd",
                [
                    PchInstructionExtractionPolicy.PerformanceVariantKey
                ]),
            ("PCH 02.DOC", "MERCEDES-BENZ A 180 amg line premium+ m",
                []),
            ("PCH 03.DOC", "BMW 220i luxury auto",
                []),
            ("PCH 04.DOC", "Toyota Proace",
                []),
            ("PCH 05.DOC", "BMW X5 XDRIVE40D M SPORT AUTO",
                [])
        ];
        var reader = new MimeKitPdfPigOpenXmlIntakeSourceReader(TimeProvider.System);
        var policy = new PchInstructionExtractionPolicy();
        var selector = new InstructionExtractionPolicySelector([policy]);
        foreach (var (file, vehicle, variants) in vehicles)
        {
            var expectation = Assert.Single(Expectations,
                item => item.PackRelativePath == $"{CorpusRoot}/{file}");
            var bytes = await File.ReadAllBytesAsync(Path.Combine(
                PackRoot(), expectation.PackRelativePath.Replace('/', Path.DirectorySeparatorChar)));
            var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
            Assert.Equal(expectation.Sha256, hash);
            var read = await reader.ReadAsync(Source(bytes, file, hash), CancellationToken.None);
            Assert.Equal(IntakeSourceReadStatus.Readable, read.Status);
            Assert.False(read.IsIncomplete);
            var selection = selector.Select(read, InstructionDocumentSignature.InstructionRole);
            Assert.Equal(InstructionPolicySelectionOutcome.Selected, selection.Outcome);
            Assert.Equal(variants, selection.MatchedVariantKeys);
            var result = policy.Extract(read, ProcessedAtUtc,
                new("PCH", policy.DocumentProfileKey, policy.DocumentProfileVersion));
            var draft = Assert.IsType<InstructionDraft>(result.InstructionDraft);
            Assert.Equal(expectation.Identity.VehicleRegistration, draft.VehicleRegistration);
            Assert.Equal(vehicle, draft.VehicleMake);
            Assert.Null(draft.VehicleModel);
            Assert.Null(draft.VehicleMileage);
            var field = Assert.Single(result.Fields, item => item.Name == "Vehicle make");
            Assert.False(field.HasConflict);
            Assert.Equal(vehicle, field.SuggestedValue);
            Assert.NotEmpty(field.Candidates);
            var candidate = Assert.Single(field.Candidates);
            Assert.Equal(IntakeEvidenceSource.DocumentContent, candidate.Source);
            Assert.Equal($"uploaded {file}", candidate.SourceLabel);
            Assert.Null(candidate.Locator);
        }
    }

    [ReferencePackFact]
    public async Task FairwayOriginalsProduceExactCurrentInstructionFields()
    {
        var root = PackRoot();
        var reader = new MimeKitPdfPigOpenXmlIntakeSourceReader(TimeProvider.System);
        var policy = new FwInstructionExtractionPolicy();
        var selector = new InstructionExtractionPolicySelector([policy]);

        foreach (var expectation in FwExpectations)
        {
            var absolute = Path.Combine(
                root,
                expectation.PackRelativePath.Replace('/', Path.DirectorySeparatorChar));
            var bytes = await File.ReadAllBytesAsync(absolute);
            var sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
            Assert.Equal(expectation.Sha256, sha256);

            var read = await reader.ReadAsync(
                Source(bytes, Path.GetFileName(absolute), sha256),
                CancellationToken.None);
            Assert.Equal(IntakeSourceReadStatus.Readable, read.Status);
            Assert.False(read.IsIncomplete);
            var selection = selector.Select(read, InstructionDocumentSignature.InstructionRole);
            Assert.Equal(InstructionPolicySelectionOutcome.Selected, selection.Outcome);

            var result = policy.Extract(
                read,
                ProcessedAtUtc,
                new("FW", policy.DocumentProfileKey, policy.DocumentProfileVersion));
            var draft = Assert.IsType<InstructionDraft>(result.InstructionDraft);
            Assert.Equal(expectation.Claimant, draft.ClaimantName);
            Assert.Equal(expectation.Reference, draft.ClaimNumber);
            Assert.Equal(expectation.Registration, draft.VehicleRegistration);
            Assert.Equal(expectation.Vehicle, draft.VehicleMake);
            Assert.Equal(expectation.IncidentDate, draft.DateOfIncident);
            Assert.Equal(
                expectation.AccidentLocation,
                Assert.Single(result.Fields, field => field.Name == "Accident location").SuggestedValue);
            Assert.Equal(expectation.InspectionLocation, draft.InspectionAddress);
            Assert.Equal(expectation.Circumstances, draft.AccidentCircumstances);
            Assert.DoesNotContain(result.Fields, field => field.HasConflict);
            Assert.All(result.Fields.SelectMany(field => field.Candidates), candidate =>
                Assert.Contains("message body", candidate.SourceLabel, StringComparison.OrdinalIgnoreCase));
        }
    }

    [ReferencePackFact]
    public async Task QcLawOriginalsProduceExactBoundedInstructionFields()
    {
        var root = PackRoot();
        var reader = new MimeKitPdfPigOpenXmlIntakeSourceReader(TimeProvider.System);
        var policy = new QclInstructionExtractionPolicy();
        var selector = new InstructionExtractionPolicySelector([policy]);

        foreach (var expectation in QclExpectations)
        {
            var absolute = Path.Combine(
                root,
                expectation.PackRelativePath.Replace('/', Path.DirectorySeparatorChar));
            var bytes = await File.ReadAllBytesAsync(absolute);
            var sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
            Assert.Equal(expectation.Sha256, sha256);

            var read = await reader.ReadAsync(
                Source(bytes, Path.GetFileName(absolute), sha256),
                CancellationToken.None);
            Assert.Equal(IntakeSourceReadStatus.Readable, read.Status);
            Assert.False(read.IsIncomplete);
            var selection = selector.Select(read, InstructionDocumentSignature.InstructionRole);
            Assert.Equal(InstructionPolicySelectionOutcome.Selected, selection.Outcome);

            var result = policy.Extract(
                read,
                ProcessedAtUtc,
                new("QCL", policy.DocumentProfileKey, policy.DocumentProfileVersion));
            var draft = Assert.IsType<InstructionDraft>(result.InstructionDraft);
            Assert.Equal(expectation.Claimant, draft.ClaimantName);
            Assert.Equal(expectation.Reference, draft.ClaimNumber);
            Assert.Equal(expectation.Registration, draft.VehicleRegistration);
            Assert.Equal(expectation.Vehicle, draft.VehicleMake);
            Assert.Null(draft.VehicleModel);
            Assert.Equal(expectation.IncidentDate, draft.DateOfIncident);
            Assert.Equal(expectation.Location, draft.InspectionAddress);
            Assert.Null(draft.InspectionDate);
            Assert.Null(Assert.Single(
                result.Fields,
                field => field.Name == "Report deadline").SuggestedValue);
            Assert.Equal("QC Law", Assert.Single(
                result.Fields,
                field => field.Name == "Document issuer").SuggestedValue);
            Assert.Equal("Complex Reports", Assert.Single(
                result.Fields,
                field => field.Name == "Intermediary").SuggestedValue);
        }
    }

    [ReferencePackTheory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task OakwoodOriginalsProduceExactAlignedInstructionFields(int sampleIndex)
    {
        var root = PackRoot();
        var reader = new MimeKitPdfPigOpenXmlIntakeSourceReader(TimeProvider.System);
        var policy = new OakInstructionExtractionPolicy();
        var selector = new InstructionExtractionPolicySelector([policy]);
        var expectation = OakExpectations[sampleIndex];

        var absolute = Path.Combine(
            root,
            expectation.PackRelativePath.Replace('/', Path.DirectorySeparatorChar));
        var bytes = await File.ReadAllBytesAsync(absolute);
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
        Assert.Equal(expectation.Sha256, sha256);

        var read = await reader.ReadAsync(
            Source(bytes, Path.GetFileName(absolute), sha256),
            CancellationToken.None);
        Assert.Equal(IntakeSourceReadStatus.Readable, read.Status);
        Assert.False(read.IsIncomplete);
        var selection = selector.Select(read, InstructionDocumentSignature.InstructionRole);
        Assert.Equal(InstructionPolicySelectionOutcome.Selected, selection.Outcome);

        var result = policy.Extract(
            read,
            ProcessedAtUtc,
            new("OAK", policy.DocumentProfileKey, policy.DocumentProfileVersion));
        var draft = Assert.IsType<InstructionDraft>(result.InstructionDraft);
        Assert.Equal(expectation.Claimant, draft.ClaimantName);
        Assert.Equal(expectation.Reference, draft.ClaimNumber);
        Assert.Equal(expectation.Registration, draft.VehicleRegistration);
        Assert.Null(draft.VehicleMake);
        Assert.Equal(expectation.Model, draft.VehicleModel);
        Assert.Equal(expectation.IncidentDate, draft.DateOfIncident);
        Assert.Equal(expectation.InspectionAddress, draft.InspectionAddress);
        Assert.Equal(expectation.Circumstances, draft.AccidentCircumstances);
        Assert.Equal(expectation.Source, Assert.Single(
            result.Fields, field => field.Name == "Source").SuggestedValue);
        Assert.Equal(expectation.Source, Assert.Single(
            result.Fields, field => field.Name == "Introducer").SuggestedValue);
        Assert.Equal(IntakeLocatorKind.TableCell, Assert.Single(
            result.Fields, field => field.Name == "Claim reference").Candidates.Single().Locator!.Kind);
    }

    /// <summary>
    /// The gate each method file proposes: zero WRONG accepted identity. A
    /// value the labeller did not read is a miss and is measured above; a
    /// DIFFERENT value confidently accepted is a failure.
    /// </summary>
    private static IEnumerable<string> WrongIdentity(
        string name,
        SampleExpectation expectation,
        InstructionExtractionResult result)
    {
        var draft = result.InstructionDraft;
        if (draft is null)
        {
            yield return $"{name}: the policy produced no draft at all.";
            yield break;
        }

        foreach (var wrong in new[]
        {
            Compare(name, "claimant", expectation.Identity.ClaimantName, draft.ClaimantName),
            Compare(name, "reference", expectation.Identity.ClaimNumber, draft.ClaimNumber),
            Compare(
                name,
                "registration",
                expectation.Identity.VehicleRegistration,
                draft.VehicleRegistration),
            Compare(
                name,
                "incident date",
                expectation.Identity.DateOfIncident?.ToString("O", CultureInfo.InvariantCulture),
                draft.DateOfIncident?.ToString("O", CultureInfo.InvariantCulture))
        })
        {
            if (wrong is not null)
            {
                yield return wrong;
            }
        }
    }

    private static string? Compare(string name, string field, string? expected, string? actual) =>
        expected is null || actual is null || string.Equals(expected, actual, StringComparison.Ordinal)
            ? null
            : $"{name}: the {field} extracted as '{actual}', and the labelled value is '{expected}'.";

    private static IEnumerable<string> NeighbouringValuesThatArrived(
        string name,
        SampleExpectation expectation,
        InstructionExtractionResult result)
    {
        foreach (var negative in expectation.Negatives)
        {
            foreach (var field in result.Fields)
            {
                if (negative.Field is not null
                    && !string.Equals(field.Name, negative.Field, StringComparison.Ordinal))
                {
                    continue;
                }

                if (negative.Field is null && !IdentityFields.Contains(field.Name))
                {
                    continue;
                }

                if (field.SuggestedValue is { } value
                    && value.Contains(negative.Value, StringComparison.OrdinalIgnoreCase))
                {
                    yield return
                        $"{name}: '{field.Name}' carries '{negative.Value}'. {negative.Why}";
                }
            }
        }
    }

    private static readonly HashSet<string> IdentityFields = new(StringComparer.Ordinal)
    {
        "Claimant name",
        "Claim number",
        "Vehicle registration",
        "Vehicle description",
        "Vehicle make",
        "Vehicle model",
        "Date of incident",
        "Accident circumstances"
    };

    /// <summary>
    /// The serialized candidates for one original: field, normalized value,
    /// raw value, party and reference role, document role, source hash,
    /// occurrence, the page, cell, form field or region the reader reported,
    /// the policy key and version, and the disposition.
    /// </summary>
    private static void AppendSample(
        StringBuilder report,
        string name,
        string sha256,
        SampleExpectation expectation,
        InstructionPolicySelection selection,
        InstructionExtractionResult result,
        IInstructionDocumentProfile profile,
        IInstructionExtractionPolicy policy)
    {
        var roles = policy as IInstructionFieldRoles;
        report.AppendLine(CultureInfo.InvariantCulture, $"## {expectation.Profile} — {name}")
            .AppendLine()
            .AppendLine(CultureInfo.InvariantCulture, $"SHA-256 `{sha256}`.")
            .AppendLine(
                CultureInfo.InvariantCulture,
                $"Selected `{profile.DocumentProfileKey}` v{profile.DocumentProfileVersion}; "
                + $"matched template variants: {Variants(selection)}.")
            .AppendLine()
            .AppendLine(
                "| Field | Normalized | Raw | Party role | Reference role | Document role "
                + "| Occurrence | Locator | Policy | Disposition |")
            .AppendLine("| --- | --- | --- | --- | --- | --- | ---: | --- | --- | --- |");

        foreach (var field in result.Fields)
        {
            var role = roles is not null && roles.FieldRoles.TryGetValue(field.Name, out var found)
                ? found
                : new InstructionFieldRole(null, null);
            if (field.Candidates.Count == 0)
            {
                report.AppendLine(
                    CultureInfo.InvariantCulture,
                    $"| {field.Name} | | | {role.PartyRole} | {role.ReferenceRole} "
                    + $"| {profile.Signature.DocumentRole} | 0 | not stated "
                    + $"| {result.PolicyKey} v{result.PolicyVersion} | Missing |");
                continue;
            }

            var disposition = field.HasConflict
                ? nameof(SourceCandidateDisposition.Ambiguous)
                : nameof(SourceCandidateDisposition.Usable);
            var occurrence = 0;
            foreach (var candidate in field.Candidates)
            {
                report.AppendLine(
                    CultureInfo.InvariantCulture,
                    $"| {field.Name} | {Cell(field.HasConflict ? null : field.SuggestedValue)} "
                    + $"| {Cell(candidate.SourceValue)} | {role.PartyRole} | {role.ReferenceRole} "
                    + $"| {profile.Signature.DocumentRole} | {occurrence++} "
                    + $"| {Locator(candidate)} "
                    + $"| {result.PolicyKey} v{result.PolicyVersion} | {disposition} |");
            }
        }

        report.AppendLine();
    }

    /// <summary>
    /// The smallest useful layout locator the reader reported: its page, table
    /// cell, PDF form field, bounded region and message part where it has
    /// them, and the source label it always has.
    /// </summary>
    private static string Locator(InstructionFieldCandidate candidate)
    {
        var parts = new List<string> { Cell(candidate.SourceLabel) };
        var page = candidate.Locator?.Page
            ?? AnalyzeRetainedInstruction.PageFrom(candidate.SourceLabel);
        if (page is { } value)
        {
            parts.Add($"page {value}");
        }

        if (candidate.Locator is { } locator)
        {
            parts.Add($"kind {locator.Kind}");
            if (locator.Cell is { } cell)
            {
                parts.Add($"cell {cell}");
            }

            if (locator.FormField is { } formField)
            {
                parts.Add($"form field {formField}");
            }

            if (locator.Region is { } region)
            {
                parts.Add($"region {region}");
            }

            if (locator.MessagePart != IntakeMessagePart.None)
            {
                parts.Add($"message part {locator.MessagePart}");
            }
        }

        return string.Join("; ", parts);
    }

    private static void Count(
        Dictionary<(string, string, string), int> counts,
        string profile,
        InstructionExtractionResult result)
    {
        foreach (var field in result.Fields)
        {
            var disposition = field.Candidates.Count == 0
                ? nameof(SourceCandidateDisposition.Missing)
                : field.HasConflict
                    ? nameof(SourceCandidateDisposition.Ambiguous)
                    : nameof(SourceCandidateDisposition.Usable);
            var key = (profile, field.Name, disposition);
            counts[key] = counts.GetValueOrDefault(key) + 1;
        }
    }

    private static void AppendMatrix(
        StringBuilder report,
        Dictionary<(string Profile, string Field, string Disposition), int> counts)
    {
        report.AppendLine("## Measured coverage")
            .AppendLine()
            .AppendLine("| Profile | Field | Usable | Ambiguous | Missing |")
            .AppendLine("| --- | --- | ---: | ---: | ---: |");
        foreach (var group in counts.Keys
            .Select(key => (key.Profile, key.Field))
            .Distinct()
            .OrderBy(key => key.Profile, StringComparer.Ordinal)
            .ThenBy(key => key.Field, StringComparer.Ordinal))
        {
            report.AppendLine(
                CultureInfo.InvariantCulture,
                $"| {group.Profile} | {group.Field} "
                + $"| {counts.GetValueOrDefault((group.Profile, group.Field, nameof(SourceCandidateDisposition.Usable)))} "
                + $"| {counts.GetValueOrDefault((group.Profile, group.Field, nameof(SourceCandidateDisposition.Ambiguous)))} "
                + $"| {counts.GetValueOrDefault((group.Profile, group.Field, nameof(SourceCandidateDisposition.Missing)))} |");
        }
    }

    private static string Describe(InstructionPolicySelection selection) => selection.Outcome switch
    {
        InstructionPolicySelectionOutcome.Selected => selection.Policy!.PrincipalCode,
        InstructionPolicySelectionOutcome.Ambiguous =>
            $"ambiguously {string.Join(", ", selection.Matches.Select(item => item.PrincipalCode))}",
        _ => "no profile"
    };

    private static string Variants(InstructionPolicySelection selection) =>
        selection.MatchedVariantKeys.Count == 0
            ? "none recorded"
            : string.Join(", ", selection.MatchedVariantKeys)
                + (selection.MatchedVariantKeys.Count > 1 ? " (ambiguous)" : string.Empty);

    /// <summary>Table cells: the pipes and newlines a value may carry cannot break the row.</summary>
    internal static string Cell(string? value) => string.IsNullOrWhiteSpace(value)
        ? string.Empty
        : value.Replace("|", "\\|", StringComparison.Ordinal)
            .Replace("\r", " ", StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal)
            .Trim();

    private static IntakeSource Source(byte[] bytes, string name, string sha256) =>
        new(
            name,
            MediaType(name),
            bytes,
            ProcessedAtUtc,
            "top15-instruction-corpus",
            new(IntakeSourceChannel.ManualUpload, $"corpus-{sha256[..12]}"));

    internal static string MediaType(string name) =>
        Path.GetExtension(name).ToLowerInvariant() switch
        {
            ".pdf" => "application/pdf",
            ".doc" => "application/msword",
            ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            ".msg" => "application/vnd.ms-outlook",
            ".eml" => "message/rfc822",
            var other => throw new InvalidOperationException(
                $"The corpus carries an original this test has no media type for: '{other}'.")
        };

    internal const string PackRootVariable = PrincipalSourceManifestTests.PackRootVariable;

    internal static string PackRoot() =>
        PrincipalSourceManifestTests.ConfiguredPackRoot()
        ?? throw new InvalidOperationException(
            $"{PackRootVariable} is not set; this test should have been skipped.");

    private static void WriteReport(string content)
    {
        var directory = Path.Combine(
            CorpusPackage.RepositoryRoot, "artifacts", "evaluation", "v1-intake");
        Directory.CreateDirectory(directory);
        File.WriteAllText(
            Path.Combine(directory, "top15-instruction-corpus.md"),
            content,
            new UTF8Encoding(false));
    }
}

internal sealed class ReferencePackTheoryAttribute : TheoryAttribute
{
    public ReferencePackTheoryAttribute()
    {
        if (PrincipalSourceManifestTests.ConfiguredPackRoot() is null)
            Skip = $"{PrincipalSourceManifestTests.PackRootVariable} is absent.";
    }
}
