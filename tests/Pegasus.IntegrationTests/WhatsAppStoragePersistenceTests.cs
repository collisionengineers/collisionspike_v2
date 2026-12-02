using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Pegasus.Core.Identity;
using Pegasus.Core.WhatsApp;
using Pegasus.Core.Workflow;
using Pegasus.Infrastructure;
using Pegasus.Infrastructure.Persistence;

namespace Pegasus.IntegrationTests;

/// <summary>
/// The WhatsApp tables against a real database: the reader's state row, the
/// directory and message rows with their keys and constraints, and the two
/// workflow settings.
/// </summary>
[Trait("Category", "SqlServer")]
public sealed class WhatsAppStoragePersistenceTests
{
    private static readonly DateTimeOffset At = new(2031, 5, 6, 10, 30, 0, TimeSpan.Zero);

    [Fact]
    public async Task TheBridgeStateIsOneRowEveryReportUpdatesAndABatchMovesTheLastBatchTime()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync(
            configureServices: services => services.AddWhatsAppBridgeState());
        await using var scope = database.CreateAsyncScope();
        var states = scope.ServiceProvider.GetRequiredService<IWhatsAppBridgeStates>();
        Assert.Null(await states.GetAsync(CancellationToken.None));

        var healthy = new WhatsAppBridgeHealthReport(
            "OFFICE-PC", true, 41, 12, 0, 0, 0, null, false, At.AddSeconds(-3), 5_000_000_000);
        await states.RecordAsync(healthy, batchAccepted: false, At, CancellationToken.None);
        var first = await states.GetAsync(CancellationToken.None);
        Assert.NotNull(first);
        Assert.Equal(healthy, first.Report);
        Assert.Equal(At, first.LastHeartbeatUtc);
        Assert.Null(first.LastSuccessfulBatchUtc);
        Assert.Null(first.LastFailureCode);

        var faulty = healthy with { WhatsAppProcessRunning = false, DecryptionFailureCount = 2, UnresolvedKeyIdsJson = "[7]" };
        await states.RecordAsync(faulty, batchAccepted: true, At.AddMinutes(1), CancellationToken.None);
        var second = await states.GetAsync(CancellationToken.None);
        Assert.NotNull(second);
        Assert.Equal(faulty, second.Report);
        Assert.Equal(At.AddMinutes(1), second.LastHeartbeatUtc);
        Assert.Equal(At.AddMinutes(1), second.LastSuccessfulBatchUtc);
        Assert.Equal(WhatsAppBridgeHealthPolicy.DecryptFailureCode, second.LastFailureCode);

