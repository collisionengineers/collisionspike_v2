using Pegasus.Core.Intake;

namespace Pegasus.Core.Tests.Intake.CaseMatching;

public sealed class MessageRegistrationExtractorTests
{
    public static TheoryData<string, string, string, string> Subjects => new()
    {
        {
            "forwarded-follow-up",
            "Fwd: Your Reg: CU15NFT Our Ref: 4504660413 Date of incident: 21.08.26",
            "",
            "CU15NFT"
        },
        { "spaced-plate", "Re: Your Reg: CU15 NFT", "", "CU15NFT" },
        { "lower-case", "re: reg ab12cde", "", "AB12CDE" },
        { "hyphenated-plate", "Reg AB12-CDE", "", "AB12CDE" },
        { "prefix-plate", "Reg A123BCD please", "", "A123BCD" },
        { "suffix-plate", "Reg ABC123D please", "", "ABC123D" },
        { "hyphenated-suffix", "Reg ABC-123D please", "", "ABC123D" },
        { "spaced-prefix", "Reg A123 BCD please", "", "" },
        { "spaced-suffix", "Reg ABC 123D please", "", "" },
        { "model-beside-plate", "Fwd: BMW 320D - Your Reg: CU15NFT", "", "CU15NFT" },
        { "word-and-number", "Quote for 9k on CU15NFT", "", "CU15NFT" },
        { "reference-letter", "Ref 45A", "", "" },
        { "two-hyphens", "Reg AB-12-CDE", "", "" },
        { "split-inside-a-half", "Reg A 123BCD", "", "" },
        { "space-and-hyphen", "Reg AB12- CDE", "", "" },
        { "space-before-last-letter", "Reg ABC123 D", "", "" },
        { "two-plates", "AB12CDE and XY99 ZZZ", "", "AB12CDE,XY99ZZZ" },
        { "repeated-plate", "AB12CDE then AB12 CDE", "", "AB12CDE" },
        { "number-only", "Our Ref 4504660413", "", "" },
        { "dateless-shape", "Re: AB1234 and 1234 AB", "", "" },
        { "inside-reference", "Claim QDOS/AB12CDE/1", "", "" },
        { "inside-longer-run", "Claim AB12CDE-0001", "", "" },
        { "claim-shaped-like-plate", "Re: CU15NFT", "cu15nft", "" },
        { "claim-beside-plate", "Re: CU15NFT and AB12CDE", "CU15NFT", "AB12CDE" },
        { "empty", "", "", "" }
    };

    [Theory]
    [MemberData(nameof(Subjects))]
    public void ReadsTheRegistrationsAMessageNames(
        string row,
        string subject,
        string claimReferences,
        string expected)
    {
        string[] claims = claimReferences.Length == 0
            ? []
            : claimReferences.Split(',');

        var found = MessageRegistrationExtractor.Extract(subject, claims);

        Assert.True(
            string.Join(',', found) == expected,
            $"{row}: read '{string.Join(',', found)}', expected '{expected}'.");
    }

    [Fact]
    public void NoTextNamesNoRegistration()
    {
        Assert.Empty(MessageRegistrationExtractor.Extract(null));
        Assert.Empty(MessageRegistrationExtractor.Extract("   "));
    }
}
