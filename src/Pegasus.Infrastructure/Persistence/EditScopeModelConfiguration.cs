using Microsoft.EntityFrameworkCore;

namespace Pegasus.Infrastructure.Persistence;

internal static class EditScopeModelConfiguration
{
    public static void Configure(ModelBuilder builder)
    {
        builder.Entity<EditScopeEntity>(entity =>
        {
            entity.ToTable("EditScopes", table =>
            {
                table.HasCheckConstraint("CK_EditScopes_ExpectedVersion", "[ExpectedVersion] >= 0");
                table.HasCheckConstraint("CK_EditScopes_Generation", "[Generation] > 0");
                table.HasCheckConstraint(
                    "CK_EditScopes_EditRequestAnswer",
                    "[EditRequestAnswer] IS NULL OR [EditRequestAnswer] IN ('accepted', 'declined', 'withdrawn')");
                table.HasCheckConstraint(
                    "CK_EditScopes_EditRequestShape",
                    "([EditRequestId] IS NULL AND [EditRequesterKind] IS NULL AND [EditRequester] IS NULL AND [EditRequestHolder] IS NULL AND [EditRequestOperationKey] IS NULL AND [EditRequestedAtUtc] IS NULL AND [EditRequestAnswer] IS NULL) OR ([EditRequestId] IS NOT NULL AND [EditRequesterKind] IS NOT NULL AND [EditRequester] IS NOT NULL AND [EditRequestHolder] IS NOT NULL AND [EditRequestOperationKey] IS NOT NULL AND [EditRequestedAtUtc] IS NOT NULL)");
            });
            entity.HasKey(item => new { item.ScopeKind, item.RecordId });
            entity.Property(item => item.ScopeKind).HasMaxLength(40).IsRequired();
            entity.Property(item => item.HolderKind).HasMaxLength(40).IsRequired();
            entity.Property(item => item.Holder).HasMaxLength(200).IsRequired();
            entity.Property(item => item.TokenHash).HasMaxLength(64).IsFixedLength().IsRequired();
            entity.Property(item => item.Token).HasMaxLength(64).IsFixedLength();
            entity.Property(item => item.ClaimRequestHash).HasMaxLength(64).IsFixedLength();
            entity.Property(item => item.EditRequesterKind).HasMaxLength(40);
            entity.Property(item => item.EditRequester).HasMaxLength(200);
            entity.Property(item => item.EditRequestHolder).HasMaxLength(200);
            entity.Property(item => item.EditRequestOperationKey).HasMaxLength(100);
            entity.Property(item => item.EditRequestAnswer).HasMaxLength(16);
            entity.HasIndex(item => new { item.HolderKind, item.Holder });
            entity.HasIndex(item => item.ExpiresAtUtc);
        });
    }
}
