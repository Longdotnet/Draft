using Microsoft.EntityFrameworkCore;
using VolleyDraft.Api.Models;

namespace VolleyDraft.Api.Data;

public sealed partial class VolleyDraftDbContext(DbContextOptions<VolleyDraftDbContext> options)
    : DbContext(options)
{
    public DbSet<User> Users => Set<User>();
    public DbSet<MatchSession> MatchSessions => Set<MatchSession>();
    public DbSet<SessionPlayer> SessionPlayers => Set<SessionPlayer>();
    public DbSet<PlayerProfile> PlayerProfiles => Set<PlayerProfile>();
    public DbSet<ZaloConnection> ZaloConnections => Set<ZaloConnection>();
    public DbSet<NpcDotJob> NpcDotJobs => Set<NpcDotJob>();
    public DbSet<PollImport> PollImports => Set<PollImport>();
    public DbSet<ZaloGroupMessage> ZaloGroupMessages => Set<ZaloGroupMessage>();
    public DbSet<ZaloBotLearnedRule> ZaloBotLearnedRules => Set<ZaloBotLearnedRule>();
    public DbSet<ZaloBotConversationState> ZaloBotConversationStates => Set<ZaloBotConversationState>();
    public DbSet<ZaloConversationSummaryContext> ZaloConversationSummaryContexts => Set<ZaloConversationSummaryContext>();
    public DbSet<ZaloBotImageAsset> ZaloBotImageAssets => Set<ZaloBotImageAsset>();
    public DbSet<ZaloMemberPhotoAssignment> ZaloMemberPhotoAssignments => Set<ZaloMemberPhotoAssignment>();
    public DbSet<Team> Teams => Set<Team>();
    public DbSet<DraftSlot> DraftSlots => Set<DraftSlot>();
    public DbSet<DraftSlotPlayer> DraftSlotPlayers => Set<DraftSlotPlayer>();
    public DbSet<DraftRound> DraftRounds => Set<DraftRound>();
    public DbSet<BlindBag> BlindBags => Set<BlindBag>();
    public DbSet<DraftTurn> DraftTurns => Set<DraftTurn>();
    public DbSet<TeamPreferenceGroup> TeamPreferenceGroups => Set<TeamPreferenceGroup>();
    public DbSet<TeamPreferenceGroupPlayer> TeamPreferenceGroupPlayers => Set<TeamPreferenceGroupPlayer>();
    public DbSet<TeamSeparationConstraint> TeamSeparationConstraints => Set<TeamSeparationConstraint>();
    public DbSet<ZaloReminderSchedule> ZaloReminderSchedules => Set<ZaloReminderSchedule>();
    public DbSet<SessionWaitlistEntry> SessionWaitlistEntries => Set<SessionWaitlistEntry>();
    public DbSet<ZaloBotActionHistory> ZaloBotActionHistory => Set<ZaloBotActionHistory>();
    public DbSet<ZaloGroupMember> ZaloGroupMembers => Set<ZaloGroupMember>();
    public DbSet<ZaloGroupMembershipPeriod> ZaloGroupMembershipPeriods => Set<ZaloGroupMembershipPeriod>();
    public DbSet<ZaloMembershipCoverage> ZaloMembershipCoverages => Set<ZaloMembershipCoverage>();
    public DbSet<ZaloPollSnapshot> ZaloPollSnapshots => Set<ZaloPollSnapshot>();
    public DbSet<ZaloPollOptionSnapshot> ZaloPollOptionSnapshots => Set<ZaloPollOptionSnapshot>();
    public DbSet<ZaloPollVoteActivity> ZaloPollVoteActivities => Set<ZaloPollVoteActivity>();
    public DbSet<ZaloActivityBackfillJob> ZaloActivityBackfillJobs => Set<ZaloActivityBackfillJob>();
    public DbSet<ZaloScheduledDraftPolicy> ZaloScheduledDraftPolicies => Set<ZaloScheduledDraftPolicy>();
    public DbSet<ZaloScheduledDraftDecision> ZaloScheduledDraftDecisions => Set<ZaloScheduledDraftDecision>();
    public DbSet<ZaloScheduledDraftRun> ZaloScheduledDraftRuns => Set<ZaloScheduledDraftRun>();
    public DbSet<MatchSettlement> MatchSettlements => Set<MatchSettlement>();
    public DbSet<SettlementEntry> SettlementEntries => Set<SettlementEntry>();
    public DbSet<SettlementMessage> SettlementMessages => Set<SettlementMessage>();
    public DbSet<GroupFundTransaction> GroupFundTransactions => Set<GroupFundTransaction>();
    public DbSet<SettlementAccessChallenge> SettlementAccessChallenges => Set<SettlementAccessChallenge>();
    public DbSet<SettlementAccessSession> SettlementAccessSessions => Set<SettlementAccessSession>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<NpcDotJob>(entity =>
        {
            entity.HasKey(job => job.Id);
            entity.HasIndex(job => new { job.Status, job.NextAt });
        });
        modelBuilder.Entity<User>(entity =>
        {
            entity.HasIndex(user => user.Email).IsUnique();
            entity.Property(user => user.DisplayName).HasMaxLength(120);
            entity.Property(user => user.Email).HasMaxLength(240);
            entity.Property(user => user.PasswordHash).HasMaxLength(512);
        });

        modelBuilder.Entity<MatchSession>(entity =>
        {
            entity.Property(session => session.Name).HasMaxLength(160);
            entity.Property(session => session.ZaloGroupId).HasMaxLength(80);
            entity.Property(session => session.ZaloGroupName).HasMaxLength(160);
            entity.Property(session => session.ZaloGroupAvatarUrl).HasMaxLength(2048);
            entity.Property(session => session.Location).HasMaxLength(500);
            entity.Property(session => session.ParkingInstructions).HasMaxLength(1000);
            entity.Property(session => session.LocationImageUrl).HasMaxLength(2048);
            entity.Property(session => session.PaymentInstructions).HasMaxLength(1000);
            entity.Property(session => session.PaymentQrImageUrl).HasMaxLength(2048);
            entity.Property(session => session.BotCustomInstructions).HasMaxLength(2000);
            entity.Property(session => session.BotOperatorZaloUserIdsJson).HasMaxLength(4000);
            entity.Property(session => session.BotActionLeaseToken).HasMaxLength(80);
            entity.Property(session => session.BotActionLeaseName).HasMaxLength(80);
            entity.Property(session => session.ReminderLeaseToken).HasMaxLength(80);
            entity.Property(session => session.LastReminderError).HasMaxLength(1000);
            entity.Property(session => session.Status).HasConversion<string>();
            entity.HasOne(session => session.AdminUser)
                .WithMany(user => user.AdminSessions)
                .HasForeignKey(session => session.AdminUserId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(session => session.ZaloConnection)
                .WithMany(connection => connection.MatchSessions)
                .HasForeignKey(session => session.ZaloConnectionId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<PlayerProfile>(entity =>
        {
            entity.Property(profile => profile.ZaloUserId).HasMaxLength(100);
            entity.Property(profile => profile.DisplayName).HasMaxLength(160);
            entity.Property(profile => profile.AvatarUrl).HasMaxLength(2048);
            entity.Property(profile => profile.Gender).HasConversion<string>();
            entity.Property(profile => profile.DefaultRole).HasConversion<string>();
            entity.Property(profile => profile.DefaultLevel).HasConversion<string>();
            entity.HasIndex(profile => profile.ZaloUserId).IsUnique();
        });

        modelBuilder.Entity<ZaloConnection>(entity =>
        {
            entity.Property(connection => connection.AccountZaloId).HasMaxLength(100);
            entity.Property(connection => connection.DisplayName).HasMaxLength(160);
            entity.Property(connection => connection.AvatarUrl).HasMaxLength(2048);
            entity.Property(connection => connection.Status).HasConversion<string>();
            if (Database.IsSqlite())
            {
                // SQLite cannot translate ORDER BY over DateTimeOffset. Keep the
                // database TEXT representation but expose a UTC DateTime provider
                // value so legacy queries and PostgreSQL-parity tests can order it.
                entity.Property(connection => connection.UpdatedAt).HasConversion(
                    value => value.UtcDateTime,
                    value => new DateTimeOffset(DateTime.SpecifyKind(value, DateTimeKind.Utc)));
            }
            entity.HasIndex(connection => new { connection.AdminUserId, connection.AccountZaloId }).IsUnique();
            entity.HasOne(connection => connection.AdminUser)
                .WithMany(user => user.ZaloConnections)
                .HasForeignKey(connection => connection.AdminUserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<PollImport>(entity =>
        {
            entity.Property(import => import.ZaloGroupId).HasMaxLength(100);
            entity.Property(import => import.PollId).HasMaxLength(100);
            entity.Property(import => import.PollQuestion).HasMaxLength(500);
            entity.HasIndex(import => new { import.SessionId, import.PollId });
            entity.HasOne(import => import.Session)
                .WithMany(session => session.PollImports)
                .HasForeignKey(import => import.SessionId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(import => import.ImportedByUser)
                .WithMany()
                .HasForeignKey(import => import.ImportedByUserId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<ZaloGroupMessage>(entity =>
        {
            entity.Property(message => message.GroupId).HasMaxLength(100);
            entity.Property(message => message.MessageId).HasMaxLength(160);
            entity.Property(message => message.SenderId).HasMaxLength(100);
            entity.Property(message => message.SenderName).HasMaxLength(160);
            entity.Property(message => message.Content).HasMaxLength(4000);
            entity.Property(message => message.MessageType).HasMaxLength(80);
            entity.Property(message => message.ObservationSource).HasMaxLength(40);
            entity.Property(message => message.ProcessingToken).HasMaxLength(80);
            entity.Property(message => message.SelectedIntent).HasMaxLength(80);
            entity.Property(message => message.ReplyOutcome).HasMaxLength(80);
            if (Database.IsSqlite())
            {
                // ProcessingStartedAt is lease metadata. SQLite cannot compare
                // nullable DateTimeOffset values inside ExecuteUpdate predicates,
                // so use a UTC DateTime provider value while preserving the model API.
                entity.Property(message => message.ProcessingStartedAt).HasConversion(
                    value => value.HasValue ? value.Value.UtcDateTime : (DateTime?)null,
                    value => value.HasValue
                        ? new DateTimeOffset(DateTime.SpecifyKind(value.Value, DateTimeKind.Utc))
                        : (DateTimeOffset?)null);
            }
            entity.HasIndex(message => new { message.ZaloConnectionId, message.MessageId }).IsUnique();
            entity.HasIndex(message => new { message.ZaloConnectionId, message.GroupId, message.SentAt });
            entity.HasIndex(message => new { message.ZaloConnectionId, message.GroupId, message.SenderId, message.SentAt });
            entity.HasOne(message => message.ZaloConnection)
                .WithMany(connection => connection.GroupMessages)
                .HasForeignKey(message => message.ZaloConnectionId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ZaloGroupMember>(entity =>
        {
            entity.Property(member => member.GroupId).HasMaxLength(100);
            entity.Property(member => member.ZaloUserId).HasMaxLength(100);
            entity.Property(member => member.DisplayName).HasMaxLength(160);
            entity.Property(member => member.AvatarUrl).HasMaxLength(2048);
            entity.HasIndex(member => new { member.ZaloConnectionId, member.GroupId, member.ZaloUserId }).IsUnique();
            entity.HasIndex(member => new { member.ZaloConnectionId, member.GroupId, member.IsCurrentMember });
            entity.HasOne(member => member.ZaloConnection)
                .WithMany(connection => connection.GroupMembers)
                .HasForeignKey(member => member.ZaloConnectionId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ZaloGroupMembershipPeriod>(entity =>
        {
            entity.Property(period => period.GroupId).HasMaxLength(100);
            entity.Property(period => period.ZaloUserId).HasMaxLength(100);
            entity.Property(period => period.EvidenceKind).HasConversion<string>();
            entity.Property(period => period.SourceEventId).HasMaxLength(200);
            entity.HasIndex(period => new { period.ZaloConnectionId, period.GroupId, period.ZaloUserId, period.IsCurrentPeriod });
            entity.HasIndex(period => new { period.ZaloConnectionId, period.GroupId, period.ZaloUserId })
                .IsUnique()
                .HasFilter("\"IsCurrentPeriod\"")
                .HasDatabaseName("IX_ZaloMembershipPeriods_OneCurrent");
            entity.HasIndex(period => new { period.ZaloConnectionId, period.GroupId, period.JoinedAt });
            entity.HasIndex(period => new { period.ZaloConnectionId, period.GroupId, period.SourceEventId }).IsUnique();
            entity.HasOne(period => period.ZaloConnection)
                .WithMany()
                .HasForeignKey(period => period.ZaloConnectionId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ZaloMembershipCoverage>(entity =>
        {
            entity.Property(coverage => coverage.GroupId).HasMaxLength(100);
            entity.Property(coverage => coverage.Source).HasMaxLength(80);
            entity.HasIndex(coverage => new { coverage.ZaloConnectionId, coverage.GroupId }).IsUnique();
            entity.HasOne(coverage => coverage.ZaloConnection)
                .WithMany()
                .HasForeignKey(coverage => coverage.ZaloConnectionId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ZaloPollSnapshot>(entity =>
        {
            entity.Property(poll => poll.GroupId).HasMaxLength(100);
            entity.Property(poll => poll.PollId).HasMaxLength(100);
            entity.Property(poll => poll.Question).HasMaxLength(1000);
            entity.Property(poll => poll.CreatorZaloUserId).HasMaxLength(100);
            entity.Property(poll => poll.ExclusionReason).HasMaxLength(500);
            entity.HasIndex(poll => new { poll.ZaloConnectionId, poll.GroupId, poll.PollId }).IsUnique();
            entity.HasIndex(poll => new { poll.ZaloConnectionId, poll.GroupId, poll.CreatedAtFromZalo });
            entity.HasOne(poll => poll.ZaloConnection)
                .WithMany(connection => connection.PollSnapshots)
                .HasForeignKey(poll => poll.ZaloConnectionId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ZaloPollOptionSnapshot>(entity =>
        {
            entity.Property(option => option.ZaloOptionId).HasMaxLength(100);
            entity.Property(option => option.Content).HasMaxLength(1000);
            entity.HasIndex(option => new { option.PollSnapshotId, option.ZaloOptionId }).IsUnique();
            entity.HasOne(option => option.PollSnapshot)
                .WithMany(poll => poll.Options)
                .HasForeignKey(option => option.PollSnapshotId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ZaloPollVoteActivity>(entity =>
        {
            entity.Property(vote => vote.ZaloUserId).HasMaxLength(100);
            entity.HasIndex(vote => new { vote.PollOptionSnapshotId, vote.ZaloUserId }).IsUnique();
            entity.HasIndex(vote => new { vote.PollSnapshotId, vote.ZaloUserId, vote.IsCurrentlySelected });
            entity.HasOne(vote => vote.PollSnapshot)
                .WithMany()
                .HasForeignKey(vote => vote.PollSnapshotId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(vote => vote.PollOptionSnapshot)
                .WithMany(option => option.Votes)
                .HasForeignKey(vote => vote.PollOptionSnapshotId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ZaloActivityBackfillJob>(entity =>
        {
            entity.Property(job => job.GroupId).HasMaxLength(100);
            entity.Property(job => job.Stage).HasConversion<string>();
            entity.Property(job => job.Status).HasConversion<string>();
            entity.Property(job => job.MessageHistoryCapability).HasConversion<string>();
            entity.Property(job => job.BoardCursor).HasMaxLength(500);
            entity.Property(job => job.MessageCursor).HasMaxLength(500);
            entity.Property(job => job.LastBoardPageFingerprint).HasMaxLength(128);
            entity.Property(job => job.LastErrorSummary).HasMaxLength(2000);
            entity.Property(job => job.LeaseToken).HasMaxLength(80);
            entity.HasIndex(job => new { job.ZaloConnectionId, job.GroupId }).IsUnique();
            entity.HasIndex(job => new { job.Status, job.NextAttemptAt });
            entity.HasOne(job => job.ZaloConnection)
                .WithMany(connection => connection.ActivityBackfillJobs)
                .HasForeignKey(job => job.ZaloConnectionId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ZaloScheduledDraftPolicy>(entity =>
        {
            entity.Property(policy => policy.GroupId).HasMaxLength(100);
            entity.Property(policy => policy.TimeZoneId).HasMaxLength(80);
            entity.Property(policy => policy.EnabledByZaloUserId).HasMaxLength(100);
            entity.HasIndex(policy => new { policy.ZaloConnectionId, policy.GroupId }).IsUnique();
            entity.HasOne(policy => policy.ZaloConnection)
                .WithMany()
                .HasForeignKey(policy => policy.ZaloConnectionId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ZaloScheduledDraftDecision>(entity =>
        {
            entity.Property(decision => decision.ChangedByZaloUserId).HasMaxLength(100);
            entity.HasIndex(decision => decision.SessionId).IsUnique();
            entity.HasOne(decision => decision.Session)
                .WithMany()
                .HasForeignKey(decision => decision.SessionId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ZaloScheduledDraftRun>(entity =>
        {
            entity.Property(run => run.State).HasConversion<string>();
            entity.Property(run => run.RosterFingerprint).HasMaxLength(128);
            entity.Property(run => run.LeaseToken).HasMaxLength(80);
            entity.Property(run => run.LastError).HasMaxLength(1000);
            entity.HasIndex(run => run.SessionId).IsUnique();
            entity.HasIndex(run => new { run.State, run.DraftDueAt });
            entity.HasOne(run => run.Session)
                .WithMany()
                .HasForeignKey(run => run.SessionId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ZaloBotLearnedRule>(entity =>
        {
            entity.Property(rule => rule.GroupId).HasMaxLength(100);
            entity.Property(rule => rule.Trigger).HasMaxLength(500);
            entity.Property(rule => rule.NormalizedTrigger).HasMaxLength(500);
            entity.Property(rule => rule.Answer).HasMaxLength(4000);
            entity.Property(rule => rule.CreatedBySenderId).HasMaxLength(100);
            entity.Property(rule => rule.CreatedBySenderName).HasMaxLength(160);
            entity.Property(rule => rule.Status).HasConversion<string>();
            entity.Property(rule => rule.Scope).HasMaxLength(40);
            entity.Property(rule => rule.ApprovedByUserId).HasMaxLength(100);
            entity.Property(rule => rule.ReviewNote).HasMaxLength(500);
            entity.HasIndex(rule => new { rule.ZaloConnectionId, rule.GroupId, rule.NormalizedTrigger }).IsUnique();
            entity.HasOne(rule => rule.ZaloConnection)
                .WithMany()
                .HasForeignKey(rule => rule.ZaloConnectionId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ZaloBotConversationState>(entity =>
        {
            entity.Property(state => state.GroupId).HasMaxLength(100);
            entity.Property(state => state.SenderZaloUserId).HasMaxLength(100);
            entity.Property(state => state.PendingIntent).HasMaxLength(80);
            entity.Property(state => state.PendingPayloadJson).HasMaxLength(8000);
            entity.Property(state => state.PreviousCommand).HasMaxLength(80);
            entity.HasIndex(state => new { state.ZaloConnectionId, state.GroupId, state.SenderZaloUserId }).IsUnique();
            entity.HasIndex(state => state.ExpiresAt);
            entity.HasOne(state => state.ZaloConnection)
                .WithMany()
                .HasForeignKey(state => state.ZaloConnectionId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ZaloConversationSummaryContext>(entity =>
        {
            entity.Property(state => state.GroupId).HasMaxLength(100);
            entity.Property(state => state.RequesterZaloUserId).HasMaxLength(100);
            entity.Property(state => state.ScopeKind).HasMaxLength(40);
            entity.Property(state => state.TargetZaloUserId).HasMaxLength(100);
            entity.Property(state => state.SummaryJson).HasMaxLength(32000);
            entity.HasIndex(state => new { state.ZaloConnectionId, state.GroupId, state.RequesterZaloUserId }).IsUnique();
            entity.HasIndex(state => state.ExpiresAt);
            entity.HasOne(state => state.ZaloConnection)
                .WithMany()
                .HasForeignKey(state => state.ZaloConnectionId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ZaloBotImageAsset>(entity =>
        {
            entity.Property(asset => asset.FileName).HasMaxLength(160);
            entity.Property(asset => asset.ContentType).HasMaxLength(80);
            entity.HasIndex(asset => new { asset.AdminUserId, asset.CreatedAt });
            entity.HasOne(asset => asset.AdminUser)
                .WithMany()
                .HasForeignKey(asset => asset.AdminUserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ZaloMemberPhotoAssignment>(entity =>
        {
            entity.Property(assignment => assignment.GroupId).HasMaxLength(100);
            entity.Property(assignment => assignment.ZaloUserId).HasMaxLength(100);
            entity.HasIndex(assignment => new { assignment.ZaloConnectionId, assignment.GroupId, assignment.ZaloUserId }).IsUnique();
            entity.HasOne(assignment => assignment.ZaloConnection)
                .WithMany()
                .HasForeignKey(assignment => assignment.ZaloConnectionId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(assignment => assignment.ImageAsset)
                .WithMany()
                .HasForeignKey(assignment => assignment.ZaloBotImageAssetId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ZaloReminderSchedule>(entity =>
        {
            entity.Property(schedule => schedule.CreatedBySenderId).HasMaxLength(100);
            entity.Property(schedule => schedule.CreatedBySenderName).HasMaxLength(160);
            entity.Property(schedule => schedule.Message).HasMaxLength(2000);
            entity.Property(schedule => schedule.Audience).HasConversion<string>();
            entity.Property(schedule => schedule.LeaseToken).HasMaxLength(80);
            entity.Property(schedule => schedule.LastError).HasMaxLength(1000);
            entity.HasIndex(schedule => new { schedule.Enabled, schedule.NextRunAt });
            entity.HasIndex(schedule => schedule.SessionId);
            entity.HasOne(schedule => schedule.Session)
                .WithMany(session => session.ReminderSchedules)
                .HasForeignKey(schedule => schedule.SessionId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<SessionWaitlistEntry>(entity =>
        {
            entity.Property(entry => entry.ZaloUserId).HasMaxLength(100);
            entity.Property(entry => entry.DisplayName).HasMaxLength(160);
            entity.Property(entry => entry.Status).HasConversion<string>();
            entity.HasIndex(entry => new { entry.SessionId, entry.ZaloUserId }).IsUnique();
            entity.HasIndex(entry => new { entry.SessionId, entry.Status, entry.CreatedAt });
            entity.HasIndex(entry => entry.InviteExpiresAt);
            entity.HasOne(entry => entry.Session)
                .WithMany(session => session.WaitlistEntries)
                .HasForeignKey(entry => entry.SessionId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(entry => entry.SessionPlayer)
                .WithMany()
                .HasForeignKey(entry => entry.SessionPlayerId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<ZaloBotActionHistory>(entity =>
        {
            entity.Property(action => action.ActorZaloUserId).HasMaxLength(100);
            entity.Property(action => action.ActorName).HasMaxLength(160);
            entity.Property(action => action.ActionType).HasMaxLength(80);
            entity.Property(action => action.Summary).HasMaxLength(1000);
            entity.Property(action => action.BeforeHash).HasMaxLength(64);
            entity.Property(action => action.AfterHash).HasMaxLength(64);
            entity.Property(action => action.UndoneByZaloUserId).HasMaxLength(100);
            entity.Property(action => action.UndoFailure).HasMaxLength(1000);
            entity.HasIndex(action => new { action.SessionId, action.CreatedAt });
            entity.HasIndex(action => new { action.SessionId, action.IsUndoable, action.UndoneAt });
            entity.HasOne(action => action.Session)
                .WithMany(session => session.BotActionHistory)
                .HasForeignKey(action => action.SessionId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<MatchSettlement>(entity =>
        {
            entity.Property(settlement => settlement.AmountPerFullSlot).HasPrecision(18, 2);
            entity.Property(settlement => settlement.TotalDueOverride).HasPrecision(18, 2);
            entity.HasIndex(settlement => settlement.SessionId).IsUnique();
            entity.HasOne(settlement => settlement.Session)
                .WithMany()
                .HasForeignKey(settlement => settlement.SessionId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.ToTable("MatchSettlements", table =>
                table.HasCheckConstraint(
                    "CK_MatchSettlements_AmountPerFullSlot",
                    "\"AmountPerFullSlot\" > 0"));
        });

        modelBuilder.Entity<SettlementEntry>(entity =>
        {
            entity.Property(entry => entry.DisplayNameSnapshot).HasMaxLength(160);
            entity.Property(entry => entry.ZaloUserIdSnapshot).HasMaxLength(100);
            entity.Property(entry => entry.SlotFactor).HasPrecision(3, 2);
            entity.Property(entry => entry.ActualPaidAmount).HasPrecision(18, 2);
            entity.Property(entry => entry.PaymentStatus).HasConversion<string>();
            entity.HasIndex(entry => new { entry.SettlementId, entry.SessionPlayerId }).IsUnique();
            entity.HasOne(entry => entry.Settlement)
                .WithMany(settlement => settlement.Entries)
                .HasForeignKey(entry => entry.SettlementId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(entry => entry.SessionPlayer)
                .WithMany()
                .HasForeignKey(entry => entry.SessionPlayerId)
                .OnDelete(DeleteBehavior.SetNull);
            entity.ToTable("SettlementEntries", table =>
            {
                table.HasCheckConstraint(
                    "CK_SettlementEntries_SlotFactor",
                    "\"SlotFactor\" IN (1.0, 0.5)");
                table.HasCheckConstraint(
                    "CK_SettlementEntries_PaymentStatus",
                    "\"PaymentStatus\" IN ('Paid', 'Unpaid')");
            });
        });

        modelBuilder.Entity<GroupFundTransaction>(entity =>
        {
            entity.Property(transaction => transaction.ZaloConnectionId).HasMaxLength(100);
            entity.Property(transaction => transaction.GroupId).HasMaxLength(100);
            entity.Property(transaction => transaction.SettlementEntryId).HasMaxLength(100);
            entity.Property(transaction => transaction.DisplayNameSnapshot).HasMaxLength(160);
            entity.Property(transaction => transaction.Kind).HasConversion<string>();
            entity.Property(transaction => transaction.Amount).HasPrecision(18, 2);
            entity.Property(transaction => transaction.SurplusBefore).HasPrecision(18, 2);
            entity.Property(transaction => transaction.SurplusAfter).HasPrecision(18, 2);
            entity.HasIndex(transaction => new { transaction.ZaloConnectionId, transaction.GroupId, transaction.CreatedAt });
            entity.HasIndex(transaction => new { transaction.SettlementEntryId, transaction.CreatedAt });
            entity.HasOne(transaction => transaction.Settlement)
                .WithMany()
                .HasForeignKey(transaction => transaction.SettlementId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<SettlementMessage>(entity =>
        {
            entity.Property(message => message.ClientRequestId).HasMaxLength(100);
            entity.Property(message => message.ZaloAccountIdSnapshot).HasMaxLength(100);
            entity.Property(message => message.ZaloGroupIdSnapshot).HasMaxLength(100);
            entity.Property(message => message.Kind).HasConversion<string>();
            entity.Property(message => message.Audience).HasConversion<string>();
            entity.Property(message => message.Status).HasConversion<string>();
            entity.Property(message => message.SelectedEntryIdsJson).HasMaxLength(8000);
            entity.Property(message => message.Message).HasMaxLength(4000);
            entity.Property(message => message.PaymentQrImageUrlSnapshot).HasMaxLength(2000);
            entity.Property(message => message.PreparedImageData);
            entity.Property(message => message.LastError).HasMaxLength(1000);
            entity.Property(message => message.LeaseToken).HasMaxLength(80);
            entity.HasIndex(message => new { message.Status, message.DueAt });
            entity.HasIndex(message => message.SettlementId);
            entity.HasIndex(message => new { message.SettlementId, message.ClientRequestId }).IsUnique();
            entity.HasOne(message => message.Settlement)
                .WithMany(settlement => settlement.Messages)
                .HasForeignKey(message => message.SettlementId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<SettlementAccessChallenge>(entity =>
        {
            entity.Property(challenge => challenge.ZaloConnectionId).HasMaxLength(100);
            entity.Property(challenge => challenge.GroupIdSnapshot).HasMaxLength(100);
            entity.Property(challenge => challenge.AccountIdSnapshot).HasMaxLength(100);
            entity.Property(challenge => challenge.RequesterKeyHash).HasMaxLength(64);
            entity.Property(challenge => challenge.CodeHash).HasMaxLength(64);
            entity.Property(challenge => challenge.RedemptionSecretHash).HasMaxLength(64);
            entity.Property(challenge => challenge.Status).HasConversion<string>();
            entity.Property(challenge => challenge.AuthorizedZaloUserId).HasMaxLength(100);
            entity.Property(challenge => challenge.AuthorizedDisplayName).HasMaxLength(160);
            entity.Property(challenge => challenge.DeniedZaloUserId).HasMaxLength(100);
            entity.HasIndex(challenge => challenge.CodeHash).IsUnique();
            entity.HasIndex(challenge => new { challenge.SessionId, challenge.Status, challenge.ExpiresAt });
            entity.HasOne(challenge => challenge.Session)
                .WithMany()
                .HasForeignKey(challenge => challenge.SessionId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(challenge => challenge.ZaloConnection)
                .WithMany()
                .HasForeignKey(challenge => challenge.ZaloConnectionId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<SettlementAccessSession>(entity =>
        {
            entity.Property(access => access.SourceChallengeId).HasMaxLength(100);
            entity.Property(access => access.TokenHash).HasMaxLength(64);
            entity.Property(access => access.ZaloConnectionId).HasMaxLength(100);
            entity.Property(access => access.GroupId).HasMaxLength(100);
            entity.Property(access => access.ZaloUserId).HasMaxLength(100);
            entity.Property(access => access.DisplayName).HasMaxLength(160);
            entity.HasIndex(access => access.SourceChallengeId).IsUnique();
            entity.HasIndex(access => access.TokenHash).IsUnique();
            entity.HasIndex(access => new { access.ZaloConnectionId, access.GroupId, access.ZaloUserId, access.ExpiresAt });
            entity.HasOne(access => access.ZaloConnection)
                .WithMany()
                .HasForeignKey(access => access.ZaloConnectionId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<SessionPlayer>(entity =>
        {
            entity.Property(player => player.DisplayName).HasMaxLength(120);
            entity.Property(player => player.AvatarUrl).HasMaxLength(2048);
            entity.Property(player => player.Role).HasConversion<string>();
            entity.Property(player => player.Level).HasConversion<string>();
            entity.Property(player => player.Gender).HasConversion<string>();
            entity.HasIndex(player => new { player.SessionId, player.UserId });
            entity.HasIndex(player => new { player.SessionId, player.PlayerProfileId }).IsUnique();
            entity.HasOne(player => player.Session)
                .WithMany(session => session.Players)
                .HasForeignKey(player => player.SessionId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(player => player.User)
                .WithMany(user => user.SessionPlayers)
                .HasForeignKey(player => player.UserId)
                .OnDelete(DeleteBehavior.SetNull);
            entity.HasOne(player => player.PlayerProfile)
                .WithMany(profile => profile.SessionPlayers)
                .HasForeignKey(player => player.PlayerProfileId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<Team>(entity =>
        {
            entity.Property(team => team.Name).HasMaxLength(40);
            entity.HasIndex(team => new { team.SessionId, team.Name }).IsUnique();
            entity.HasOne(team => team.Session)
                .WithMany(session => session.Teams)
                .HasForeignKey(team => team.SessionId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(team => team.CaptainSessionPlayer)
                .WithMany()
                .HasForeignKey(team => team.CaptainSessionPlayerId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<DraftSlot>(entity =>
        {
            entity.Property(slot => slot.DisplayName).HasMaxLength(160);
            entity.Property(slot => slot.Type).HasConversion<string>();
            entity.Property(slot => slot.Role).HasConversion<string>();
            entity.Property(slot => slot.Gender).HasConversion<string>();
            entity.HasIndex(slot => new { slot.SessionId, slot.AssignedTeamId });
            entity.HasOne(slot => slot.Session)
                .WithMany(session => session.DraftSlots)
                .HasForeignKey(slot => slot.SessionId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(slot => slot.AssignedTeam)
                .WithMany(team => team.AssignedSlots)
                .HasForeignKey(slot => slot.AssignedTeamId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<DraftSlotPlayer>(entity =>
        {
            entity.HasIndex(slotPlayer => new { slotPlayer.DraftSlotId, slotPlayer.SessionPlayerId })
                .IsUnique();
            entity.HasOne(slotPlayer => slotPlayer.DraftSlot)
                .WithMany(slot => slot.Players)
                .HasForeignKey(slotPlayer => slotPlayer.DraftSlotId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(slotPlayer => slotPlayer.SessionPlayer)
                .WithMany(player => player.DraftSlotPlayers)
                .HasForeignKey(slotPlayer => slotPlayer.SessionPlayerId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<DraftRound>(entity =>
        {
            entity.Property(round => round.Label).HasMaxLength(80);
            entity.Property(round => round.Status).HasConversion<string>();
            entity.HasIndex(round => new { round.SessionId, round.RoundNumber }).IsUnique();
            entity.HasOne(round => round.Session)
                .WithMany(session => session.DraftRounds)
                .HasForeignKey(round => round.SessionId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<BlindBag>(entity =>
        {
            entity.HasIndex(bag => new { bag.RoundId, bag.BagNumber }).IsUnique();
            entity.HasIndex(bag => bag.DraftSlotId).IsUnique();
            entity.HasOne(bag => bag.Session)
                .WithMany(session => session.BlindBags)
                .HasForeignKey(bag => bag.SessionId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(bag => bag.Round)
                .WithMany(round => round.BlindBags)
                .HasForeignKey(bag => bag.RoundId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(bag => bag.DraftSlot)
                .WithOne(slot => slot.BlindBag)
                .HasForeignKey<BlindBag>(bag => bag.DraftSlotId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(bag => bag.PreparedDraftSlot)
                .WithMany()
                .HasForeignKey(bag => bag.PreparedDraftSlotId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(bag => bag.OpenedByUser)
                .WithMany()
                .HasForeignKey(bag => bag.OpenedByUserId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(bag => bag.OpenedForTeam)
                .WithMany()
                .HasForeignKey(bag => bag.OpenedForTeamId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<DraftTurn>(entity =>
        {
            entity.Property(turn => turn.Status).HasConversion<string>();
            var activeTurnFilter = Database.ProviderName?.Contains("Npgsql", StringComparison.OrdinalIgnoreCase) == true
                ? "\"Status\" = 'Active'"
                : "Status = 'Active'";
            entity.HasIndex(turn => new { turn.SessionId, turn.Status })
                .IsUnique()
                .HasFilter(activeTurnFilter);
            entity.HasIndex(turn => new { turn.SessionId, turn.TurnOrder }).IsUnique();
            entity.HasOne(turn => turn.Session)
                .WithMany(session => session.DraftTurns)
                .HasForeignKey(turn => turn.SessionId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(turn => turn.Round)
                .WithMany(round => round.DraftTurns)
                .HasForeignKey(turn => turn.RoundId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(turn => turn.Team)
                .WithMany()
                .HasForeignKey(turn => turn.TeamId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(turn => turn.CaptainSessionPlayer)
                .WithMany()
                .HasForeignKey(turn => turn.CaptainSessionPlayerId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(turn => turn.OpenedBag)
                .WithMany()
                .HasForeignKey(turn => turn.OpenedBagId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<TeamPreferenceGroup>(entity =>
        {
            entity.HasOne(group => group.Session)
                .WithMany(session => session.TeamPreferenceGroups)
                .HasForeignKey(group => group.SessionId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<TeamPreferenceGroupPlayer>(entity =>
        {
            entity.HasKey(groupPlayer => new
            {
                groupPlayer.TeamPreferenceGroupId,
                groupPlayer.SessionPlayerId
            });
            entity.HasIndex(groupPlayer => groupPlayer.SessionPlayerId).IsUnique();
            entity.HasOne(groupPlayer => groupPlayer.TeamPreferenceGroup)
                .WithMany(group => group.Players)
                .HasForeignKey(groupPlayer => groupPlayer.TeamPreferenceGroupId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(groupPlayer => groupPlayer.SessionPlayer)
                .WithMany(player => player.TeamPreferenceGroupPlayers)
                .HasForeignKey(groupPlayer => groupPlayer.SessionPlayerId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<TeamSeparationConstraint>(entity =>
        {
            entity.HasIndex(item => new
            {
                item.SessionId,
                item.FirstSessionPlayerId,
                item.SecondSessionPlayerId
            }).IsUnique();
            entity.HasOne(item => item.Session)
                .WithMany(session => session.TeamSeparationConstraints)
                .HasForeignKey(item => item.SessionId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.FirstSessionPlayer)
                .WithMany(player => player.TeamSeparationConstraintsAsFirst)
                .HasForeignKey(item => item.FirstSessionPlayerId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(item => item.SecondSessionPlayer)
                .WithMany(player => player.TeamSeparationConstraintsAsSecond)
                .HasForeignKey(item => item.SecondSessionPlayerId)
                .OnDelete(DeleteBehavior.Restrict);
        });
    }
}
