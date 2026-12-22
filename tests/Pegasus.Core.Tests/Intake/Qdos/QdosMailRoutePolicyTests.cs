using Pegasus.Core.Intake;

namespace Pegasus.Core.Tests.Intake.Qdos;

public sealed class PrincipalMailRoutePolicyTests
{
    [Theory]
    [InlineData("ABRAHAMS", "m.azam@abrahamssolicitors.co.uk")]
    [InlineData("ALISON", "bradford@alison-law.co.uk")]
    [InlineData("ALL", "handler@ac-solicitors.co.uk")]
    [InlineData("ALS", "kalan@autologistic.co.uk")]
    [InlineData("AMS", "info@amssolicitors.co.uk")]
    [InlineData("AX", "instructions@ax-uk.com")]
    [InlineData("BC", "N.Ellahi@bakercoleman.co.uk")]
    [InlineData("BLACK", "instructions@blackstone-legal.co.uk")]
    [InlineData("CW", "info@countrywidevehicles.com")]
    [InlineData("DFD", "instructions@dfd-solicitors.co.uk")]
    [InlineData("FW", "instructions@fairwaylegal.co.uk")]
    [InlineData("KBS", "instructions@knightsbridgesolicitors.co.uk")]
    [InlineData("KERR", "instructions@kerrbrown.co.uk")]
    [InlineData("KMR", "info@kmrlaw.co.uk")]
    [InlineData("MATT", "info@mattrowlandsolicitors.co.uk")]
    [InlineData("MP", "instructions@montrealprestige.co.uk")]
    [InlineData("NORTHONE", "office@northonesolicitors.co.uk")]
    [InlineData("OAK", "instructions@oakwoodscotland.co.uk")]
    [InlineData("OAK", "instructions@oakwoodsolicitors.co.uk")]
    [InlineData("PARKERS", "handler@parkers-solicitors.co.uk")]
    [InlineData("PCH", "instructions@pch-ltd.com")]
    [InlineData("PHOUSE", "office@parkhouseassist.com")]
    [InlineData("PHOUSE", "office@parkhousebodyshop.com")]
    [InlineData("PW", "office@porterwoodlaw.co.uk")]
    [InlineData("QCL", "instructions@qc-law.co.uk")]
    [InlineData("QDOS", "instructions@qdosassist.co.uk")]
    [InlineData("RC", "handler@reesclayton.co.uk")]
    [InlineData("RJS", "instructions@robertjameslaw.co.uk")]
    [InlineData("RL", "admin@regentlaw.co.uk")]
    [InlineData("SBL", "Claims@smartbusinesslink.com")]
    [InlineData("SS", "handler@savasandsavage.co.uk")]
    [InlineData("SWAN", "instructions@swansolicitors.co.uk")]
    [InlineData("TEN", "instructions@tenlegal.co.uk")]
    [InlineData("TP", "handler@taylorprice.co.uk")]
    [InlineData("ULA", "claims@united-legal.co.uk")]
    [InlineData("WIL", "office@williamsinjurylaw.co.uk")]
    [InlineData("WLS", "handler@woodlands-solicitors.com")]
    [InlineData("YML", "networkhduk@gmail.com")]
    public void EvidencedIdentityResolvesItsPrincipal(string principal, string address)
    {
        // Structural identity probes, not invented instruction emails.
        var result = new PrincipalMailRoutePolicy().Evaluate(Readable(transport:
            [new(IntakeEvidenceSource.Sender, address, IntakeSenderIdentityKind.Transport, "outer")]));
        Assert.Equal(MailRouteDisposition.Accepted, result.Disposition);
        Assert.Equal(principal, result.SelectedRoute?.PrincipalCode);
        Assert.Equal(MailRouteKind.DirectPrincipal, result.SelectedRoute?.Kind);
        Assert.Equal(address.ToLowerInvariant(), result.EffectiveSender?.Address.ToLowerInvariant());
    }

