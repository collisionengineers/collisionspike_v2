using Microsoft.EntityFrameworkCore;
using Pegasus.Core.Cases;

namespace Pegasus.Infrastructure.Persistence;

internal static class CaseWorkflowModelConfiguration
{
    public static void Configure(ModelBuilder builder)
    {
        builder.Entity<CaseWorkflowEntity>(entity =>
        {
            entity.ToTable("CaseWorkflows", table =>
            {
                table.HasCheckConstraint("CK_CaseWorkflows_Version", "[Version] >= 0");
                table.HasCheckConstraint("CK_CaseWorkflows_EditLeaseGeneration", "[EditLeaseGeneration] >= 0");
                table.HasCheckConstraint(
                    "CK_CaseWorkflows_ReplacementNotSelf",
                    "[ReplacementCaseId] IS NULL OR [ReplacementCaseId] <> [CaseId]");
                table.HasCheckConstraint(
                    "CK_CaseWorkflows_OriginalNotSelf",
                    "[OriginalCaseId] IS NULL OR [OriginalCaseId] <> [CaseId]");
                table.HasCheckConstraint(
                    "CK_CaseWorkflows_HoldReview",
                    "[HoldReviewOn] IS NULL OR [HeldAtUtc] IS NOT NULL");
                table.HasCheckConstraint(
                    "CK_CaseWorkflows_HoldReason",
                    "[HoldReason] IS NULL OR [HeldAtUtc] IS NOT NULL");
                table.HasCheckConstraint(
                    "CK_CaseWorkflows_HoldAwaitsRepairInvoice",
                    "[HoldAwaitsRepairInvoice] = 0 OR [HeldAtUtc] IS NOT NULL");
                table.HasCheckConstraint(
                    "CK_CaseWorkflows_EditRequestAnswer",
                    "[EditRequestAnswer] IS NULL OR [EditRequestAnswer] IN ('accepted', 'declined', 'withdrawn')");
                table.HasCheckConstraint(
                    "CK_CaseWorkflows_EditRequestShape",
                    "([EditRequestId] IS NULL AND [EditRequesterKind] IS NULL AND [EditRequester] IS NULL AND [EditRequestHolder] IS NULL AND [EditRequestOperationKey] IS NULL AND [EditRequestedAtUtc] IS NULL AND [EditRequestAnswer] IS NULL) OR ([EditRequestId] IS NOT NULL AND [EditRequesterKind] IS NOT NULL AND [EditRequester] IS NOT NULL AND [EditRequestHolder] IS NOT NULL AND [EditRequestOperationKey] IS NOT NULL AND [EditRequestedAtUtc] IS NOT NULL)");
                table.HasCheckConstraint(
                    "CK_CaseWorkflows_ArchiveMetadata",
                    "([ArchivedAtUtc] IS NULL AND [ArchivedByKind] IS NULL AND [ArchivedBySubjectId] IS NULL AND [ArchivedByRolesJson] IS NULL AND [ArchiveReason] IS NULL) OR ([ArchivedAtUtc] IS NOT NULL AND [ArchivedByKind] IS NOT NULL AND [ArchivedBySubjectId] IS NOT NULL AND [ArchivedByRolesJson] IS NOT NULL AND [ArchiveReason] IS NOT NULL AND [ArchiveReason] <> '')");
            });
            entity.HasKey(item => item.CaseId);
            entity.Property(item => item.State).HasMaxLength(40).IsRequired();
            entity.Property(item => item.PreHoldState).HasMaxLength(40);
            entity.Property(item => item.HoldReason).HasMaxLength(500);
            entity.Property(item => item.ClosureOutcome).HasMaxLength(40);
            entity.Property(item => item.ArchivedByKind).HasMaxLength(40);
            entity.Property(item => item.ArchivedBySubjectId).HasMaxLength(200);
            entity.Property(item => item.ArchivedByRolesJson).HasMaxLength(500);
            entity.Property(item => item.ArchiveReason).HasMaxLength(500);
            entity.Property(item => item.EditLeaseToken).HasMaxLength(64).IsFixedLength();
            entity.Property(item => item.EditLeaseTokenHash).HasMaxLength(64).IsFixedLength();
            entity.Property(item => item.EditLeaseRequestHash).HasMaxLength(64).IsFixedLength();
            entity.Property(item => item.EditLeaseHolder).HasMaxLength(200);
            entity.Property(item => item.EditLeaseHolderKind).HasMaxLength(40);
            entity.Property(item => item.EditLeaseOperationKey).HasMaxLength(100);
            entity.Property(item => item.EditLeaseGeneration).HasDefaultValue(0L);
            entity.Property(item => item.EditRequesterKind).HasMaxLength(40);
            entity.Property(item => item.EditRequester).HasMaxLength(200);
            entity.Property(item => item.EditRequestHolder).HasMaxLength(200);
            entity.Property(item => item.EditRequestOperationKey).HasMaxLength(100);
            entity.Property(item => item.EditRequestAnswer).HasMaxLength(16);
            entity.Property(item => item.Version).IsConcurrencyToken();
            entity.Property(item => item.ConcurrencyToken).IsConcurrencyToken().ValueGeneratedNever();
            entity.HasIndex(item => item.ReportApprovalId).IsUnique();
            entity.HasIndex(item => item.ReportSentEvidenceId).IsUnique();
            entity.HasIndex(item => item.ReplacementCaseId).IsUnique();
            entity.HasIndex(item => item.OriginalCaseId).IsUnique();
            // The Work Centre reads every queue by workflow state.
            entity.HasIndex(item => item.State);
            entity.Property(item => item.HasOpenQuery).HasDefaultValue(false);
            // The Query queue and its count read the few Cases with an open query.
            entity.HasIndex(item => item.HasOpenQuery).HasFilter("[HasOpenQuery] = 1");
            entity.HasOne(item => item.Case).WithOne().HasForeignKey<CaseWorkflowEntity>(item => item.CaseId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(item => item.ReplacementCase).WithMany().HasForeignKey(item => item.ReplacementCaseId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(item => item.OriginalCase).WithMany().HasForeignKey(item => item.OriginalCaseId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(item => item.ReportApproval).WithMany().HasForeignKey(item => item.ReportApprovalId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(item => item.ReportSentEvidence).WithMany().HasForeignKey(item => item.ReportSentEvidenceId).OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<CaseQueryEntity>(entity =>
        {
            entity.ToTable("CaseQueries", table =>
            {
                table.HasCheckConstraint("CK_CaseQueries_Source", "[Source] IN ('Mail', 'Staff')");
                table.HasCheckConstraint(
                    "CK_CaseQueries_SourceShape",
                    "([Source] = 'Mail' AND [IntakeReceiptId] IS NOT NULL AND [Channel] IS NULL AND [Details] IS NULL) OR ([Source] = 'Staff' AND [IntakeReceiptId] IS NULL AND [Channel] IS NOT NULL)");
                table.HasCheckConstraint(
                    "CK_CaseQueries_Channel",
                    "[Channel] IS NULL OR [Channel] IN ('Email', 'Phone', 'WhatsApp', 'Other')");
                table.HasCheckConstraint(
                    "CK_CaseQueries_Closure",
                    "([ClosedAs] IS NULL AND [ClosedAtUtc] IS NULL AND [ClosedByKind] IS NULL AND [ClosedBySubjectId] IS NULL AND [ResolvedByMailOperationId] IS NULL) OR ([ClosedAs] IN ('Resolved', 'Withdrawn') AND [ClosedAtUtc] IS NOT NULL AND [ClosedByKind] IS NOT NULL AND [ClosedBySubjectId] IS NOT NULL)");
            });
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Source).HasMaxLength(20).IsRequired();
            entity.Property(item => item.Channel).HasMaxLength(20);
            entity.Property(item => item.RaisedByKind).HasMaxLength(40).IsRequired();
            entity.Property(item => item.RaisedBySubjectId).HasMaxLength(200).IsRequired();
            entity.Property(item => item.RaisedOperationKey).HasMaxLength(100).IsRequired();
            entity.Property(item => item.ClosedAs).HasMaxLength(20);
            entity.Property(item => item.ClosedByKind).HasMaxLength(40);
            entity.Property(item => item.ClosedBySubjectId).HasMaxLength(200);
            entity.HasIndex(item => new { item.CaseId, item.RaisedAtUtc });
            // One open query per tagged message on a Case; a withdrawn or
            // resolved one may be raised again by a later tag.
            entity.HasIndex(item => new { item.CaseId, item.IntakeReceiptId })
                .IsUnique()
                .HasFilter("[ClosedAtUtc] IS NULL AND [IntakeReceiptId] IS NOT NULL");
            // Open queries are the Work Centre's Query rows and the Case's open-query mark.
            entity.HasIndex(item => new { item.AssigneeStaffId, item.RaisedAtUtc })
                .HasFilter("[ClosedAtUtc] IS NULL");
            entity.HasOne(item => item.Workflow).WithMany().HasForeignKey(item => item.CaseId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<IntakeReceiptEntity>().WithMany().HasForeignKey(item => item.IntakeReceiptId).OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<CaseAlertEntity>(entity =>
        {
            entity.ToTable("CaseAlerts", table =>
            {
                table.HasCheckConstraint(
                    "CK_CaseAlerts_Cancellation",
                    "([CancelledByStaffId] IS NULL AND [CancelledAtUtc] IS NULL) OR ([CancelledByStaffId] IS NOT NULL AND [CancelledAtUtc] IS NOT NULL)");
                table.HasCheckConstraint("CK_CaseAlerts_RaisedBy", RaisedOrPinnedByOne("RaisedBy"));
            });
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Text).HasMaxLength(RaiseCaseAlert.MaximumLength).IsRequired();
            entity.HasIndex(item => new { item.CaseId, item.RaisedAtUtc });
            entity.HasOne<CaseWorkflowEntity>().WithMany().HasForeignKey(item => item.CaseId).OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<CaseAlertAcknowledgementEntity>(entity =>
        {
            entity.ToTable("CaseAlertAcknowledgements");
            entity.HasKey(item => new { item.AlertId, item.StaffId });
            entity.HasOne<CaseAlertEntity>().WithMany().HasForeignKey(item => item.AlertId).OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<CaseNotePinEntity>(entity =>
        {
            entity.ToTable("CaseNotePins", table =>
                table.HasCheckConstraint("CK_CaseNotePins_PinnedBy", RaisedOrPinnedByOne("PinnedBy")));
            entity.HasKey(item => item.NoteId);
            entity.HasIndex(item => new { item.CaseId, item.PinnedAtUtc });
            entity.HasOne<CaseWorkflowEventEntity>().WithOne().HasForeignKey<CaseNotePinEntity>(item => item.NoteId).OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<CaseWorkflowEventEntity>(entity =>
        {
            entity.ToTable("CaseWorkflowEvents");
            entity.HasKey(item => item.Id);
            entity.Property(item => item.EventType).HasMaxLength(100).IsRequired();
            entity.Property(item => item.OperationKey).HasMaxLength(100).IsRequired();
            entity.Property(item => item.RequestHash).HasMaxLength(64).IsFixedLength().IsRequired();
            entity.Property(item => item.ActorKind).HasMaxLength(40).IsRequired();
            entity.Property(item => item.ActorSubjectId).HasMaxLength(200).IsRequired();
            entity.Property(item => item.ActorRolesJson).HasMaxLength(500).IsRequired();
            entity.Property(item => item.Reason).HasMaxLength(AddCaseNote.MaximumLength);
            entity.Property(item => item.ViaConnector).HasDefaultValue(false);
            entity.HasIndex(item => new { item.CaseId, item.OperationKey }).IsUnique();
            // The Work Centre's Activity figures read sends to Engineer and
            // completions by event type and time from this index alone.
            entity.HasIndex(item => new { item.EventType, item.OccurredAtUtc })
                .IncludeProperties(item => new { item.CaseId });
            // The Case's paged history reads newest first by this key.
            entity.HasIndex(item => new { item.CaseId, item.OccurredAtUtc, item.Id })
                .IsDescending(false, true, true);
            // A report or estimate-document preview, a report download, an
            // edit lease taken over from a colleague, a market research
            // result filed while the Case is being edited, or a correspondence
            // send the Sent poll observed is Case history rather than a Case
            // mutation, so it carries no fresh version and is exempted here
            // exactly as operator_note and case_guidance_applied are. So is
            // what the two sent-mail tidies moved to Deleted Items or could
            // not, market research submitted from Pegasus Desktop, and the
            // Case alert and note pin acts.
            entity.HasIndex(item => new { item.CaseId, item.AfterVersion }).IsUnique()
                .HasFilter(
                    "[EventType] <> 'operator_note' AND [EventType] <> 'case_guidance_applied' "
                    + "AND [EventType] <> 'case_report_draft_previewed' AND [EventType] <> 'case_report_artifact_downloaded' "
                    + "AND [EventType] <> 'case_estimate_document_previewed' AND [EventType] <> 'edit_lease_taken_over' AND [EventType] <> 'market_research_attached' "
                    + "AND [EventType] <> 'correspondence_sent' "
                    + "AND [EventType] <> 'instruction_moved_to_deleted_items' AND [EventType] <> 'instruction_move_failed' "
                    + "AND [EventType] <> 'correspondence_moved_to_deleted_items' AND [EventType] <> 'correspondence_move_failed' "
                    + "AND [EventType] <> 'market_research_submitted' "
                    + "AND [EventType] <> 'case_alert_raised' AND [EventType] <> 'case_alert_acknowledged' "
                    + "AND [EventType] <> 'case_alert_cancelled' AND [EventType] <> 'note_pinned' AND [EventType] <> 'note_unpinned'");
            entity.HasOne(item => item.Workflow).WithMany().HasForeignKey(item => item.CaseId).OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<CaseEditLeaseOperationEntity>(entity =>
        {
            entity.ToTable(
                "CaseEditLeaseOperations",
                table => table.HasCheckConstraint(
                    "CK_CaseEditLeaseOperations_ResultVersion",
                    "[ResultVersion] >= 0"));
            entity.HasKey(item => new { item.CaseId, item.OperationKey });
            entity.Property(item => item.OperationKey).HasMaxLength(100).IsRequired();
            entity.Property(item => item.OperationKind).HasMaxLength(40).IsRequired();
            entity.Property(item => item.ResultTokenHash).HasMaxLength(64).IsFixedLength();
            entity.Property(item => item.RequestHash).HasMaxLength(64).IsFixedLength().IsRequired();
            entity.Property(item => item.ActorKind).HasMaxLength(40).IsRequired();
            entity.Property(item => item.ActorSubjectId).HasMaxLength(200).IsRequired();
            entity.Property(item => item.ActorRolesJson).HasMaxLength(500).IsRequired();
            entity.HasOne(item => item.Workflow)
                .WithMany()
                .HasForeignKey(item => item.CaseId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<CaseReportApprovalEntity>(entity =>
        {
            entity.ToTable("CaseReportApprovals");
            entity.HasKey(item => item.Id);
            entity.Property(item => item.ArtifactIdentity).HasMaxLength(200).IsRequired();
            entity.Property(item => item.ArtifactSha256).HasMaxLength(64).IsFixedLength().IsRequired();
            entity.Property(item => item.ApprovedByKind).HasMaxLength(40).IsRequired();
            entity.Property(item => item.ApprovedBySubjectId).HasMaxLength(200).IsRequired();
            entity.Property(item => item.ApprovedByRolesJson).HasMaxLength(500).IsRequired();
            entity.HasIndex(item => new { item.CaseId, item.ArtifactIdentity, item.ArtifactSha256 }).IsUnique();
            entity.HasOne<CaseEntity>().WithMany().HasForeignKey(item => item.CaseId).OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<CaseReportSentEvidenceEntity>(entity =>
        {
            entity.ToTable("CaseReportSentEvidence");
            entity.HasKey(item => item.Id);
            entity.Property(item => item.MailboxIdentity).HasMaxLength(320).IsRequired();
            entity.Property(item => item.SentFolderIdentity).HasMaxLength(200).IsRequired();
            entity.Property(item => item.ImmutableItemIdentity).HasMaxLength(500).IsRequired();
            entity.Property(item => item.InternetMessageIdentity).HasMaxLength(500).IsRequired();
            entity.Property(item => item.ConversationIdentity).HasMaxLength(500).IsRequired();
            entity.Property(item => item.ReplyChainIdentity).HasMaxLength(500).IsRequired();
            entity.Property(item => item.SourceOccurrenceIdentity).HasMaxLength(200).IsRequired();
            entity.Property(item => item.SourceSha256).HasMaxLength(64).IsFixedLength().IsRequired();
            entity.Property(item => item.MimeSha256).HasMaxLength(64).IsFixedLength().IsRequired();
            entity.Property(item => item.DiscoveredByKind).HasMaxLength(40).IsRequired();
            entity.Property(item => item.DiscoveredBySubjectId).HasMaxLength(200).IsRequired();
            entity.Property(item => item.RetentionOperationKey).HasMaxLength(100).IsRequired();
            entity.Property(item => item.RetentionRequestHash).HasMaxLength(64).IsFixedLength().IsRequired();
            entity.Property(item => item.LinkedByKind).HasMaxLength(40);
            entity.Property(item => item.LinkedBySubjectId).HasMaxLength(200);
            entity.Property(item => item.LinkedByRolesJson).HasMaxLength(500);
            entity.HasIndex(item => item.RetentionOperationKey).IsUnique();
            // The mail-association evidence recheck runs inside a serializable
            // transaction and reads this Message-ID, so it seeks rather than
            // taking range locks over the whole table.
            entity.HasIndex(item => item.InternetMessageIdentity);
            entity.HasIndex(item => new { item.MailboxIdentity, item.ImmutableItemIdentity }).IsUnique();
            entity.HasIndex(item => new { item.DiscoveredAtUtc, item.Id }).IsDescending(true, false);
            entity.HasOne<CaseEntity>().WithMany().HasForeignKey(item => item.CaseId).OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<CaseDueWorkEntity>(entity =>
        {
            entity.ToTable("CaseDueWork", table =>
            {
                table.HasCheckConstraint("CK_CaseDueWork_Version", "[Version] >= 0");
                table.HasCheckConstraint(
                    "CK_CaseDueWork_NextChaseOrdering",
                    "([NextChaseAtUtc] IS NULL AND [NextChaseAtUtcTicks] IS NULL) OR ([NextChaseAtUtc] IS NOT NULL AND [NextChaseAtUtcTicks] IS NOT NULL)");
            });
            entity.HasKey(item => item.CaseId);
            entity.Property(item => item.MissingMaterialReason).HasMaxLength(500).IsRequired();
            entity.Property(item => item.State).HasMaxLength(40).IsRequired();
            entity.Property(item => item.MostRecentChannel).HasMaxLength(100);
            entity.Property(item => item.MostRecentOutcome).HasMaxLength(500);
            entity.Property(item => item.MostRecentNote).HasMaxLength(1000);
            entity.Property(item => item.Version).IsConcurrencyToken();
            entity.Property(item => item.ConcurrencyToken).IsConcurrencyToken().ValueGeneratedNever();
            entity.HasIndex(item => new { item.State, item.NextChaseAtUtcTicks });
            entity.HasOne(item => item.Workflow).WithOne(item => item.DueWork).HasForeignKey<CaseDueWorkEntity>(item => item.CaseId).OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<CaseManualChaseEntity>(entity =>
        {
            entity.ToTable("CaseManualChases");
            entity.HasKey(item => item.Id);
            entity.Property(item => item.OperationKey).HasMaxLength(100).IsRequired();
            entity.Property(item => item.RequestHash).HasMaxLength(64).IsFixedLength().IsRequired();
            entity.Property(item => item.ActorKind).HasMaxLength(40).IsRequired();
            entity.Property(item => item.ActorSubjectId).HasMaxLength(200).IsRequired();
            entity.Property(item => item.ActorRolesJson).HasMaxLength(500).IsRequired();
            entity.Property(item => item.Channel).HasMaxLength(100).IsRequired();
            entity.Property(item => item.TargetPartyOrAddress).HasMaxLength(500).IsRequired();
            entity.Property(item => item.Outcome).HasMaxLength(500).IsRequired();
            entity.Property(item => item.Note).HasMaxLength(1000);
            entity.HasIndex(item => new { item.CaseId, item.OperationKey }).IsUnique();
            entity.HasOne(item => item.DueWork).WithMany().HasForeignKey(item => item.CaseId).OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<CaseTaskEntity>(entity =>
        {
            entity.ToTable("CaseTasks", table =>
            {
                table.HasCheckConstraint(
                    "CK_CaseTasks_State",
                    "[State] IN ('Open', 'Scheduled', 'Completed', 'Cancelled')");
                table.HasCheckConstraint(
                    "CK_CaseTasks_ScheduledStage",
                    "([ScheduledStage] IS NULL OR [ScheduledStage] IN ('NotReady', 'Review', 'ReportPreparation', 'ReportSent')) AND ([State] <> 'Scheduled' OR [ScheduledStage] IS NOT NULL)");
                table.HasCheckConstraint("CK_CaseTasks_Version", "[Version] >= 0");
                table.HasCheckConstraint("CK_CaseTasks_Description", "[Description] <> ''");
            });
            entity.HasKey(item => item.Id);
            // A task description has no length limit (operator, 6 October 2026).
            entity.Property(item => item.Description).IsRequired();
            entity.Property(item => item.State).HasMaxLength(40).IsRequired();
            entity.Property(item => item.ScheduledStage).HasMaxLength(40);
            entity.Property(item => item.TakesOverNextAction).HasDefaultValue(false);
            entity.Property(item => item.Version).IsConcurrencyToken();
            entity.Property(item => item.ConcurrencyToken).IsConcurrencyToken().ValueGeneratedNever();
            entity.HasIndex(item => new { item.CaseId, item.State });
            entity.HasIndex(item => new { item.AssigneeId, item.State });
            // The Work Centre reads every Open task. The state reaches SQL as a
            // parameter, which a filtered index cannot serve.
            entity.HasIndex(item => item.State);
            entity.HasOne(item => item.Workflow)
                .WithMany()
                .HasForeignKey(item => item.CaseId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<PegasusIdentityUser>()
                .WithMany()
                .HasForeignKey(item => item.AssigneeId)
                .OnDelete(DeleteBehavior.Restrict);
        });
    }

    /// <summary>Exactly one of a member of staff and a Principal's rule did it.</summary>
    internal static string RaisedOrPinnedByOne(string prefix) =>
        $"([{prefix}StaffId] IS NOT NULL AND [{prefix}RuleId] IS NULL) OR ([{prefix}StaffId] IS NULL AND [{prefix}RuleId] IS NOT NULL)";
}