        // A later heartbeat without a batch keeps the last batch's time.
        await states.RecordAsync(healthy, batchAccepted: false, At.AddMinutes(2), CancellationToken.None);
        var third = await states.GetAsync(CancellationToken.None);
        Assert.NotNull(third);
        Assert.Equal(At.AddMinutes(1), third.LastSuccessfulBatchUtc);
        Assert.Null(third.LastFailureCode);
        Assert.Equal(1, await database.ScalarAsync<int>("SELECT COUNT(*) FROM [WhatsAppBridgeStates]"));
    }

    [Fact]
    public async Task ChatsMembersLinksMessagesAndReceiptsRoundTripWithTheirKeys()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var chatId = Guid.NewGuid();
        var organizationId = Guid.NewGuid();
        var messageId = Guid.NewGuid();
        await using (var context = await database.CreateContextAsync())
        {
            context.Add(new OrganizationEntity { Role = "repairer", Id = organizationId, Name = "WhatsApp storage test", Version = 0 });
            context.Add(Chat(chatId, "120363043077428456@g.us"));
            context.Add(new WhatsAppGroupParticipantEntity
            {
                ChatId = chatId, ParticipantJid = "447700900001@s.whatsapp.net", DisplayName = "Member", IsAdmin = true
            });
            context.Add(new WhatsAppChatContactLinkEntity
            {
                Id = Guid.NewGuid(), ChatId = chatId, OrganizationId = organizationId, State = "Suggested",
                EvidenceKind = "phone", CreatedAtUtc = At, OperationKey = "seed-1"
            });
            context.Add(Message(messageId, chatId, "false_120363043077428456@g.us_3EB0AA", At));
            context.Add(new WhatsAppMessageReceiptEntity
            {
                MessageId = messageId, ReceiverJid = "447700900001@s.whatsapp.net", ReadAtUtc = At.AddSeconds(30)
            });
            context.Add(new WhatsAppIdentityMappingEntity
            {
                LidJid = "1234@lid", PhoneJid = "447700900001@s.whatsapp.net", NormalizedUkPhone = "+447700900001",
                IsAddressBookContact = true, UpdatedAtUtc = At
            });
            await context.SaveChangesAsync();
        }

        await using (var context = await database.CreateContextAsync())
        {
            var message = await context.Set<RetainedWhatsAppMessageEntity>().AsNoTracking().SingleAsync();
            Assert.Equal(messageId, message.Id);
            Assert.Equal("Hello", message.Body);
            Assert.Equal(At, message.TimestampUtc);
            Assert.Equal("Undecided", message.TriageDisposition);
            var link = await context.Set<WhatsAppChatContactLinkEntity>().AsNoTracking().SingleAsync();
            Assert.Equal("Suggested", link.State);
            Assert.Equal(organizationId, link.OrganizationId);
            Assert.Equal(At.AddSeconds(30), (await context.Set<WhatsAppMessageReceiptEntity>().AsNoTracking().SingleAsync()).ReadAtUtc);
            Assert.True((await context.Set<WhatsAppGroupParticipantEntity>().AsNoTracking().SingleAsync()).IsAdmin);
            Assert.Equal("+447700900001", (await context.Set<WhatsAppIdentityMappingEntity>().AsNoTracking().SingleAsync()).NormalizedUkPhone);
        }

        // A receipt goes with its message; nothing else does.
        await using (var context = await database.CreateContextAsync())
        {
            await context.Set<RetainedWhatsAppMessageEntity>().Where(item => item.Id == messageId).ExecuteDeleteAsync();
        }

        Assert.Equal(0, await database.ScalarAsync<int>("SELECT COUNT(*) FROM [WhatsAppMessageReceipts]"));
        Assert.Equal(1, await database.ScalarAsync<int>("SELECT COUNT(*) FROM [WhatsAppChats]"));
    }

    [Fact]
    public async Task AChatJidAndAProviderMessageIdAreUniqueAndComparedByteForByte()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var chatId = Guid.NewGuid();
        await using (var context = await database.CreateContextAsync())
        {
            context.Add(Chat(chatId, "447700900001@s.whatsapp.net"));
            context.Add(Message(Guid.NewGuid(), chatId, "false_447700900001_3EB0abc", At));
            await context.SaveChangesAsync();
        }

        // The same text in other letter case is another id, not a replay.
        await using (var context = await database.CreateContextAsync())
        {
            context.Add(Chat(Guid.NewGuid(), "447700900001@S.WHATSAPP.NET"));
            context.Add(Message(Guid.NewGuid(), chatId, "false_447700900001_3EB0ABC", At));
            await context.SaveChangesAsync();
        }

        await using (var context = await database.CreateContextAsync())
        {
            context.Add(Chat(Guid.NewGuid(), "447700900001@s.whatsapp.net"));
            await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
        }

        await using (var context = await database.CreateContextAsync())
        {
            context.Add(Message(Guid.NewGuid(), chatId, "false_447700900001_3EB0abc", At));
            await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
        }

        Assert.Equal(2, await database.ScalarAsync<int>("SELECT COUNT(*) FROM [WhatsAppChats]"));
        Assert.Equal(2, await database.ScalarAsync<int>("SELECT COUNT(*) FROM [RetainedWhatsAppMessages]"));
    }

    [Fact]
    public async Task AContactLinkHasOneRowPerChatAndContactAndOnlyTheThreeStates()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var chatId = Guid.NewGuid();
        var organizationId = Guid.NewGuid();
        await using (var context = await database.CreateContextAsync())
        {
            context.Add(new OrganizationEntity { Role = "repairer", Id = organizationId, Name = "WhatsApp link test", Version = 0 });
            context.Add(Chat(chatId, "447700900002@s.whatsapp.net"));
            context.Add(Link(chatId, organizationId, "Confirmed", "key-1"));
            await context.SaveChangesAsync();
        }

        await using (var context = await database.CreateContextAsync())
        {
            context.Add(Link(chatId, organizationId, "Dismissed", "key-2"));
            await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
        }

        await using (var context = await database.CreateContextAsync())
        {
            var otherOrganizationId = Guid.NewGuid();
            context.Add(new OrganizationEntity { Role = "claim_source", Id = otherOrganizationId, Name = "WhatsApp link test two", Version = 0 });
            context.Add(Link(chatId, otherOrganizationId, "Maybe", "key-3"));
            await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
        }
    }

    [Fact]
    public async Task TheRetentionSettingDefaultsToFourteenSavesAndRefusesAValueOutsideOneToFourteen()
    {
        await using var database = await LocalDbTestDatabase.CreateAsync();
        var factory = new PooledDbContextFactory<PegasusDbContext>(new DbContextOptionsBuilder<PegasusDbContext>()
            .UseSqlServer(database.ConnectionString).Options);
        var store = new EfWorkflowConfigurationStore(factory, TimeProvider.System, new MemoryCache(new MemoryCacheOptions()));
        var update = new UpdateWorkflowConfiguration(store);
        var actor = ActionActor.Staff(Guid.NewGuid(), [StaffRole.Administrator]);
        var before = await store.GetCurrentAsync(CancellationToken.None);
        Assert.Equal(14, before.WhatsAppRetentionDays);
        Assert.True(before.WhatsAppAutoIngestLinkedChatImages);

        var refused = await Assert.ThrowsAsync<ArgumentException>(() => update.ExecuteAsync(
            new UpdateWorkflowConfigurationRequest(before.PolicyVersion, actor, "retention-high") { WhatsAppRetentionDays = 15 },
            CancellationToken.None));
        Assert.Equal("WhatsApp retention must be between 1 and 14 days.", refused.Message);

        var request = new UpdateWorkflowConfigurationRequest(before.PolicyVersion, actor, "retention-saved")
        {
            WhatsAppRetentionDays = 5,
            WhatsAppAutoIngestLinkedChatImages = false
        };
        var saved = await update.ExecuteAsync(request, CancellationToken.None);
        Assert.Equal(5, saved.WhatsAppRetentionDays);
        Assert.False(saved.WhatsAppAutoIngestLinkedChatImages);
        Assert.Equal(saved, await store.GetCurrentAsync(CancellationToken.None));
        // The same operation replays to the same configuration.
        Assert.Equal(saved, await update.ExecuteAsync(request, CancellationToken.None));

        // The table itself holds the days to a month, whatever Core allows.
        await using var connection = database.CreateConnection();
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE [WorkflowConfigurations] SET [WhatsAppRetentionDays] = 31";
        await Assert.ThrowsAsync<SqlException>(() => command.ExecuteNonQueryAsync());
    }

    private static WhatsAppChatEntity Chat(Guid id, string jid) => new()
    {
        Id = id, ChatJid = jid, DisplayName = "Chat " + jid, UpdatedAtUtc = At
    };

    private static RetainedWhatsAppMessageEntity Message(Guid id, Guid chatId, string providerMessageId, DateTimeOffset at) => new()
    {
        Id = id, ChatId = chatId, ProviderMessageId = providerMessageId, MessageType = "chat", Body = "Hello",
        TimestampUtc = at, TriageDisposition = "Undecided", RetainedAtUtc = at, UpdatedAtUtc = at
    };

    private static WhatsAppChatContactLinkEntity Link(Guid chatId, Guid organizationId, string state, string key) => new()
    {
        Id = Guid.NewGuid(), ChatId = chatId, OrganizationId = organizationId, State = state,
        EvidenceKind = "phone", CreatedAtUtc = At, OperationKey = key
    };
}