    [Theory]
    [InlineData("another@gmail.com")]
    [InlineData("networkhduk@gmail.com.invalid")]
    [InlineData("Claims@sbgl.co.uk")]
    [InlineData("kalan@mail.autologistic.co.uk")]
    [InlineData("kalan@autologistic.co.uk.invalid")]
    public void SharedMailboxOrUnprovedDomainDoesNotEstablishAPrincipal(string address)
    {
        var result = new PrincipalMailRoutePolicy().Evaluate(Readable(transport:
            [new(IntakeEvidenceSource.Sender, address, IntakeSenderIdentityKind.Transport, "outer")]));
        Assert.NotEqual(MailRouteDisposition.Accepted, result.Disposition);
        Assert.Null(result.SelectedRoute);
    }

    [Theory]
    [InlineData("connexus.co.uk")]
    [InlineData("ensurance-claims.co.uk")]
    public void AnIntermediaryRequiresOneAgreeingPchInstruction(string domain)
    {
        var read = Readable(transport:
            [new(IntakeEvidenceSource.Sender, $"instructions@{domain}", IntakeSenderIdentityKind.Transport, "outer")]);
        var sut = new PrincipalMailRoutePolicy();
        Assert.NotEqual(MailRouteDisposition.Accepted, sut.Evaluate(read, null, PchIntermediaries).Disposition);
        var selection = InstructionPolicySelection.Selected(new PchInstructionExtractionPolicy());
        var accepted = sut.Evaluate(read, selection, PchIntermediaries);
        Assert.Equal(MailRouteDisposition.Accepted, accepted.Disposition);
        Assert.Equal(MailRouteKind.Intermediary, accepted.SelectedRoute?.Kind);
        Assert.Equal("PCH", accepted.SelectedRoute?.PrincipalCode);
        Assert.Equal(domain, accepted.SelectedRoute?.RouteOwnerCode);
        Assert.Contains(accepted.Predicates, predicate => predicate.Key == "intermediary.accepted-policy"
            && predicate.Matched
            && predicate.Detail == "The evidenced intermediary and unique PCH instruction profile agree.");
        Assert.NotEqual(MailRouteDisposition.Accepted,
            sut.Evaluate(read, selection with { Policy = new QdosInstructionExtractionPolicy() }, PchIntermediaries).Disposition);
    }

    [Fact]
    public void WithoutTheDirectoryNoIntermediaryIsAccepted()
    {
        var read = Readable(transport:
            [new(IntakeEvidenceSource.Sender, "instructions@connexus.co.uk", IntakeSenderIdentityKind.Transport, "outer")]);
        var selection = InstructionPolicySelection.Selected(new PchInstructionExtractionPolicy());

        var result = new PrincipalMailRoutePolicy().Evaluate(read, selection);

        Assert.Equal(MailRouteDisposition.NoMatch, result.Disposition);
        Assert.Null(result.SelectedRoute);
        Assert.Contains(result.Predicates, predicate => predicate.Key == "intermediary.accepted-policy" && !predicate.Matched);
    }

    [Fact]
    public void AnIntermediaryIsAcceptedOnlyForThePrincipalItIsLinkedTo()
    {
        var read = Readable(transport:
            [new(IntakeEvidenceSource.Sender, "reports@qcl-intermediary.example", IntakeSenderIdentityKind.Transport, "outer")]);
        var linkedToQcl = new IntermediaryDomains([("desk@qcl-intermediary.example", "QCL")]);
        var sut = new PrincipalMailRoutePolicy();

        var refused = sut.Evaluate(
            read, InstructionPolicySelection.Selected(new PchInstructionExtractionPolicy()), linkedToQcl);
        Assert.Equal(MailRouteDisposition.NoMatch, refused.Disposition);
        Assert.Null(refused.SelectedRoute);

        var accepted = sut.Evaluate(
            read, InstructionPolicySelection.Selected(new QclInstructionExtractionPolicy()), linkedToQcl);
        Assert.Equal(MailRouteDisposition.Accepted, accepted.Disposition);
        Assert.Equal(new MailRouteSelection("qcl-intermediary.example", MailRouteKind.Intermediary, "QCL"), accepted.SelectedRoute);
        Assert.Contains(accepted.Predicates, predicate => predicate.Key == "intermediary.accepted-policy"
            && predicate.Detail == "The evidenced intermediary and unique QCL instruction profile agree.");
    }

