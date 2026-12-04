using Pegasus.Core.Cases;

namespace Pegasus.Core.Tests.Cases;

/// <summary>A Save prepared before a WhatsApp chat's contact filled a party keeps the fill, and never staff's typed name.</summary>
public sealed class KeepSystemCaseDataFillsPartyTests
{
    private static readonly Guid Garage = new("00000000-0000-0000-0000-0000000000c1");
    private static readonly Guid Insurer = new("00000000-0000-0000-0000-0000000000d1");

    [Fact]
    public void AnEmptyPartyPostedAfterAFillKeepsTheFilledRecord()
    {
        var persisted = new CaseEditableData(
            RepairerId: Garage, RepairerVersion: 3, RepairerName: "Oakwood Repairs",
            ClaimSourceId: Insurer, ClaimSourceVersion: 2, ClaimSourceName: "Hallam Claims",
            ClaimSourceContactTelephone: "01234 567890");
        var filled = new HashSet<string>(StringComparer.Ordinal)
        {
            CaseDataFieldNames.RepairerId,
            CaseDataFieldNames.ClaimSourceId
        };

        var kept = CaseWorkspacePolicy.KeepSystemCaseDataFills(new CaseEditableData(), persisted, filled);

        Assert.Equal(Garage, kept.RepairerId);
        Assert.Equal("Oakwood Repairs", kept.RepairerName);
        Assert.Equal(3, kept.RepairerVersion);
        Assert.Equal(Insurer, kept.ClaimSourceId);
        Assert.Equal("Hallam Claims", kept.ClaimSourceName);
        Assert.Equal("01234 567890", kept.ClaimSourceContactTelephone);
    }

    [Fact]
    public void ANameStaffTypedWithoutARecordIsNotReplacedByTheFill()
    {
        var persisted = new CaseEditableData(RepairerId: Garage, RepairerVersion: 3, RepairerName: "Oakwood Repairs");
        var filled = new HashSet<string>(StringComparer.Ordinal) { CaseDataFieldNames.RepairerId };
        var posted = new CaseEditableData(RepairerName: "Typed Garage");

        var kept = CaseWorkspacePolicy.KeepSystemCaseDataFills(posted, persisted, filled);

        Assert.Null(kept.RepairerId);
        Assert.Equal("Typed Garage", kept.RepairerName);
    }

    [Fact]
    public void APartyThatWasNotFilledIsLeftAsPosted()
    {
        var persisted = new CaseEditableData(RepairerId: Garage, RepairerName: "Oakwood Repairs");

        var kept = CaseWorkspacePolicy.KeepSystemCaseDataFills(
            new CaseEditableData(), persisted, new HashSet<string>(StringComparer.Ordinal));

        Assert.Null(kept.RepairerId);
        Assert.Null(kept.RepairerName);
    }

    [Fact]
    public void InHireARuleFilledIsKeptFromAFormPostedBlankBeforeTheFill()
    {
        var persisted = new CaseEditableData(InHire: false);
        var filled = new HashSet<string>(StringComparer.Ordinal) { CaseDataFieldNames.InHire };

        Assert.False(CaseWorkspacePolicy.KeepSystemCaseDataFills(new CaseEditableData(), persisted, filled).InHire);
        Assert.True(CaseWorkspacePolicy.KeepSystemCaseDataFills(new CaseEditableData(InHire: true), persisted, filled).InHire);
        Assert.Null(CaseWorkspacePolicy.KeepSystemCaseDataFills(new CaseEditableData(), persisted, new HashSet<string>()).InHire);
    }
}
