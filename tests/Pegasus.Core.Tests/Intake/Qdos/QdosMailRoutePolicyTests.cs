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
    public void EvidencedIdentityHasTheSamePrincipalDirectAndStaffForwarded(string principal, string address)
    {
        // Structural identity probes, not invented instruction emails.
        foreach (var forwarded in new[] { false, true })
        {
            IntakeTransportEvidence[] transport = forwarded
                ? [new(IntakeEvidenceSource.Sender, "digital@collisionengineers.co.uk", IntakeSenderIdentityKind.Transport, "outer"),
                   new(IntakeEvidenceSource.Sender, address, IntakeSenderIdentityKind.AttachedOriginal, "original")]
                : [new(IntakeEvidenceSource.Sender, address, IntakeSenderIdentityKind.Transport, "outer")];
            var result = new PrincipalMailRoutePolicy().Evaluate(Readable(transport: transport));
            Assert.Equal(MailRouteDisposition.Accepted, result.Disposition);
            Assert.Equal(principal, result.SelectedRoute?.PrincipalCode);
            Assert.Equal(MailRouteKind.DirectPrincipal, result.SelectedRoute?.Kind);
            Assert.Equal(address.ToLowerInvariant(), result.EffectiveSender?.Address.ToLowerInvariant());
        }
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

    [Theory]
    [InlineData("direct", false)]
    [InlineData("forwarded", true)]
    public void AnIntermediaryMatchesInAnyCaseDirectOrStaffForwarded(string row, bool forwarded)
    {
        Assert.NotEmpty(row);
        const string address = "Instructions@Connexus.CO.UK";
        IntakeTransportEvidence[] transport = forwarded
            ? [new(IntakeEvidenceSource.Sender, "desk@collisionengineers.co.uk", IntakeSenderIdentityKind.Transport, "outer"),
               new(IntakeEvidenceSource.Sender, address, IntakeSenderIdentityKind.AttachedOriginal, "original")]
            : [new(IntakeEvidenceSource.Sender, address, IntakeSenderIdentityKind.Transport, "outer")];

        var result = new PrincipalMailRoutePolicy().Evaluate(
            Readable(transport: transport),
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

    [Theory]
    [InlineData("qdosassist.co.uk")]
    [InlineData("qdoslaw.co.uk")]
    [InlineData("qdosassists.co.uk")]
    public void EachAcceptedDomainIsAcceptedThroughAStaffForward(string domain)
    {
        var result = new PrincipalMailRoutePolicy().Evaluate(
            Readable(
                transport:
                [
                    new(
                        IntakeEvidenceSource.Sender,
                        "staff@collisionengineers.co.uk",
                        IntakeSenderIdentityKind.Transport,
                        "outer message"),
                    new(
                        IntakeEvidenceSource.Sender,
                        $"instructions@{domain}",
                        IntakeSenderIdentityKind.AttachedOriginal,
                        "attached original")
                ]));

        Assert.Equal(MailRouteDisposition.Accepted, result.Disposition);
        Assert.Equal($"instructions@{domain}", result.EffectiveSender?.Address);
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
    public void StaffForwardUsesUnambiguousAttachedOriginalAndRetainsTransportIdentity()
    {
        var result = new PrincipalMailRoutePolicy().Evaluate(
            Readable(
                transport:
                [
                    new(
                        IntakeEvidenceSource.Sender,
                        "staff@collisionengineers.co.uk",
                        IntakeSenderIdentityKind.Transport,
                        "outer message"),
                    new(
                        IntakeEvidenceSource.Sender,
                        "instructions@qdosassist.co.uk",
                        IntakeSenderIdentityKind.AttachedOriginal,
                        "attached original")
                ]));

        Assert.Equal(MailRouteDisposition.Accepted, result.Disposition);
        var route = Assert.IsType<MailRouteSelection>(result.SelectedRoute);
        Assert.Equal(MailRouteKind.DirectPrincipal, route.Kind);
        Assert.Equal("QDOS", route.RouteOwnerCode);
        Assert.Equal("QDOS", route.PrincipalCode);
        Assert.Equal("staff@collisionengineers.co.uk", Assert.Single(result.TransportIdentities).Address);
        Assert.Equal("instructions@qdosassist.co.uk", Assert.Single(result.OriginalIdentities).Address);
        Assert.Equal("instructions@qdosassist.co.uk", result.EffectiveSender?.Address);
        Assert.Equal(PrincipalMailRoutePolicy.Version, result.PolicyVersion);
    }

    [Fact]
    public void StaffForwardUsesUnambiguousInlineOriginalAndRetainsTransportIdentity()
    {
        var result = new PrincipalMailRoutePolicy().Evaluate(
            Readable(
                transport:
                [
                    new(
                        IntakeEvidenceSource.Sender,
                        "staff@collisionengineers.co.uk",
                        IntakeSenderIdentityKind.Transport,
                        "outer message"),
                    new(
                        IntakeEvidenceSource.Sender,
                        "instructions@qdosassist.co.uk",
                        IntakeSenderIdentityKind.InlineForwardedOriginal,
                        "inline forwarded-message header")
                ]));

        Assert.Equal(MailRouteDisposition.Accepted, result.Disposition);
        Assert.Equal("staff@collisionengineers.co.uk", Assert.Single(result.TransportIdentities).Address);
        var original = Assert.Single(result.OriginalIdentities);
        Assert.Equal("instructions@qdosassist.co.uk", original.Address);
        Assert.Equal("inline forwarded-message header", original.SourceLabel);
        Assert.Equal("instructions@qdosassist.co.uk", result.EffectiveSender?.Address);
        Assert.Equal(PrincipalMailRoutePolicy.Version, result.PolicyVersion);
    }

    /// <summary>
    /// A staff inline forward's header names the
    /// original; an e-mail the forwarded message carried is an attachment,
    /// not a second original (the Tawqir Ahmed audit e-mail).
    /// </summary>
    [Fact]
    public void StaffForwardInlineOriginalWinsOverACarriedAttachedEmail()
    {
        var result = new PrincipalMailRoutePolicy().Evaluate(
            Readable(
                transport:
                [
                    new(
                        IntakeEvidenceSource.Sender,
                        "staff@collisionengineers.co.uk",
                        IntakeSenderIdentityKind.Transport,
                        "message"),
                    new(
                        IntakeEvidenceSource.Sender,
                        "first@qdosassist.co.uk",
                        IntakeSenderIdentityKind.AttachedOriginal,
                        "message, attached email 1"),
                    new(
                        IntakeEvidenceSource.Sender,
                        "second@qdosassist.co.uk",
                        IntakeSenderIdentityKind.InlineForwardedOriginal,
                        "message, inline forwarded-message header")
                ]));

        Assert.Equal(MailRouteDisposition.Accepted, result.Disposition);
        Assert.Equal("QDOS", result.SelectedRoute?.PrincipalCode);
        Assert.Equal("second@qdosassist.co.uk", Assert.Single(result.OriginalIdentities).Address);
        Assert.Equal("second@qdosassist.co.uk", result.EffectiveSender?.Address);
        Assert.Contains(
            result.Predicates,
            predicate => predicate.Key == "forward.original-exactly-one" && predicate.Matched);
    }

    [Fact]
    public void StaffInlineForwardCurrentContentExcludesTheCarriedAttachedEmail()
    {
        var read = Readable(
            transport:
            [
                new(IntakeEvidenceSource.Sender, "staff@collisionengineers.co.uk", IntakeSenderIdentityKind.Transport, "message"),
                new(IntakeEvidenceSource.Sender, "first@qdosassist.co.uk", IntakeSenderIdentityKind.AttachedOriginal, "message, attached email 1"),
                new(IntakeEvidenceSource.Sender, "second@qdosassist.co.uk", IntakeSenderIdentityKind.InlineForwardedOriginal, "message, inline forwarded-message header")
            ]) with
        {
            Content =
            [
                new(IntakeEvidenceSource.DocumentContent, "message, attachment 1: LtrtoAuditEngin.pdf, page 1", "Audit instruction"),
                new(IntakeEvidenceSource.EmailBody, "message, attached email 1, message body", "New claim")
            ]
        };

        var current = Assert.Single(PrincipalMailRoutePolicy.CurrentInstructionContent(read));
        Assert.Equal("message, attachment 1: LtrtoAuditEngin.pdf, page 1", current.SourceLabel);
    }

    [Fact]
    public void StaffForwardWithConflictingAttachedOriginalsFailsClosed()
    {
        var result = new PrincipalMailRoutePolicy().Evaluate(
            Readable(
                transport:
                [
                    new(
                        IntakeEvidenceSource.Sender,
                        "staff@collisionengineers.co.uk",
                        IntakeSenderIdentityKind.Transport,
                        "outer message"),
                    new(
                        IntakeEvidenceSource.Sender,
                        "first@qdosassist.co.uk",
                        IntakeSenderIdentityKind.AttachedOriginal,
                        "attached original one"),
                    new(
                        IntakeEvidenceSource.Sender,
                        "second@qdosassist.co.uk",
                        IntakeSenderIdentityKind.AttachedOriginal,
                        "attached original two")
                ]));

        Assert.Equal(MailRouteDisposition.NeedsSorting, result.Disposition);
        Assert.Null(result.SelectedRoute);
        Assert.Null(result.EffectiveSender);
        Assert.Equal(2, result.OriginalIdentities.Count);
        Assert.Contains(
            result.Predicates,
            predicate => predicate.Key == "forward.original-exactly-one" && !predicate.Matched);
    }

    /// <summary>
    /// Issue 1042: a reply to a Collision Engineers staff forward answers the
    /// proven original sender; a forward inside the Principal's own
    /// organisation, or one that could not be unwrapped, answers its own sender.
    /// </summary>
    [Theory]
    [InlineData("staff", "desk@collisionengineers.co.uk", "randerson@qdosassist.co.uk", "randerson@qdosassist.co.uk")]
    [InlineData("staff-case", "Desk@CollisionEngineers.co.uk", "randerson@qdosassist.co.uk", "randerson@qdosassist.co.uk")]
    [InlineData("principal", "colleague@qdosassist.co.uk", "colleague@qdosassist.co.uk", null)]
    [InlineData("unwrapped", "desk@collisionengineers.co.uk", null, null)]
    [InlineData("internal", "desk@collisionengineers.co.uk", "alex@collisionengineers.co.uk", null)]
    [InlineData("direct", "randerson@qdosassist.co.uk", null, null)]
    public void AStaffForwardIsAnsweredToItsOriginalSender(
        string row, string transport, string? effective, string? expected)
    {
        Assert.NotEmpty(row);
        Assert.Equal(expected, PrincipalMailRoutePolicy.StaffForwardOriginalSender(transport, effective));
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