    [Theory]
    [InlineData("subdomain", "instructions@mail.connexus.co.uk")]
    [InlineData("suffix", "instructions@connexus.co.uk.example.com")]
    [InlineData("prefix", "instructions@myconnexus.co.uk")]
    public void AnIntermediaryDomainIsNeverWidened(string row, string address)
    {
        Assert.NotEmpty(row);
        var result = new PrincipalMailRoutePolicy().Evaluate(
            Readable(transport: [new(IntakeEvidenceSource.Sender, address, IntakeSenderIdentityKind.Transport, "outer")]),
            InstructionPolicySelection.Selected(new PchInstructionExtractionPolicy()),
            PchIntermediaries);

        Assert.Equal(MailRouteDisposition.NoMatch, result.Disposition);
        Assert.Null(result.SelectedRoute);
    }

    [Fact]
    public void AnIntermediaryMatchesInAnyCase()
    {
        const string address = "Instructions@Connexus.CO.UK";

        var result = new PrincipalMailRoutePolicy().Evaluate(
            Readable(transport: [new(IntakeEvidenceSource.Sender, address, IntakeSenderIdentityKind.Transport, "outer")]),
            InstructionPolicySelection.Selected(new PchInstructionExtractionPolicy()),
            PchIntermediaries);

        Assert.Equal(MailRouteDisposition.Accepted, result.Disposition);
        Assert.Equal(MailRouteKind.Intermediary, result.SelectedRoute?.Kind);
        Assert.Equal("PCH", result.SelectedRoute?.PrincipalCode);
        Assert.Equal(address, result.EffectiveSender?.Address);
    }

    [Fact]
    public void ASenderThatIsBothADirectIdentityAndAnIntermediaryNeedsSorting()
    {
        var read = Readable(transport:
            [new(IntakeEvidenceSource.Sender, "instructions@qc-law.co.uk", IntakeSenderIdentityKind.Transport, "outer")]);
        var overlapping = new IntermediaryDomains([("intake@qc-law.co.uk", "PCH")]);

        var result = new PrincipalMailRoutePolicy().Evaluate(
            read, InstructionPolicySelection.Selected(new PchInstructionExtractionPolicy()), overlapping);

        Assert.Equal(MailRouteDisposition.NeedsSorting, result.Disposition);
        Assert.Null(result.SelectedRoute);
        Assert.Contains(result.Predicates, predicate => predicate.Key == "direct.principal-identity" && predicate.Matched);
        Assert.Contains(result.Predicates, predicate => predicate.Key == "intermediary.accepted-policy" && predicate.Matched);
    }

    [Fact]
    public void GeneralizedPolicyHasItsOwnVersionedIdentity()
    {
        Assert.Equal("principal_mail_route", PrincipalMailRoutePolicy.Key);
        Assert.Equal(1, PrincipalMailRoutePolicy.Version);
    }

    [Fact]
    public void AcceptedSetIsExactlyTheThreeOperatorAcceptedDomains()
    {
        string[] expected = ["qdosassist.co.uk", "qdoslaw.co.uk", "qdosassists.co.uk"];
        Assert.Equal(expected, PrincipalMailRoutePolicy.AcceptedIdentities["QDOS"].ToArray());
    }

    [Theory]
    [InlineData("qdosassist.co.uk")]
    [InlineData("qdoslaw.co.uk")]
    [InlineData("qdosassists.co.uk")]
    public void EachAcceptedDomainIsAcceptedDirectly(string domain)
    {
        var result = new PrincipalMailRoutePolicy().Evaluate(
            Readable(
                transport:
                [
                    new(
                        IntakeEvidenceSource.Sender,
                        $"instructions@{domain}",
                        IntakeSenderIdentityKind.Transport,
                        "outer message")
                ]));

        Assert.Equal(MailRouteDisposition.Accepted, result.Disposition);
        var route = Assert.IsType<MailRouteSelection>(result.SelectedRoute);
        Assert.Equal(MailRouteKind.DirectPrincipal, route.Kind);
        Assert.Equal("QDOS", route.PrincipalCode);
        Assert.Equal(1, result.PolicyVersion);
    }

    [Fact]
    public void MatchedPredicateReasonNamesTheExactAcceptedDomain()
    {
        var result = new PrincipalMailRoutePolicy().Evaluate(
            Readable(
                transport:
                [
                    new(
                        IntakeEvidenceSource.Sender,
                        "legal@qdoslaw.co.uk",
                        IntakeSenderIdentityKind.Transport,
                        "outer message")
                ]));

        var predicate = Assert.Single(
            result.Predicates,
            item => item.Key == "direct.principal-identity");
        Assert.True(predicate.Matched);
        Assert.Contains("'qdoslaw.co.uk'", predicate.Detail, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("mail.qdosassist.co.uk")]
    [InlineData("qdosassist.co.uk.example.com")]
    public void SubdomainAndSuffixWideningsAreRejected(string domain)
    {
        var result = new PrincipalMailRoutePolicy().Evaluate(
            Readable(
                transport:
                [
                    new(
                        IntakeEvidenceSource.Sender,
                        $"instructions@{domain}",
                        IntakeSenderIdentityKind.Transport,
                        "outer message")
                ]));

        Assert.Equal(MailRouteDisposition.NoMatch, result.Disposition);
        Assert.Null(result.SelectedRoute);
    }

    [Theory]
    [InlineData("pch-ltd.com", "PCH")]
    [InlineData("connexus.co.uk", null)]
    [InlineData("ensurance-claims.co.uk", null)]
    [InlineData("ax-uk.com", "AX")]
    [InlineData("oakwoodsolicitors.co.uk", "OAK")]
    [InlineData("oakwoodscotland.co.uk", "OAK")]
    [InlineData("knightsbridgesolicitors.co.uk", "KBS")]
    [InlineData("robertjameslaw.co.uk", "RJS")]
    [InlineData("blackstone-legal.co.uk", "BLACK")]
    [InlineData("dfd-solicitors.co.uk", "DFD")]
    [InlineData("qc-law.co.uk", "QCL")]
    [InlineData("fairwaylegal.co.uk", "FW")]
    [InlineData("montrealprestige.co.uk", "MP")]
    public void EvidencedInventoryDomainsResolveTheirPrincipalButIntermediariesNeedAProfile(string domain, string? principal)
    {
        var result = new PrincipalMailRoutePolicy().Evaluate(
            Readable(
                transport:
                [
                    new(
                        IntakeEvidenceSource.Sender,
                        $"claims@{domain}",
                        IntakeSenderIdentityKind.Transport,
                        "outer message")
                ]),
            null,
            PchIntermediaries);

        Assert.Equal(principal is null ? MailRouteDisposition.NoMatch : MailRouteDisposition.Accepted, result.Disposition);
        Assert.Equal(principal, result.SelectedRoute?.PrincipalCode);
        if (principal is not null)
        {
            Assert.Equal(MailRouteKind.DirectPrincipal, result.SelectedRoute?.Kind);
            Assert.Equal($"claims@{domain}", result.EffectiveSender?.Address);
            Assert.Contains(result.Predicates, predicate => predicate.Key == "direct.principal-identity" && predicate.Matched);
        }
    }

    [Fact]
    public void CurrentContentExcludesAnAttachedEmailAndQuotedHistory()
    {
        var read = Readable() with
        {
            Content =
            [
                new(IntakeEvidenceSource.DocumentContent, "message, attachment 1: LtrtoAuditEngin.pdf, page 1", "Audit instruction"),
                new(IntakeEvidenceSource.EmailBody, "message, attached email 1, message body", "New claim"),
                new(IntakeEvidenceSource.EmailBody, "message, quoted history", "Older claim",
                    IntakeSourceLocator.ForMessagePart(IntakeMessagePart.QuotedHistory))
            ]
        };

        var current = Assert.Single(PrincipalMailRoutePolicy.CurrentInstructionContent(read));
        Assert.Equal("message, attachment 1: LtrtoAuditEngin.pdf, page 1", current.SourceLabel);
    }

    // The two PCH intermediaries as the Contacts directory links them (synthetic mailboxes).
    private static readonly IntermediaryDomains PchIntermediaries = new(
        [("desk@connexus.co.uk", "PCH"), ("desk@ensurance-claims.co.uk", "PCH")]);

    private static IntakeSourceReadResult Readable(
        IReadOnlyList<IntakeTransportEvidence>? transport = null) =>
        new(
            IntakeSourceReadStatus.Readable,
            [],
            transport ?? [],
            [],
            false);
}
