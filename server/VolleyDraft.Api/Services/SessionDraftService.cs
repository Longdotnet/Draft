using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using VolleyDraft.Api.Contracts;
using VolleyDraft.Api.Data;
using VolleyDraft.Api.Models;

namespace VolleyDraft.Api.Services;

public sealed class SessionDraftService(VolleyDraftDbContext db)
{
    private static readonly string[] TeamNames = ["Team A", "Team B", "Team C"];
    private static readonly string[] RoundLabels =
    [
        "Cầu thủ mạnh",
        "Nhóm ổn định",
        "Nhóm cân bằng",
        "Nhóm tiềm năng",
        "Nhóm bất ngờ"
    ];

    public async Task<ServiceResult<SessionResponse>> CreateSessionAsync(
        string adminUserId,
        CreateSessionRequest request)
    {
        if (!await db.Users.AnyAsync(user => user.Id == adminUserId))
        {
            return ServiceResult<SessionResponse>.Failure(
                StatusCodes.Status401Unauthorized,
                "Admin token is no longer valid. Please logout and login again.");
        }

        if (request.TeamCount != 3 || request.TeamSize < 2)
        {
            return ServiceResult<SessionResponse>.Failure(
                StatusCodes.Status400BadRequest,
                "MVP hiện hỗ trợ 3 team; số slot mỗi team sẽ tự tính theo số người có mặt.");
        }

        var session = new MatchSession
        {
            Name = string.IsNullOrWhiteSpace(request.Name)
                ? $"Volley Draft {DateTimeOffset.Now:yyyy-MM-dd}"
                : request.Name.Trim(),
            AdminUserId = adminUserId,
            TeamCount = request.TeamCount,
            TeamSize = request.TeamSize,
            TotalSets = request.TotalSets
        };

        foreach (var teamName in TeamNames)
        {
            session.Teams.Add(new Team
            {
                SessionId = session.Id,
                Name = teamName
            });
        }

        db.MatchSessions.Add(session);
        await db.SaveChangesAsync();

        return ServiceResult<SessionResponse>.Created(ToSessionResponse(session));
    }

    public async Task<ServiceResult<SessionResponse>> GetSessionAsync(
        string adminUserId,
        string sessionId)
    {
        var session = await LoadSessionForAdmin(adminUserId, sessionId)
            .Include(item => item.Teams)
            .SingleOrDefaultAsync();

        return session is null
            ? NotFound<SessionResponse>("Không tìm thấy session.")
            : ServiceResult<SessionResponse>.Success(ToSessionResponse(session));
    }

    public async Task<ServiceResult<PagedResponse<AdminSessionSummaryResponse>>> GetSessionsAsync(
        string adminUserId,
        int page,
        int pageSize)
    {
        page = Math.Max(1, page);
        pageSize = pageSize <= 0 ? 5 : Math.Clamp(pageSize, 1, 20);

        var query = db.MatchSessions
            .AsNoTracking()
            .Where(session => session.AdminUserId == adminUserId)
            .OrderByDescending(session => session.UpdatedAt)
            .ThenByDescending(session => session.CreatedAt);

        var totalItems = await query.CountAsync();
        var sessions = await query
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync();
        var sessionIds = sessions.Select(session => session.Id).ToList();
        var playerCounts = await db.SessionPlayers
            .AsNoTracking()
            .Where(player => sessionIds.Contains(player.SessionId) && player.IsPresent)
            .GroupBy(player => player.SessionId)
            .Select(group => new { SessionId = group.Key, Count = group.Count() })
            .ToDictionaryAsync(group => group.SessionId, group => group.Count);
        var totalPages = totalItems == 0
            ? 0
            : (int)Math.Ceiling(totalItems / (double)pageSize);

        var items = sessions
            .Select(session => ToAdminSessionSummaryResponse(
                session,
                playerCounts.GetValueOrDefault(session.Id)))
            .ToList();

        return ServiceResult<PagedResponse<AdminSessionSummaryResponse>>.Success(
            new PagedResponse<AdminSessionSummaryResponse>(items, page, pageSize, totalItems, totalPages));
    }

    public async Task<ServiceResult<SessionResponse>> UpdateSessionAsync(
        string adminUserId,
        string sessionId,
        UpdateSessionRequest request)
    {
        var session = await LoadSessionForAdmin(adminUserId, sessionId)
            .Include(item => item.Teams)
            .SingleOrDefaultAsync();
        if (session is null)
        {
            return NotFound<SessionResponse>("Session not found.");
        }

        if (string.IsNullOrWhiteSpace(request.Name))
        {
            return BadRequest<SessionResponse>("Session name is required.");
        }

        session.Name = request.Name.Trim();
        session.TotalSets = Math.Max(1, request.TotalSets);
        session.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();

        return ServiceResult<SessionResponse>.Success(ToSessionResponse(session));
    }

    public async Task<ServiceResult<DeleteResponse>> DeleteSessionAsync(
        string adminUserId,
        string sessionId)
    {
        var session = await LoadSessionForAdmin(adminUserId, sessionId).SingleOrDefaultAsync();
        if (session is null)
        {
            return NotFound<DeleteResponse>("Session not found.");
        }

        await using var transaction = await db.Database.BeginTransactionAsync();
        var slotIds = await db.DraftSlots
            .Where(slot => slot.SessionId == sessionId)
            .Select(slot => slot.Id)
            .ToListAsync();
        var preferenceGroupIds = await db.TeamPreferenceGroups
            .Where(group => group.SessionId == sessionId)
            .Select(group => group.Id)
            .ToListAsync();

        await db.DraftTurns.Where(turn => turn.SessionId == sessionId).ExecuteDeleteAsync();
        await db.BlindBags.Where(bag => bag.SessionId == sessionId).ExecuteDeleteAsync();
        await db.DraftRounds.Where(round => round.SessionId == sessionId).ExecuteDeleteAsync();
        await db.DraftSlotPlayers
            .Where(slotPlayer => slotIds.Contains(slotPlayer.DraftSlotId))
            .ExecuteDeleteAsync();
        await db.DraftSlots.Where(slot => slot.SessionId == sessionId).ExecuteDeleteAsync();
        await db.TeamPreferenceGroupPlayers
            .Where(groupPlayer => preferenceGroupIds.Contains(groupPlayer.TeamPreferenceGroupId))
            .ExecuteDeleteAsync();
        await db.TeamPreferenceGroups.Where(group => group.SessionId == sessionId).ExecuteDeleteAsync();
        await db.TeamSeparationConstraints.Where(item => item.SessionId == sessionId).ExecuteDeleteAsync();
        await db.Teams.Where(team => team.SessionId == sessionId).ExecuteDeleteAsync();
        await db.SessionPlayers.Where(player => player.SessionId == sessionId).ExecuteDeleteAsync();
        await db.MatchSessions.Where(item => item.Id == sessionId).ExecuteDeleteAsync();
        await transaction.CommitAsync();

        return ServiceResult<DeleteResponse>.Success(new DeleteResponse("Session deleted."));
    }

    public async Task<ServiceResult<PagedResponse<PublicSessionSummaryResponse>>> GetPublicSessionsAsync(
        int page,
        int pageSize)
    {
        page = Math.Max(1, page);
        pageSize = pageSize <= 0 ? 3 : Math.Clamp(pageSize, 1, 3);

        var allSessions = await db.MatchSessions
            .AsNoTracking()
            .ToListAsync();
        var totalItems = allSessions.Count;
        var sessions = allSessions
            .OrderByDescending(session => session.CreatedAt)
            .ThenByDescending(session => session.UpdatedAt)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToList();

        var sessionIds = sessions.Select(session => session.Id).ToList();
        var playerCounts = await db.SessionPlayers
            .AsNoTracking()
            .Where(player => sessionIds.Contains(player.SessionId) && player.IsPresent)
            .GroupBy(player => player.SessionId)
            .Select(group => new { SessionId = group.Key, Count = group.Count() })
            .ToDictionaryAsync(group => group.SessionId, group => group.Count);

        var items = sessions
            .Select(session => ToPublicSessionSummaryResponse(
                session,
                playerCounts.GetValueOrDefault(session.Id)))
            .ToList();
        var totalPages = totalItems == 0
            ? 0
            : (int)Math.Ceiling(totalItems / (double)pageSize);

        return ServiceResult<PagedResponse<PublicSessionSummaryResponse>>.Success(
            new PagedResponse<PublicSessionSummaryResponse>(items, page, pageSize, totalItems, totalPages));
    }

    public async Task<ServiceResult<PagedResponse<SessionPlayerResponse>>> GetPublicPlayersAsync(
        string sessionId,
        int page,
        int pageSize)
    {
        if (!await db.MatchSessions.AnyAsync(session => session.Id == sessionId))
        {
            return NotFound<PagedResponse<SessionPlayerResponse>>("Không tìm thấy session.");
        }

        page = Math.Max(1, page);
        pageSize = pageSize <= 0 ? 6 : Math.Clamp(pageSize, 1, 12);

        var query = db.SessionPlayers
            .AsNoTracking()
            .Include(player => player.PlayerProfile)
            .Where(player => player.SessionId == sessionId && player.IsPresent)
            .OrderBy(player => player.DisplayName);
        var totalItems = await query.CountAsync();
        var players = await query
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync();
        var totalPages = totalItems == 0
            ? 0
            : (int)Math.Ceiling(totalItems / (double)pageSize);

        return ServiceResult<PagedResponse<SessionPlayerResponse>>.Success(
            new PagedResponse<SessionPlayerResponse>(
                players.Select(ToPlayerResponse).ToList(),
                page,
                pageSize,
                totalItems,
                totalPages));
    }

    public async Task<ServiceResult<CaptainsResponse>> GetPublicCaptainsAsync(string sessionId)
    {
        var adminUserId = await GetSessionAdminUserId(sessionId);
        return adminUserId is null
            ? NotFound<CaptainsResponse>("Không tìm thấy session.")
            : await GetCaptainsAsync(adminUserId, sessionId);
    }

    public async Task<ServiceResult<CaptainsResponse>> AutoSelectPublicCaptainsAsync(string sessionId)
    {
        var adminUserId = await GetSessionAdminUserId(sessionId);
        return adminUserId is null
            ? NotFound<CaptainsResponse>("Không tìm thấy session.")
            : await AutoSelectCaptainsAsync(adminUserId, sessionId);
    }

    public async Task<ServiceResult<DraftStateResponse>> StartPublicDraftAsync(string sessionId)
    {
        var adminUserId = await GetSessionAdminUserId(sessionId);
        return adminUserId is null
            ? NotFound<DraftStateResponse>("Không tìm thấy session.")
            : await StartDraftAsync(adminUserId, sessionId);
    }

    public async Task<ServiceResult<DraftStateResponse>> GetPublicDraftStateAsync(string sessionId)
    {
        var adminUserId = await GetSessionAdminUserId(sessionId);
        return adminUserId is null
            ? NotFound<DraftStateResponse>("Không tìm thấy session.")
            : await GetDraftStateAsync(adminUserId, sessionId);
    }

    public async Task<ServiceResult<PrepareRevealResponse>> PreparePublicBagRevealAsync(
        string sessionId,
        string bagId)
    {
        var adminUserId = await GetSessionAdminUserId(sessionId);
        return adminUserId is null
            ? NotFound<PrepareRevealResponse>("Không tìm thấy session.")
            : await PrepareBagRevealAsync(adminUserId, sessionId, bagId);
    }

    public async Task<ServiceResult<OpenBagResponse>> OpenPublicBagAsync(
        string sessionId,
        string bagId)
    {
        var adminUserId = await GetSessionAdminUserId(sessionId);
        return adminUserId is null
            ? NotFound<OpenBagResponse>("Không tìm thấy session.")
            : await OpenBagAsync(adminUserId, sessionId, bagId);
    }

    public async Task<ServiceResult<SessionPlayerResponse>> AddPlayerAsync(
        string adminUserId,
        string sessionId,
        AddPlayerRequest request)
    {
        var session = await LoadSessionForAdmin(adminUserId, sessionId).SingleOrDefaultAsync();
        if (session is null)
        {
            return NotFound<SessionPlayerResponse>("Không tìm thấy session.");
        }

        if (session.Status is SessionStatus.Drafting or SessionStatus.Finished)
        {
            return BadRequest<SessionPlayerResponse>("Không thể thêm người chơi sau khi draft đã bắt đầu.");
        }

        if (string.IsNullOrWhiteSpace(request.DisplayName))
        {
            return BadRequest<SessionPlayerResponse>("Tên người chơi là bắt buộc.");
        }

        var player = new SessionPlayer
        {
            SessionId = session.Id,
            DisplayName = request.DisplayName.Trim(),
            Role = request.Role,
            Level = request.Level,
            Gender = request.Gender,
            Score = CalculateScore(request.Role, request.Level),
            IsPresent = request.IsPresent,
            IsCaptainEligible = request.IsCaptainEligible
        };

        db.SessionPlayers.Add(player);
        session.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();

        return ServiceResult<SessionPlayerResponse>.Created(ToPlayerResponse(player));
    }

    public async Task<ServiceResult<IReadOnlyList<IncompletePlayerProfile>>> GetIncompletePlayerProfilesAsync(
        string adminUserId,
        string sessionId)
    {
        if (!await IsSessionAdmin(adminUserId, sessionId))
            return NotFound<IReadOnlyList<IncompletePlayerProfile>>("Không tìm thấy session.");
        var players = await db.SessionPlayers.AsNoTracking()
            .Where(player => player.SessionId == sessionId && player.IsPresent &&
                             (player.Gender == PlayerGender.Unknown ||
                              (player.PlayerProfile != null &&
                               (player.PlayerProfile.Gender == null ||
                                player.PlayerProfile.Gender == PlayerGender.Unknown ||
                                player.PlayerProfile.DefaultRole == null ||
                                player.PlayerProfile.DefaultLevel == null))))
            .OrderBy(player => player.DisplayName)
            .Select(player => new IncompletePlayerProfile(
                player.Id,
                player.DisplayName,
                player.Gender,
                player.Role,
                player.Level,
                player.Gender == PlayerGender.Unknown ||
                (player.PlayerProfile != null &&
                 (player.PlayerProfile.Gender == null || player.PlayerProfile.Gender == PlayerGender.Unknown)),
                player.PlayerProfile != null && player.PlayerProfile.DefaultRole == null,
                player.PlayerProfile != null && player.PlayerProfile.DefaultLevel == null))
            .ToListAsync();
        return ServiceResult<IReadOnlyList<IncompletePlayerProfile>>.Success(players);
    }

    public async Task<ServiceResult<SessionPlayerResponse>> UpdatePlayerProfileFromBotAsync(
        string adminUserId,
        string sessionId,
        string playerReference,
        PlayerGender? gender,
        PlayerRole? role,
        PlayerLevel? level,
        string? zaloUserId = null,
        string? sessionPlayerId = null)
    {
        if (gender is null && role is null && level is null)
            return BadRequest<SessionPlayerResponse>("Cần cung cấp ít nhất giới tính, vị trí hoặc trình độ.");
        var session = await LoadSessionForAdmin(adminUserId, sessionId).SingleOrDefaultAsync();
        if (session is null) return NotFound<SessionPlayerResponse>("Không tìm thấy session.");
        if (session.Status == SessionStatus.Drafting)
            return BadRequest<SessionPlayerResponse>("Không cập nhật hồ sơ khi draft đang chạy.");

        var players = await db.SessionPlayers
            .Include(player => player.PlayerProfile)
            .Where(player => player.SessionId == sessionId && player.IsPresent)
            .ToListAsync();
        var resolved = ResolveProfilePlayer(players, playerReference, zaloUserId, sessionPlayerId);
        if (resolved.Player is null) return BadRequest<SessionPlayerResponse>(resolved.Error!);
        var player = resolved.Player;
        if (gender is not null) player.Gender = gender.Value;
        if (role is not null) player.Role = role.Value;
        if (level is not null) player.Level = level.Value;
        player.Score = CalculateScore(player.Role, player.Level);

        if (player.PlayerProfile is not null)
        {
            if (gender is not null)
            {
                player.PlayerProfile.Gender = gender.Value;
                player.PlayerProfile.DefaultRole ??= player.Role;
                player.PlayerProfile.DefaultLevel ??= player.Level;
                player.PlayerProfile.GenderUpdatedAt = DateTimeOffset.UtcNow;
                player.PlayerProfile.GenderUpdatedByUserId = adminUserId;
            }
            if (role is not null) player.PlayerProfile.DefaultRole = role.Value;
            if (level is not null) player.PlayerProfile.DefaultLevel = level.Value;
            player.PlayerProfile.UpdatedAt = DateTimeOffset.UtcNow;
        }

        var affectedSlots = await db.DraftSlots
            .Include(slot => slot.Players.OrderBy(link => link.RotationOrder))
            .ThenInclude(link => link.SessionPlayer)
            .Where(slot => slot.SessionId == sessionId && slot.Players.Any(link => link.SessionPlayerId == player.Id))
            .ToListAsync();
        var affectedTeamIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var slot in affectedSlots)
        {
            var slotPlayers = slot.Players.Select(link => link.SessionPlayer).ToList();
            slot.DisplayName = string.Join(" / ", slotPlayers.Select(item => item.DisplayName));
            slot.AverageScore = slotPlayers.Average(item => item.Score);
            slot.Gender = CombinedGender(slotPlayers);
            if (slot.Type == DraftSlotType.Single)
                slot.Role = player.Role;
            if (slot.AssignedTeamId is not null) affectedTeamIds.Add(slot.AssignedTeamId);
        }
        session.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();
        foreach (var teamId in affectedTeamIds) await RecalculateTeamScore(teamId);
        return ServiceResult<SessionPlayerResponse>.Success(ToPlayerResponse(player));
    }

    public async Task<ServiceResult<GuestPlayerAddResult>> AddGuestPlayerFromBotAsync(
        string adminUserId,
        string sessionId,
        string displayName)
    {
        var session = await LoadSessionForAdmin(adminUserId, sessionId).SingleOrDefaultAsync();
        if (session is null) return NotFound<GuestPlayerAddResult>("Không tìm thấy session.");
        if (session.Status is SessionStatus.Drafting or SessionStatus.Finished)
            return BadRequest<GuestPlayerAddResult>("Chỉ có thể +1 khách trước khi draft bắt đầu.");
        var cleanName = displayName.Trim();
        if (cleanName.Length is < 2 or > 160)
            return BadRequest<GuestPlayerAddResult>("Tên hoặc mô tả khách không hợp lệ.");
        var existingNames = await db.SessionPlayers
            .Where(player => player.SessionId == sessionId && player.IsPresent)
            .Select(player => player.DisplayName)
            .ToListAsync();
        if (existingNames.Any(name => ZaloBotIntelligence.Normalize(name) == ZaloBotIntelligence.Normalize(cleanName)))
            return ServiceResult<GuestPlayerAddResult>.Failure(StatusCodes.Status409Conflict, $"{cleanName} đã có trong danh sách.");

        var player = new SessionPlayer
        {
            SessionId = sessionId,
            DisplayName = cleanName,
            Gender = PlayerGender.Unknown,
            Role = PlayerRole.New,
            Level = PlayerLevel.New,
            Score = CalculateScore(PlayerRole.New, PlayerLevel.New),
            IsPresent = true,
            IsCaptainEligible = false
        };
        db.SessionPlayers.Add(player);
        session.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();
        var count = await db.SessionPlayers.CountAsync(item => item.SessionId == sessionId && item.IsPresent);
        return ServiceResult<GuestPlayerAddResult>.Created(new(ToPlayerResponse(player), count, session.TeamCount));
    }

    public async Task<ServiceResult<ShareSlotPreview>> PreviewShareSlotAsync(
        string adminUserId,
        string sessionId,
        string anchorPlayerReference,
        IReadOnlyList<ShareSlotParticipantInput> partnerInputs,
        CancellationToken cancellationToken = default)
    {
        var inputs = partnerInputs
            .Where(input => !string.IsNullOrWhiteSpace(input.DisplayName) || !string.IsNullOrWhiteSpace(input.ZaloUserId))
            .Select(input => input with
            {
                DisplayName = input.DisplayName.Trim().TrimStart('@'),
                ZaloUserId = string.IsNullOrWhiteSpace(input.ZaloUserId) ? null : NormalizeZaloId(input.ZaloUserId)
            })
            .DistinctBy(input => input.ZaloUserId ?? ZaloBotIntelligence.Normalize(input.DisplayName), StringComparer.Ordinal)
            .ToList();
        if (inputs.Count is < 1 or > 2)
            return BadRequest<ShareSlotPreview>("Share slot chỉ hỗ trợ người chính và tối đa 2 người chơi chung.");

        var session = await LoadSessionForAdmin(adminUserId, sessionId)
            .AsNoTracking()
            .SingleOrDefaultAsync(cancellationToken);
        if (session is null) return NotFound<ShareSlotPreview>("Không tìm thấy session.");
        if (session.Status is SessionStatus.Drafting or SessionStatus.Cancelled)
            return BadRequest<ShareSlotPreview>("Không thể đổi share slot khi buổi đang draft hoặc đã huỷ.");
        var isPostDraft = session.Status == SessionStatus.Finished;
        if (session.StartTime is not null && session.StartTime <= DateTimeOffset.UtcNow)
            return BadRequest<ShareSlotPreview>("Trận đã bắt đầu hoặc đã qua giờ nên không thể đổi share slot.");

        var players = await db.SessionPlayers.AsNoTracking()
            .Include(player => player.PlayerProfile)
            .Where(player => player.SessionId == sessionId)
            .ToListAsync(cancellationToken);
        var slots = await db.DraftSlots.AsNoTracking()
            .Include(slot => slot.AssignedTeam)
            .Include(slot => slot.Players.OrderBy(link => link.RotationOrder))
            .ThenInclude(link => link.SessionPlayer)
            .Where(slot => slot.SessionId == sessionId)
            .ToListAsync(cancellationToken);

        SessionPlayer? anchorPlayer;
        DraftSlot? anchorSlot;
        if (isPostDraft)
        {
            var resolved = ResolveDraftPlayerSlot(slots.Where(slot => slot.AssignedTeamId != null).ToList(), anchorPlayerReference);
            if (resolved.Match is null) return BadRequest<ShareSlotPreview>(resolved.Error!);
            anchorPlayer = players.Single(player => player.Id == resolved.Match.PlayerId);
            anchorSlot = resolved.Match.Slot;
        }
        else
        {
            var resolved = ResolveSessionPlayer(players.Where(player => player.IsPresent).ToList(), anchorPlayerReference);
            if (resolved.Player is null) return BadRequest<ShareSlotPreview>(resolved.Error!);
            anchorPlayer = resolved.Player;
            anchorSlot = slots.SingleOrDefault(slot =>
                slot.Type == DraftSlotType.Shared &&
                slot.Players.Any(link => link.SessionPlayerId == anchorPlayer.Id));
            if (anchorSlot is null && anchorPlayer.IsInsideSharedSlot)
                return Conflict<ShareSlotPreview>("Dữ liệu share slot của người chính đang không đồng bộ.");
        }

        var resolvedPartners = new List<(ShareSlotParticipantInput Input, SessionPlayer? Player, DraftSlot? Slot)>();
        foreach (var suppliedInput in inputs)
        {
            var input = suppliedInput;
            if (input.ZaloUserId is not null)
            {
                var storedProfile = await db.PlayerProfiles.AsNoTracking()
                    .SingleOrDefaultAsync(profile => profile.ZaloUserId == input.ZaloUserId, cancellationToken);
                // Structured Zalo UID is the identity authority. A visible label may
                // be stale/fuzzy, so use the UID-bound canonical profile name without
                // renaming or merging any identity.
                if (storedProfile is not null)
                    input = input with { DisplayName = storedProfile.DisplayName };
            }

            var normalizedInputName = ZaloBotIntelligence.Normalize(input.DisplayName);
            var isExternalGuestLabel = normalizedInputName.StartsWith("ban cua ", StringComparison.Ordinal) ||
                                       normalizedInputName.StartsWith("ban share cung ", StringComparison.Ordinal);
            var resolution = input.ZaloUserId is not null
                ? ResolveProfilePlayer(
                    players,
                    input.DisplayName,
                    input.ZaloUserId,
                    null,
                    allowCreateFromZaloMention: true)
                : isExternalGuestLabel
                    ? new SessionPlayerResolution(null, $"Không tìm thấy '{input.DisplayName}' trong danh sách.", true)
                : ResolveSessionPlayer(players, input.DisplayName);
            if (resolution.Player is null && !resolution.CanCreateNew)
                return BadRequest<ShareSlotPreview>(resolution.Error!);
            var partner = resolution.Player;
            if (partner?.Id == anchorPlayer.Id)
                return BadRequest<ShareSlotPreview>("Người chính không thể tự share slot với chính mình.");
            var partnerSlot = partner is null
                ? null
                : slots.SingleOrDefault(slot => slot.Players.Any(link => link.SessionPlayerId == partner.Id));
            if (resolvedPartners.Any(item =>
                    item.Player?.Id == partner?.Id && partner is not null ||
                    partner is null && item.Player is null &&
                    ZaloBotIntelligence.Normalize(item.Input.DisplayName) == ZaloBotIntelligence.Normalize(input.DisplayName)))
            {
                return BadRequest<ShareSlotPreview>("Danh sách người chơi chung bị trùng.");
            }
            resolvedPartners.Add((
                input with { DisplayName = partner?.DisplayName ?? input.DisplayName },
                partner,
                partnerSlot));
        }

        var alreadyInAnchorSlot = resolvedPartners
            .Where(item => item.Player is not null && anchorSlot?.Players.Any(link => link.SessionPlayerId == item.Player.Id) == true)
            .ToList();
        var newPartners = resolvedPartners.Except(alreadyInAnchorSlot).ToList();
        var currentAnchorMemberCount = anchorSlot?.Players.Count ?? 1;
        if (currentAnchorMemberCount + newPartners.Count > 3)
            return BadRequest<ShareSlotPreview>("Một share slot chỉ gồm người chính và tối đa 2 người chơi chung.");
        var anchorIsPrimary = anchorSlot is null ||
                              anchorSlot.Players.OrderBy(link => link.RotationOrder).FirstOrDefault()?.SessionPlayerId == anchorPlayer.Id;

        var warnings = new List<string>();
        var movesExistingDraftSlot = false;
        if (isPostDraft)
        {
            foreach (var item in newPartners.Where(item => item.Slot is not null))
            {
                var partner = item.Player!;
                if (item.Slot!.IsCaptainSlot)
                    return BadRequest<ShareSlotPreview>($"{partner.DisplayName} là đội trưởng nên không thể chuyển vào share slot khác.");
                if (item.Slot.Type == DraftSlotType.Shared || partner.IsInsideSharedSlot)
                    return BadRequest<ShareSlotPreview>($"{partner.DisplayName} đang thuộc một share slot khác.");
                movesExistingDraftSlot = true;
                warnings.Add($"{partner.DisplayName} đang có slot riêng ở {item.Slot.AssignedTeam?.Name}; xác nhận sẽ rút slot đó và ghép vào team của {anchorPlayer.DisplayName}.");
            }
        }
        else
        {
            foreach (var item in newPartners.Where(item => item.Player is not null))
            {
                var partner = item.Player!;
                var otherShared = slots.FirstOrDefault(slot =>
                    slot.Type == DraftSlotType.Shared &&
                    slot.Id != anchorSlot?.Id &&
                    slot.Players.Any(link => link.SessionPlayerId == partner.Id));
                if (otherShared is not null || partner.IsInsideSharedSlot)
                    return BadRequest<ShareSlotPreview>($"{partner.DisplayName} đang thuộc một share slot khác.");
            }
        }

        var proposedNames = (anchorSlot?.Players
                .OrderBy(link => link.RotationOrder)
                .Select(link => link.SessionPlayer.DisplayName)
                .ToList() ?? [anchorPlayer.DisplayName])
            .Concat(newPartners.Select(item => item.Input.DisplayName))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var proposedScores = (anchorSlot?.Players
                .OrderBy(link => link.RotationOrder)
                .Select(link => link.SessionPlayer.Score)
                .ToList() ?? [anchorPlayer.Score])
            .Concat(newPartners.Select(item => item.Player?.Score ?? CalculateScore(PlayerRole.New, PlayerLevel.New)))
            .ToList();
        var proposedSlotAverageScore = proposedScores.Average();
        if (proposedScores.Count > 1 && proposedScores.Max() - proposedScores.Min() >= 1.5)
            warnings.Add("Trình độ trong share slot chênh khá nhiều; điểm của slot sẽ lấy trung bình các thành viên.");
        if (!anchorIsPrimary)
            warnings.Add($"{anchorPlayer.DisplayName} đang là người chơi kèm trong share slot hiện tại, không phải người giữ slot chính.");
        var partnerNames = resolvedPartners.Select(item => item.Input.DisplayName).ToList();
        var presentAfter = players.Count(player => player.IsPresent) +
                           newPartners.Count(item => item.Player is null || !item.Player.IsPresent);
        int effectiveAfter;
        double? currentTeamScore = null;
        double? projectedTeamScore = null;
        if (isPostDraft)
        {
            var postDraftAnchorSlot = anchorSlot!;
            effectiveAfter = slots.Count(slot => slot.AssignedTeamId is not null) -
                             newPartners.Count(item => item.Slot is not null && item.Slot.Id != postDraftAnchorSlot.Id);
            currentTeamScore = slots
                .Where(slot => slot.AssignedTeamId == postDraftAnchorSlot.AssignedTeamId)
                .Sum(slot => slot.AverageScore);
            var removedFromSameTeam = newPartners
                .Where(item => item.Slot is not null &&
                               item.Slot.Id != postDraftAnchorSlot.Id &&
                               item.Slot.AssignedTeamId == postDraftAnchorSlot.AssignedTeamId)
                .Sum(item => item.Slot!.AverageScore);
            projectedTeamScore = currentTeamScore - postDraftAnchorSlot.AverageScore - removedFromSameTeam + proposedSlotAverageScore;
            var teamOverrides = newPartners
                .Where(item => item.Player is not null)
                .ToDictionary(
                    item => item.Player!.Id,
                    _ => (string?)postDraftAnchorSlot.AssignedTeamId,
                    StringComparer.Ordinal);
            var relationshipError = await ValidateAssignedTeamRelationshipsAsync(
                sessionId,
                slots,
                teamOverrides,
                cancellationToken: cancellationToken);
            if (relationshipError is not null)
                return BadRequest<ShareSlotPreview>(relationshipError);
        }
        else
        {
            var presentIdsAfter = players.Where(player => player.IsPresent).Select(player => player.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var item in newPartners.Where(item => item.Player is not null)) presentIdsAfter.Add(item.Player!.Id);
            var sharedSlotsAfter = slots.Where(slot => slot.Type == DraftSlotType.Shared).ToList();
            var sharedPlayerIds = sharedSlotsAfter
                .SelectMany(slot => slot.Players.Select(link => link.SessionPlayerId))
                .Where(presentIdsAfter.Contains)
                .ToHashSet(StringComparer.Ordinal);
            foreach (var item in newPartners.Where(item => item.Player is not null)) sharedPlayerIds.Add(item.Player!.Id);
            sharedPlayerIds.Add(anchorPlayer.Id);
            var pendingSharedPlayerCount = newPartners.Count(item => item.Player is null);
            var existingSharedCount = sharedSlotsAfter.Count(slot =>
                slot.Id != anchorSlot?.Id && slot.Players.Any(link => presentIdsAfter.Contains(link.SessionPlayerId)));
            effectiveAfter = presentAfter - sharedPlayerIds.Count - pendingSharedPlayerCount + existingSharedCount + 1;

            var proposedExistingIds = newPartners
                .Where(item => item.Player is not null)
                .Select(item => item.Player!.Id)
                .Append(anchorPlayer.Id)
                .ToHashSet(StringComparer.Ordinal);
            var captainTeamMap = await GetCurrentCaptainTeamMapAsync(sessionId, cancellationToken);
            var relationshipError = await ValidatePreDraftRelationshipGraphAsync(
                sessionId,
                captainTeamMap,
                proposedExistingIds,
                cancellationToken);
            if (relationshipError is not null)
                return BadRequest<ShareSlotPreview>(relationshipError);
            var preferenceGroups = await db.TeamPreferenceGroups.AsNoTracking()
                .Include(group => group.Players)
                .Where(group => group.SessionId == sessionId &&
                                group.Players.Any(link => proposedExistingIds.Contains(link.SessionPlayerId)))
                .ToListAsync(cancellationToken);
            if (preferenceGroups.Count > 1)
                warnings.Add("Share slot này sẽ nối nhiều nhóm muốn chung team; bot sẽ kiểm tra lại sức chứa khi draft.");
            var connectedIds = preferenceGroups
                .SelectMany(group => group.Players)
                .Select(link => link.SessionPlayerId)
                .Where(id => players.Any(player => player.Id == id && player.IsPresent))
                .ToHashSet(StringComparer.Ordinal);
            connectedIds.UnionWith(proposedExistingIds);
            var connectedUnits = connectedIds
                .Select(id => id == anchorPlayer.Id || newPartners.Any(item => item.Player?.Id == id)
                    ? "proposed-share"
                    : slots.FirstOrDefault(slot => slot.Type == DraftSlotType.Shared && slot.Players.Any(link => link.SessionPlayerId == id))?.Id ?? $"player:{id}")
                .Distinct(StringComparer.Ordinal)
                .Count();
            if (connectedUnits > session.TeamSize)
                return BadRequest<ShareSlotPreview>($"Share slot này sẽ nối thành một cụm {connectedUnits} slot, vượt sức chứa {session.TeamSize} slot của một team.");

            var captainIds = await db.Teams.AsNoTracking()
                .Where(team => team.SessionId == sessionId && team.CaptainSessionPlayerId != null)
                .Select(team => team.CaptainSessionPlayerId!)
                .ToListAsync(cancellationToken);
            var connectedCaptains = connectedIds.Count(captainIds.Contains);
            if (connectedCaptains > 1)
                return BadRequest<ShareSlotPreview>("Share slot này sẽ nối nhiều đội trưởng vào cùng một cụm chung team nên không thể thực hiện.");
        }

        var needsProfileUpdateNames = newPartners
            .Where(item => item.Player is null ||
                           item.Player.Gender == PlayerGender.Unknown ||
                           item.Player.PlayerProfile is not null &&
                           (item.Player.PlayerProfile.Gender is null or PlayerGender.Unknown ||
                            item.Player.PlayerProfile.DefaultRole is null ||
                            item.Player.PlayerProfile.DefaultLevel is null))
            .Select(item => item.Input.DisplayName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (needsProfileUpdateNames.Count > 0)
            warnings.Add("Có người chưa có hồ sơ đầy đủ; sau khi xác nhận hãy bổ sung giới tính, vai trò và trình độ trước khi draft lại.");
        return ServiceResult<ShareSlotPreview>.Success(new(
            sessionId,
            anchorPlayer.DisplayName,
            newPartners.Select(item => item.Input).ToList(),
            partnerNames,
            string.Join(" / ", proposedNames),
            isPostDraft,
            anchorSlot?.AssignedTeam?.Name,
            anchorIsPrimary,
            proposedSlotAverageScore,
            currentTeamScore,
            projectedTeamScore,
            presentAfter,
            Math.Max(0, effectiveAfter),
            movesExistingDraftSlot,
            newPartners.Count == 0,
            warnings,
            needsProfileUpdateNames));
    }

    public async Task<ServiceResult<PreDraftSharedSlotResult>> SharePreDraftSlotAsync(
        string adminUserId,
        string sessionId,
        string anchorPlayerReference,
        IReadOnlyList<ShareSlotParticipantInput> partnerInputs,
        bool useCallerTransaction = false)
    {
        var inputs = partnerInputs
            .Where(item => !string.IsNullOrWhiteSpace(item.DisplayName))
            .Select(item => item with
            {
                DisplayName = item.DisplayName.Trim().TrimStart('@'),
                ZaloUserId = string.IsNullOrWhiteSpace(item.ZaloUserId)
                    ? null
                    : NormalizeZaloId(item.ZaloUserId)
            })
            .DistinctBy(item => item.ZaloUserId ?? ZaloBotIntelligence.Normalize(item.DisplayName), StringComparer.Ordinal)
            .ToList();
        if (inputs.Count is < 1 or > 2)
            return BadRequest<PreDraftSharedSlotResult>("Share slot chỉ nhận +1 hoặc +2 người; +2 phải có đúng hai tên khác nhau.");

        // A service call may share the request DbContext with caller-owned pending work. Snapshot
        // that preexisting unit of work before the share transaction starts so accepted and rejected
        // shares can isolate command-owned persistence from unrelated caller changes.
        var callerTrackedState = CaptureTrackedState();
        if (useCallerTransaction && db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Caller transaction required for confirmed share.");
        await using var transaction = useCallerTransaction ? null : await db.Database.BeginTransactionAsync();
        var committed = false;
        try
        {
            SuspendCallerPendingState(callerTrackedState);
            var session = await LoadSessionForAdmin(adminUserId, sessionId).SingleOrDefaultAsync();
        if (session is null) return NotFound<PreDraftSharedSlotResult>("Không tìm thấy session.");
        if (session.Status is SessionStatus.Drafting or SessionStatus.Finished or SessionStatus.Cancelled)
            return BadRequest<PreDraftSharedSlotResult>("Chỉ ghép share slot kiểu này trước khi draft bắt đầu.");
        if (session.StartTime is not null && session.StartTime <= DateTimeOffset.UtcNow)
            return BadRequest<PreDraftSharedSlotResult>("Trận đã bắt đầu hoặc đã qua giờ nên không thể đổi share slot.");

        var sessionPlayers = await db.SessionPlayers
            .Include(player => player.PlayerProfile)
            .Where(player => player.SessionId == sessionId)
            .ToListAsync();
        var anchorResolution = ResolveSessionPlayer(sessionPlayers.Where(player => player.IsPresent).ToList(), anchorPlayerReference);
        if (anchorResolution.Player is null)
            return BadRequest<PreDraftSharedSlotResult>(anchorResolution.Error!);
        var anchor = anchorResolution.Player;

        var currentSlot = await db.DraftSlots
            .Include(slot => slot.Players.OrderBy(link => link.RotationOrder))
            .ThenInclude(link => link.SessionPlayer)
            .SingleOrDefaultAsync(slot =>
                slot.SessionId == sessionId &&
                slot.Type == DraftSlotType.Shared &&
                slot.Players.Any(link => link.SessionPlayerId == anchor.Id));
        if (currentSlot is null && anchor.IsInsideSharedSlot)
            return ServiceResult<PreDraftSharedSlotResult>.Failure(StatusCodes.Status409Conflict, "Dữ liệu share slot của người chơi đang không đồng bộ.");
        if ((currentSlot?.Players.Count ?? 1) + inputs.Count > 3)
            return BadRequest<PreDraftSharedSlotResult>("Một share slot chỉ hỗ trợ người chính và tối đa 2 người chơi chung.");
        var captainTeamMap = await GetCurrentCaptainTeamMapAsync(sessionId);

        var addedPlayers = new List<SessionPlayer>();
        var newlyAddedNames = new List<string>();
        foreach (var suppliedInput in inputs)
        {
            var input = suppliedInput;
            if (input.ZaloUserId is not null)
            {
                var uidPlayers = sessionPlayers.Where(player =>
                        NormalizeZaloId(player.PlayerProfile?.ZaloUserId) == input.ZaloUserId)
                    .ToList();
                if (uidPlayers.Count > 1)
                    return Conflict<PreDraftSharedSlotResult>("UID Zalo này đang gắn với nhiều người trong cùng trận; đã chặn ghi share slot.");

                var uidPlayer = uidPlayers.SingleOrDefault();
                var profileByUid = await db.PlayerProfiles.SingleOrDefaultAsync(profile => profile.ZaloUserId == input.ZaloUserId);

                // The stable UID selects the identity. Canonicalize display text to
                // existing data, but never rename/merge identities from an incoming label.
                var canonicalName = uidPlayer?.DisplayName ?? profileByUid?.DisplayName;
                if (!string.IsNullOrWhiteSpace(canonicalName))
                    input = input with { DisplayName = canonicalName };

                SessionPlayer? namePlayer = null;
                if (uidPlayer is null)
                {
                    var namePlayers = sessionPlayers.Where(player =>
                            NormalizePlayerLookup(player.DisplayName) == NormalizePlayerLookup(input.DisplayName))
                        .ToList();
                    if (namePlayers.Count > 1)
                        return Conflict<PreDraftSharedSlotResult>($"Tên '{input.DisplayName}' đang trùng nhiều player; đã chặn ghi share slot.");
                    namePlayer = namePlayers.SingleOrDefault();
                }

                if (uidPlayer is not null)
                {
                    if (profileByUid is not null && uidPlayer.PlayerProfileId != profileByUid.Id)
                    {
                        return Conflict<PreDraftSharedSlotResult>(
                            $"Xung đột định danh: UID của '{uidPlayer.DisplayName}' đang trỏ tới profile không nhất quán. Đã chặn ghi share slot.");
                    }
                }
                else if (namePlayer is not null)
                {
                    // Preserve the existing safety rule: a name-only row must not be
                    // linked to a UID just because its label happens to match.
                    var namePlayerUid = NormalizeZaloId(namePlayer.PlayerProfile?.ZaloUserId);
                    if (namePlayerUid.Length == 0)
                    {
                        return Conflict<PreDraftSharedSlotResult>(
                            $"'{input.DisplayName}' đã tồn tại theo tên nhưng chưa có UID đã xác minh. Bot không tự gắn UID/profile chỉ vì trùng tên.");
                    }
                    if (namePlayerUid != input.ZaloUserId)
                    {
                        return Conflict<PreDraftSharedSlotResult>(
                            $"Xung đột định danh: '{input.DisplayName}' đang gắn với UID khác. Đã chặn ghi share slot.");
                    }
                    if (profileByUid is not null && namePlayer.PlayerProfileId != profileByUid.Id)
                    {
                        return Conflict<PreDraftSharedSlotResult>(
                            $"Xung đột định danh: label/UID/profile của '{input.DisplayName}' không cùng một identity. Đã chặn ghi share slot.");
                    }
                }
            }

            SessionPlayer? partner = null;
            if (input.ZaloUserId is not null)
            {
                partner = sessionPlayers.FirstOrDefault(player =>
                    NormalizeZaloId(player.PlayerProfile?.ZaloUserId) == input.ZaloUserId);
            }
            partner ??= sessionPlayers.FirstOrDefault(player =>
                ZaloBotIntelligence.Normalize(player.DisplayName) == ZaloBotIntelligence.Normalize(input.DisplayName));

            if (partner is null)
            {
                PlayerProfile? profile = null;
                if (input.ZaloUserId is not null)
                {
                    profile = await db.PlayerProfiles.SingleOrDefaultAsync(item => item.ZaloUserId == input.ZaloUserId);
                    if (profile is null)
                    {
                        profile = new PlayerProfile
                        {
                            ZaloUserId = input.ZaloUserId,
                            DisplayName = input.DisplayName,
                            AvatarUrl = input.AvatarUrl,
                            DefaultRole = PlayerRole.New,
                            DefaultLevel = PlayerLevel.New
                        };
                        db.PlayerProfiles.Add(profile);
                    }
                    else
                    {
                        // Keep the canonical profile label after identity validation.
                        if (!string.IsNullOrWhiteSpace(input.AvatarUrl))
                            profile.AvatarUrl = input.AvatarUrl;
                        profile.DefaultRole ??= PlayerRole.New;
                        profile.DefaultLevel ??= PlayerLevel.New;
                        profile.LastSyncedAt = DateTimeOffset.UtcNow;
                        profile.UpdatedAt = DateTimeOffset.UtcNow;
                    }
                }

                partner = new SessionPlayer
                {
                    SessionId = sessionId,
                    PlayerProfileId = profile?.Id,
                    PlayerProfile = profile,
                    DisplayName = input.DisplayName,
                    AvatarUrl = input.AvatarUrl ?? profile?.AvatarUrl,
                    Gender = profile?.Gender is PlayerGender.Male or PlayerGender.Female
                        ? profile.Gender.Value
                        : PlayerGender.Unknown,
                    Role = profile?.DefaultRole ?? PlayerRole.New,
                    Level = profile?.DefaultLevel ?? PlayerLevel.New,
                    Score = CalculateScore(profile?.DefaultRole ?? PlayerRole.New, profile?.DefaultLevel ?? PlayerLevel.New),
                    IsPresent = true,
                    IsCaptainEligible = false
                };
                db.SessionPlayers.Add(partner);
                sessionPlayers.Add(partner);
                newlyAddedNames.Add(partner.DisplayName);
            }
            else
            {
                partner.IsPresent = true;
            }

            if (partner.Id == anchor.Id)
                return BadRequest<PreDraftSharedSlotResult>("Người chính không thể tự share slot với chính mình.");
            if (addedPlayers.Any(item => item.Id == partner.Id))
                return BadRequest<PreDraftSharedSlotResult>("Danh sách +2 phải gồm hai người khác nhau.");
            if (partner.IsInsideSharedSlot && currentSlot?.Players.All(link => link.SessionPlayerId != partner.Id) != false)
                return BadRequest<PreDraftSharedSlotResult>($"{partner.DisplayName} đang nằm trong một share slot khác.");
            if (currentSlot?.Players.Any(link => link.SessionPlayerId == partner.Id) == true)
                return ServiceResult<PreDraftSharedSlotResult>.Failure(StatusCodes.Status409Conflict, $"{partner.DisplayName} đã share slot với {anchor.DisplayName}.");

            var proposedTogetherIds = (currentSlot?.Players
                    .Select(link => link.SessionPlayerId)
                    .ToList() ?? [])
                .Append(anchor.Id)
                .Concat(addedPlayers.Select(item => item.Id))
                .Append(partner.Id)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            var relationshipError = await ValidatePreDraftRelationshipGraphAsync(
                sessionId,
                captainTeamMap,
                proposedTogetherIds);
            if (relationshipError is not null)
                return BadRequest<PreDraftSharedSlotResult>(relationshipError);

            // Tracked SessionPlayer state can be stale across overlapping requests. Claim durable
            // shared-slot ownership atomically instead of trusting the tracked boolean. The
            // conditional UPDATE is the cross-request authority fence: exactly one transaction
            // can change false -> true; losers fail closed and their transaction is rolled back.
            if (db.Entry(partner).State != EntityState.Added)
            {
                var claimed = await db.SessionPlayers
                    .Where(player => player.Id == partner.Id &&
                                     player.SessionId == sessionId &&
                                     !player.IsInsideSharedSlot)
                    .ExecuteUpdateAsync(updates => updates
                        .SetProperty(player => player.IsInsideSharedSlot, true));
                if (claimed != 1)
                    return Conflict<PreDraftSharedSlotResult>($"{partner.DisplayName} vừa được ghép vào share slot khác; vui lòng tải lại trạng thái.");

                // ExecuteUpdate bypasses the tracker; keep the command-local entity aligned so
                // the later SaveChanges cannot write the stale false value back.
                partner.IsInsideSharedSlot = true;
            }

            addedPlayers.Add(partner);
        }

        var slot = currentSlot ?? new DraftSlot
        {
            SessionId = sessionId,
            Type = DraftSlotType.Shared,
            Role = anchor.Role
        };
        if (currentSlot is null)
        {
            // The anchor owns a shared slot too. Fence a stale/multi-instance request at the
            // durable row before creating any slot/link rows.
            var anchorClaimed = await db.SessionPlayers
                .Where(player => player.Id == anchor.Id &&
                                 player.SessionId == sessionId &&
                                 !player.IsInsideSharedSlot)
                .ExecuteUpdateAsync(updates => updates
                    .SetProperty(player => player.IsInsideSharedSlot, true));
            if (anchorClaimed != 1)
                return Conflict<PreDraftSharedSlotResult>($"{anchor.DisplayName} vừa được ghép vào share slot khác; vui lòng tải lại trạng thái.");

            anchor.IsInsideSharedSlot = true;
            slot.Players.Add(new DraftSlotPlayer
            {
                DraftSlotId = slot.Id,
                SessionPlayerId = anchor.Id,
                SessionPlayer = anchor,
                RotationOrder = 1
            });
            anchor.IsInsideSharedSlot = true;
            db.DraftSlots.Add(slot);
        }
        var nextOrder = slot.Players.Count + 1;
        foreach (var partner in addedPlayers)
        {
            slot.Players.Add(new DraftSlotPlayer
            {
                DraftSlotId = slot.Id,
                SessionPlayerId = partner.Id,
                SessionPlayer = partner,
                RotationOrder = nextOrder++
            });
            partner.IsInsideSharedSlot = true;
        }
        var allSlotPlayers = slot.Players.OrderBy(link => link.RotationOrder).Select(link => link.SessionPlayer).ToList();
        slot.DisplayName = string.Join(" / ", allSlotPlayers.Select(player => player.DisplayName));
        slot.AverageScore = allSlotPlayers.Average(player => player.Score);
        slot.Gender = CombinedGender(allSlotPlayers);
        session.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();

        var presentPlayers = await db.SessionPlayers.CountAsync(player => player.SessionId == sessionId && player.IsPresent);
        var sharedPlayerCount = await db.DraftSlotPlayers
            .CountAsync(link => link.DraftSlot.SessionId == sessionId && link.DraftSlot.Type == DraftSlotType.Shared && link.SessionPlayer.IsPresent);
        var sharedSlotCount = await db.DraftSlots
            .CountAsync(item => item.SessionId == sessionId && item.Type == DraftSlotType.Shared && item.Players.Any(link => link.SessionPlayer.IsPresent));
        var effectiveSlotCount = presentPlayers - sharedPlayerCount + sharedSlotCount;
        var incompleteNames = allSlotPlayers
            .Where(player => player.Gender == PlayerGender.Unknown ||
                             (player.PlayerProfile is not null &&
                              (player.PlayerProfile.Gender is null or PlayerGender.Unknown ||
                               player.PlayerProfile.DefaultRole is null ||
                               player.PlayerProfile.DefaultLevel is null)))
            .Select(player => player.DisplayName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (transaction is not null) await transaction.CommitAsync();
        RestoreCallerPendingState(callerTrackedState);
        committed = true;
        return ServiceResult<PreDraftSharedSlotResult>.Created(new(
            anchor.DisplayName,
            addedPlayers.Select(player => player.DisplayName).ToList(),
            newlyAddedNames,
            slot.DisplayName,
            presentPlayers,
            effectiveSlotCount,
            incompleteNames));
        }
        finally
        {
            if (!committed)
            {
                // Database rollback/disposal does not restore EF tracked values. Restore the exact
                // caller-owned tracker snapshot: this removes new/rejected share entities and values
                // while preserving unrelated Added/Modified/Deleted work that existed before this call.
                RestoreTrackedState(callerTrackedState);
            }
        }
    }

    public async Task<ServiceResult<IReadOnlyList<SessionPlayerResponse>>> GetPlayersAsync(
        string adminUserId,
        string sessionId)
    {
        if (!await IsSessionAdmin(adminUserId, sessionId))
        {
            return NotFound<IReadOnlyList<SessionPlayerResponse>>("Không tìm thấy session.");
        }

        var players = await db.SessionPlayers
            .Include(player => player.PlayerProfile)
            .Where(player => player.SessionId == sessionId)
            .OrderBy(player => player.DisplayName)
            .ToListAsync();

        return ServiceResult<IReadOnlyList<SessionPlayerResponse>>.Success(
            players.Select(ToPlayerResponse).ToList());
    }

    public async Task<ServiceResult<SessionPlayerResponse>> UpdatePlayerAsync(
        string adminUserId,
        string sessionId,
        string playerId,
        UpdatePlayerRequest request)
    {
        var session = await LoadSessionForAdmin(adminUserId, sessionId)
            .Include(item => item.Teams)
            .SingleOrDefaultAsync();
        if (session is null)
        {
            return NotFound<SessionPlayerResponse>("Session not found.");
        }

        if (session.Status is SessionStatus.Drafting or SessionStatus.Finished)
        {
            return BadRequest<SessionPlayerResponse>("Cannot edit players after draft has started.");
        }

        var player = await db.SessionPlayers
            .Include(item => item.PlayerProfile)
            .SingleOrDefaultAsync(item => item.Id == playerId && item.SessionId == sessionId);
        if (player is null)
        {
            return NotFound<SessionPlayerResponse>("Player not found.");
        }

        if (player.IsInsideSharedSlot)
        {
            return BadRequest<SessionPlayerResponse>("Remove the shared slot before editing this player.");
        }

        if (string.IsNullOrWhiteSpace(request.DisplayName))
        {
            return BadRequest<SessionPlayerResponse>("Player name is required.");
        }

        var score = CalculateScore(request.Role, request.Level);
        var captainTeam = session.Teams.SingleOrDefault(team => team.CaptainSessionPlayerId == player.Id);
        var shouldRemoveCaptain = captainTeam is not null && (!request.IsPresent || !request.IsCaptainEligible);

        if (!request.IsPresent && player.IsPresent)
        {
            await DetachPlayerFromTeamPreferenceGroupsAsync(sessionId, player.Id);
        }

        player.DisplayName = request.DisplayName.Trim();
        player.Role = request.Role;
        player.Level = request.Level;
        player.Gender = request.Gender;
        player.Score = score;
        player.IsPresent = request.IsPresent;
        player.IsCaptainEligible = request.IsCaptainEligible;

        if (player.PlayerProfile is not null)
        {
            player.PlayerProfile.DisplayName = player.DisplayName;
            player.PlayerProfile.Gender = request.Gender;
            player.PlayerProfile.DefaultRole = request.Role;
            player.PlayerProfile.DefaultLevel = request.Level;
            player.PlayerProfile.GenderUpdatedAt = DateTimeOffset.UtcNow;
            player.PlayerProfile.GenderUpdatedByUserId = adminUserId;
            player.PlayerProfile.UpdatedAt = DateTimeOffset.UtcNow;
        }

        if (shouldRemoveCaptain && captainTeam is not null)
        {
            captainTeam.CaptainSessionPlayerId = null;
            await RemoveCaptainSlotForPlayer(sessionId, player.Id);
            session.Status = SessionStatus.Setup;
        }
        else if (captainTeam is not null)
        {
            var captainSlot = await db.DraftSlots
                .SingleOrDefaultAsync(slot =>
                    slot.SessionId == sessionId &&
                    slot.IsCaptainSlot &&
                    slot.Players.Any(slotPlayer => slotPlayer.SessionPlayerId == player.Id));
            if (captainSlot is not null)
            {
                captainSlot.DisplayName = player.DisplayName;
                captainSlot.Role = player.Role;
                captainSlot.Gender = player.Gender;
                captainSlot.AverageScore = player.Score;
            }
        }

        session.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();
        if (captainTeam is not null)
        {
            await RecalculateTeamScore(captainTeam.Id);
        }

        return ServiceResult<SessionPlayerResponse>.Success(ToPlayerResponse(player));
    }

    public async Task<ServiceResult<DeleteResponse>> DeletePlayerAsync(
        string adminUserId,
        string sessionId,
        string playerId)
    {
        var session = await LoadSessionForAdmin(adminUserId, sessionId)
            .Include(item => item.Teams)
            .SingleOrDefaultAsync();
        if (session is null)
        {
            return NotFound<DeleteResponse>("Session not found.");
        }

        if (session.Status is SessionStatus.Drafting or SessionStatus.Finished)
        {
            return BadRequest<DeleteResponse>("Cannot delete players after draft has started.");
        }

        var player = await db.SessionPlayers
            .SingleOrDefaultAsync(item => item.Id == playerId && item.SessionId == sessionId);
        if (player is null)
        {
            return NotFound<DeleteResponse>("Player not found.");
        }

        if (player.IsInsideSharedSlot)
        {
            return BadRequest<DeleteResponse>("Remove the shared slot before deleting this player.");
        }

        await DetachPlayerFromTeamPreferenceGroupsAsync(sessionId, player.Id);
        var separationConstraints = await db.TeamSeparationConstraints
            .Where(item => item.SessionId == sessionId &&
                           (item.FirstSessionPlayerId == player.Id || item.SecondSessionPlayerId == player.Id))
            .ToListAsync();
        db.TeamSeparationConstraints.RemoveRange(separationConstraints);

        var captainTeam = session.Teams.SingleOrDefault(team => team.CaptainSessionPlayerId == player.Id);
        if (captainTeam is not null)
        {
            captainTeam.CaptainSessionPlayerId = null;
            await RemoveCaptainSlotForPlayer(sessionId, player.Id);
            session.Status = SessionStatus.Setup;
        }

        db.SessionPlayers.Remove(player);
        session.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();
        if (captainTeam is not null)
        {
            await RecalculateTeamScore(captainTeam.Id);
        }

        return ServiceResult<DeleteResponse>.Success(new DeleteResponse("Player deleted."));
    }

    public async Task<ServiceResult<SharedSlotResponse>> CreateSharedSlotAsync(
        string adminUserId,
        string sessionId,
        CreateSharedSlotRequest request)
    {
        var playerIds = request.SessionPlayerIds.Distinct().ToList();
        if (playerIds.Count < 2)
        {
            return BadRequest<SharedSlotResponse>("Slot thay phiên cần ít nhất 2 người chơi.");
        }

        // This command can share a DbContext with unrelated caller-owned pending work. Isolate
        // durable ownership claims so a losing race cannot leak tracked values into a later save.
        var callerTrackedState = CaptureTrackedState();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var committed = false;
        try
        {
            SuspendCallerPendingState(callerTrackedState);

            var session = await LoadSessionForAdmin(adminUserId, sessionId).SingleOrDefaultAsync();
            if (session is null)
            {
                return NotFound<SharedSlotResponse>("Không tìm thấy session.");
            }

            if (session.Status is SessionStatus.Drafting or SessionStatus.Finished)
            {
                return BadRequest<SharedSlotResponse>("Không thể tạo slot thay phiên sau khi draft đã bắt đầu.");
            }

            var players = await db.SessionPlayers
                .Where(player => player.SessionId == sessionId && playerIds.Contains(player.Id))
                .ToListAsync();

            if (players.Count != playerIds.Count)
            {
                return BadRequest<SharedSlotResponse>("Một hoặc nhiều người chơi không thuộc session này.");
            }

            if (players.Any(player => !player.IsPresent))
            {
                return BadRequest<SharedSlotResponse>("Người chơi phải có mặt và chưa nằm trong slot thay phiên khác.");
            }

            var captainTeamMap = await GetCurrentCaptainTeamMapAsync(sessionId);
            var relationshipError = await ValidatePreDraftRelationshipGraphAsync(
                sessionId,
                captainTeamMap,
                playerIds);
            if (relationshipError is not null)
            {
                return BadRequest<SharedSlotResponse>(relationshipError);
            }

            // Tracked IsInsideSharedSlot can be stale across overlapping requests. Claim each
            // participant against the durable row; a loser rolls back the entire multi-player claim.
            foreach (var player in players)
            {
                var claimed = await db.SessionPlayers
                    .Where(candidate => candidate.Id == player.Id &&
                                        candidate.SessionId == sessionId &&
                                        candidate.IsPresent &&
                                        !candidate.IsInsideSharedSlot)
                    .ExecuteUpdateAsync(updates => updates
                        .SetProperty(candidate => candidate.IsInsideSharedSlot, true));
                if (claimed != 1)
                {
                    return Conflict<SharedSlotResponse>(
                        $"{player.DisplayName} vừa được ghép vào slot thay phiên khác hoặc không còn có mặt; vui lòng tải lại trạng thái.");
                }

                // ExecuteUpdate bypasses EF tracking. Keep command-local state aligned so this
                // SaveChanges cannot overwrite the successful durable claim with stale false.
                player.IsInsideSharedSlot = true;
            }

            var slot = new DraftSlot
            {
                SessionId = sessionId,
                Type = DraftSlotType.Shared,
                DisplayName = string.Join(" / ", players.Select(player => player.DisplayName)),
                Role = request.Role,
                Gender = players.Any(player => player.Gender == PlayerGender.Female)
                    ? PlayerGender.Female
                    : players.Any(player => player.Gender == PlayerGender.Unknown)
                        ? PlayerGender.Unknown
                        : PlayerGender.Male,
                AverageScore = players.Average(player => player.Score)
            };

            for (var index = 0; index < players.Count; index += 1)
            {
                slot.Players.Add(new DraftSlotPlayer
                {
                    DraftSlotId = slot.Id,
                    SessionPlayerId = players[index].Id,
                    SessionPlayer = players[index],
                    RotationOrder = index + 1
                });
            }

            db.DraftSlots.Add(slot);
            session.UpdatedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
            await transaction.CommitAsync();

            RestoreCallerPendingState(callerTrackedState);
            committed = true;
            return ServiceResult<SharedSlotResponse>.Created(ToSharedSlotResponse(slot));
        }
        finally
        {
            if (!committed)
            {
                // Rollback/disposal does not restore EF tracked values changed around ExecuteUpdate.
                RestoreTrackedState(callerTrackedState);
            }
        }
    }

    public async Task<ServiceResult<IReadOnlyList<SharedSlotResponse>>> GetSharedSlotsAsync(
        string adminUserId,
        string sessionId)
    {
        if (!await IsSessionAdmin(adminUserId, sessionId))
        {
            return NotFound<IReadOnlyList<SharedSlotResponse>>("Không tìm thấy session.");
        }

        var sharedSlots = await db.DraftSlots
            .Include(slot => slot.Players.OrderBy(player => player.RotationOrder))
            .ThenInclude(slotPlayer => slotPlayer.SessionPlayer)
            .Where(slot => slot.SessionId == sessionId && slot.Type == DraftSlotType.Shared)
            .OrderBy(slot => slot.DisplayName)
            .ToListAsync();

        return ServiceResult<IReadOnlyList<SharedSlotResponse>>.Success(
            sharedSlots.Select(ToSharedSlotResponse).ToList());
    }

    public async Task<ServiceResult<DeleteResponse>> DeleteSharedSlotAsync(
        string adminUserId,
        string sessionId,
        string slotId)
    {
        var session = await LoadSessionForAdmin(adminUserId, sessionId).SingleOrDefaultAsync();
        if (session is null)
        {
            return NotFound<DeleteResponse>("Session not found.");
        }

        if (session.Status is SessionStatus.Drafting or SessionStatus.Finished)
        {
            return BadRequest<DeleteResponse>("Cannot delete shared slots after draft has started.");
        }

        var slot = await db.DraftSlots
            .Include(item => item.Players)
            .ThenInclude(slotPlayer => slotPlayer.SessionPlayer)
            .SingleOrDefaultAsync(item =>
                item.Id == slotId &&
                item.SessionId == sessionId &&
                item.Type == DraftSlotType.Shared);
        if (slot is null)
        {
            return NotFound<DeleteResponse>("Shared slot not found.");
        }

        if (slot.AssignedTeamId is not null)
        {
            return BadRequest<DeleteResponse>("Cannot delete an assigned shared slot.");
        }

        foreach (var slotPlayer in slot.Players)
        {
            slotPlayer.SessionPlayer.IsInsideSharedSlot = false;
            slotPlayer.SessionPlayer.IsCaptainEligible = true;
        }

        db.DraftSlotPlayers.RemoveRange(slot.Players);
        db.DraftSlots.Remove(slot);
        session.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();

        return ServiceResult<DeleteResponse>.Success(new DeleteResponse("Shared slot deleted."));
    }

    public async Task<ServiceResult<IReadOnlyList<TeamPreferenceGroupResponse>>> GetTeamPreferenceGroupsAsync(
        string adminUserId,
        string sessionId)
    {
        if (!await IsSessionAdmin(adminUserId, sessionId))
        {
            return NotFound<IReadOnlyList<TeamPreferenceGroupResponse>>("Không tìm thấy session.");
        }

        var groups = await db.TeamPreferenceGroups
            .Include(group => group.Players.OrderBy(player => player.RotationOrder))
            .ThenInclude(groupPlayer => groupPlayer.SessionPlayer)
            .Where(group => group.SessionId == sessionId)
            .OrderBy(group => group.CreatedAt)
            .ToListAsync();

        return ServiceResult<IReadOnlyList<TeamPreferenceGroupResponse>>.Success(
            groups.Select(ToTeamPreferenceGroupResponse).ToList());
    }

    public async Task<ServiceResult<TeamPreferenceGroupResponse>> CreateTeamPreferenceGroupAsync(
        string adminUserId,
        string sessionId,
        CreateTeamPreferenceGroupRequest request)
    {
        var playerIds = request.SessionPlayerIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct()
            .ToList();
        var preview = await BuildTeamPreferencePreviewAsync(adminUserId, sessionId, playerIds);
        if (!preview.IsSuccess || preview.Value is null)
            return ServiceResult<TeamPreferenceGroupResponse>.Failure(preview.StatusCode, preview.Error!);
        return await ApplyTeamPreferencePreviewAsync(adminUserId, preview.Value);
    }

    public async Task<ServiceResult<TeamPreferencePreview>> PreviewTeamPreferenceGroupFromBotAsync(
        string adminUserId,
        string sessionId,
        IReadOnlyList<ShareSlotParticipantInput> participantInputs)
        => await PreviewTeamRelationshipFromBotAsync(
            adminUserId,
            sessionId,
            participantInputs,
            ZaloTeamRelationshipKind.Together,
            ZaloTeamRelationshipOperation.Set);

    public async Task<ServiceResult<TeamPreferencePreview>> PreviewTeamRelationshipFromBotAsync(
        string adminUserId,
        string sessionId,
        IReadOnlyList<ShareSlotParticipantInput> participantInputs,
        ZaloTeamRelationshipKind relation,
        ZaloTeamRelationshipOperation operation)
    {
        var session = await LoadSessionForAdmin(adminUserId, sessionId).SingleOrDefaultAsync();
        if (session is null)
            return NotFound<TeamPreferencePreview>("Không tìm thấy session.");
        if (session.Status is SessionStatus.Drafting or SessionStatus.Finished or SessionStatus.Cancelled)
            return BadRequest<TeamPreferencePreview>("Đội hình đã bắt đầu draft nên không thể thay đổi yêu cầu xếp team.");
        if (session.StartTime is not null && session.StartTime <= DateTimeOffset.UtcNow)
            return BadRequest<TeamPreferencePreview>("Trận đã bắt đầu hoặc đã qua giờ nên không thể thay đổi yêu cầu xếp team.");
        if (relation == ZaloTeamRelationshipKind.Unknown)
            return BadRequest<TeamPreferencePreview>("Chưa xác định được bạn muốn chung team hay khác team.");
        if (operation is ZaloTeamRelationshipOperation.Unknown or ZaloTeamRelationshipOperation.Query)
            return BadRequest<TeamPreferencePreview>("Câu hỏi về quan hệ team không tạo thay đổi dữ liệu.");

        var inputs = participantInputs
            .Where(input => !string.IsNullOrWhiteSpace(input.DisplayName) || !string.IsNullOrWhiteSpace(input.ZaloUserId))
            .Take(12)
            .ToList();
        if (inputs.Count < 2)
            return BadRequest<TeamPreferencePreview>("Cần xác định ít nhất hai người trong yêu cầu xếp team.");
        if (relation == ZaloTeamRelationshipKind.Apart && inputs.Count != 2)
            return BadRequest<TeamPreferencePreview>("Yêu cầu khác team phải xác định đúng hai người.");
        if (operation is ZaloTeamRelationshipOperation.Clear or ZaloTeamRelationshipOperation.Change && inputs.Count != 2)
            return BadRequest<TeamPreferencePreview>("Bỏ hoặc đổi quan hệ team hiện chỉ áp dụng cho đúng hai người để tránh thay đổi nhầm cả nhóm.");

        var players = await db.SessionPlayers
            .Include(player => player.PlayerProfile)
            .Where(player => player.SessionId == sessionId && player.IsPresent)
            .ToListAsync();
        var resolvedPlayers = new List<SessionPlayer>();
        foreach (var input in inputs)
        {
            var resolved = !string.IsNullOrWhiteSpace(input.ZaloUserId)
                ? ResolveProfilePlayer(players, input.DisplayName, input.ZaloUserId, null)
                : ResolveSessionPlayer(players, input.DisplayName);
            if (resolved.Player is null)
                return BadRequest<TeamPreferencePreview>(resolved.Error!);
            if (resolvedPlayers.All(player => player.Id != resolved.Player.Id))
                resolvedPlayers.Add(resolved.Player);
        }
        if (resolvedPlayers.Count < 2)
            return BadRequest<TeamPreferencePreview>("Những người trong yêu cầu phải là các thành viên khác nhau.");
        if (relation == ZaloTeamRelationshipKind.Apart && resolvedPlayers.Count != 2)
            return BadRequest<TeamPreferencePreview>("Yêu cầu khác team phải xác định đúng hai thành viên khác nhau.");

        var playerIds = resolvedPlayers.Select(player => player.Id).ToList();
        return relation == ZaloTeamRelationshipKind.Apart
            ? await BuildTeamSeparationPreviewAsync(adminUserId, sessionId, playerIds, operation)
            : await BuildTeamPreferencePreviewAsync(adminUserId, sessionId, playerIds, operation);
    }

    internal Task<ServiceResult<TeamPreferencePreview>> PreviewTeamRelationshipByIdsAsync(
        string adminUserId, string sessionId, IReadOnlyList<string> playerIds,
        ZaloTeamRelationshipKind relation, ZaloTeamRelationshipOperation operation) =>
        relation == ZaloTeamRelationshipKind.Apart
            ? BuildTeamSeparationPreviewAsync(adminUserId, sessionId, playerIds, operation)
            : BuildTeamPreferencePreviewAsync(adminUserId, sessionId, playerIds, operation);

    public async Task<ServiceResult<TeamPreferenceGroupResponse>> CreateTeamPreferenceGroupFromBotAsync(
        string adminUserId,
        string sessionId,
        IReadOnlyList<ShareSlotParticipantInput> participantInputs)
    {
        var preview = await PreviewTeamPreferenceGroupFromBotAsync(adminUserId, sessionId, participantInputs);
        if (!preview.IsSuccess || preview.Value is null)
            return ServiceResult<TeamPreferenceGroupResponse>.Failure(preview.StatusCode, preview.Error!);
        return await ApplyTeamPreferencePreviewAsync(adminUserId, preview.Value);
    }

    public async Task<ServiceResult<TeamPreferenceGroupResponse>> ApplyTeamPreferencePreviewAsync(
        string adminUserId,
        TeamPreferencePreview preview)
    {
        if (preview.Relation != ZaloTeamRelationshipKind.Together)
            return BadRequest<TeamPreferenceGroupResponse>("Preview này không phải yêu cầu chung team.");
        var refreshed = await BuildTeamPreferencePreviewAsync(
            adminUserId,
            preview.SessionId,
            preview.SessionPlayerIds,
            preview.Operation);
        if (!refreshed.IsSuccess || refreshed.Value is null)
            return ServiceResult<TeamPreferenceGroupResponse>.Failure(refreshed.StatusCode, refreshed.Error!);
        if (!refreshed.Value.IsFeasible)
            return BadRequest<TeamPreferenceGroupResponse>(refreshed.Value.BlockingReason ?? "Nhóm này không thể xếp chung team.");
        if (!string.Equals(refreshed.Value.StateToken, preview.StateToken, StringComparison.Ordinal))
        {
            return Conflict<TeamPreferenceGroupResponse>(
                "Danh sách, share slot hoặc nhóm chung team đã thay đổi sau lúc xem trước. Hãy gửi lại yêu cầu để bot tính phương án mới.");
        }
        if (refreshed.Value.AlreadyGrouped && refreshed.Value.ExistingGroupIds.Count == 1)
        {
            var existing = await db.TeamPreferenceGroups
                .Include(group => group.Players.OrderBy(link => link.RotationOrder))
                .ThenInclude(link => link.SessionPlayer)
                .SingleAsync(group => group.Id == refreshed.Value.ExistingGroupIds[0]);
            return ServiceResult<TeamPreferenceGroupResponse>.Success(ToTeamPreferenceGroupResponse(existing));
        }

        var session = await LoadSessionForAdmin(adminUserId, preview.SessionId).SingleAsync();
        await using var transaction = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync()
            : null;
        var oldGroups = await db.TeamPreferenceGroups
            .Include(group => group.Players)
            .Where(group => preview.ExistingGroupIds.Contains(group.Id))
            .ToListAsync();
        if (oldGroups.Count > 0)
        {
            db.TeamPreferenceGroupPlayers.RemoveRange(oldGroups.SelectMany(group => group.Players));
            db.TeamPreferenceGroups.RemoveRange(oldGroups);
            await db.SaveChangesAsync();
        }

        var players = await db.SessionPlayers
            .Where(player => preview.SessionPlayerIds.Contains(player.Id))
            .ToListAsync();
        var playerById = players.ToDictionary(player => player.Id, StringComparer.Ordinal);
        var group = new TeamPreferenceGroup { SessionId = preview.SessionId };
        for (var index = 0; index < preview.SessionPlayerIds.Count; index += 1)
        {
            var playerId = preview.SessionPlayerIds[index];
            group.Players.Add(new TeamPreferenceGroupPlayer
            {
                TeamPreferenceGroupId = group.Id,
                SessionPlayerId = playerId,
                SessionPlayer = playerById[playerId],
                RotationOrder = index + 1
            });
        }
        db.TeamPreferenceGroups.Add(group);
        session.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();
        if (transaction is not null)
            await transaction.CommitAsync();

        return ServiceResult<TeamPreferenceGroupResponse>.Created(ToTeamPreferenceGroupResponse(group));
    }

    public async Task<ServiceResult<TeamRelationshipApplyResult>> ApplyTeamRelationshipPreviewAsync(
        string adminUserId,
        TeamPreferencePreview preview)
    {
        if (preview.Relation == ZaloTeamRelationshipKind.Unknown ||
            preview.Operation is ZaloTeamRelationshipOperation.Unknown or ZaloTeamRelationshipOperation.Query)
            return BadRequest<TeamRelationshipApplyResult>("Yêu cầu này không phải mutation quan hệ team hợp lệ.");

        if (preview.Relation == ZaloTeamRelationshipKind.Together)
        {
            var refreshed = await BuildTeamPreferencePreviewAsync(
                adminUserId,
                preview.SessionId,
                preview.SessionPlayerIds,
                preview.Operation);
            if (!refreshed.IsSuccess || refreshed.Value is null)
                return ServiceResult<TeamRelationshipApplyResult>.Failure(refreshed.StatusCode, refreshed.Error!);
            if (!string.Equals(refreshed.Value.StateToken, preview.StateToken, StringComparison.Ordinal))
                return Conflict<TeamRelationshipApplyResult>("Quan hệ team hoặc danh sách người chơi đã thay đổi sau lúc xem trước. Hãy gửi lại yêu cầu.");
            if (!refreshed.Value.IsFeasible)
                return BadRequest<TeamRelationshipApplyResult>(refreshed.Value.BlockingReason ?? "Không thể áp dụng yêu cầu chung team.");

            if (preview.Operation == ZaloTeamRelationshipOperation.Clear)
            {
                var exactGroups = await db.TeamPreferenceGroups
                    .Include(group => group.Players)
                    .Where(group => group.SessionId == preview.SessionId &&
                                    group.Players.Count == 2 &&
                                    group.Players.All(link => preview.SessionPlayerIds.Contains(link.SessionPlayerId)))
                    .ToListAsync();
                if (exactGroups.Count > 0)
                {
                    db.TeamPreferenceGroupPlayers.RemoveRange(exactGroups.SelectMany(group => group.Players));
                    db.TeamPreferenceGroups.RemoveRange(exactGroups);
                    (await LoadSessionForAdmin(adminUserId, preview.SessionId).SingleAsync()).UpdatedAt = DateTimeOffset.UtcNow;
                    await db.SaveChangesAsync();
                }
                return ServiceResult<TeamRelationshipApplyResult>.Success(new(
                    ZaloTeamRelationshipKind.Together,
                    preview.Operation,
                    preview.PlayerNames,
                    exactGroups.Count > 0));
            }

            var applyPreview = refreshed.Value;
            if (preview.Operation == ZaloTeamRelationshipOperation.Change && preview.SessionPlayerIds.Count == 2)
            {
                await using var transaction = db.Database.CurrentTransaction is null
                    ? await db.Database.BeginTransactionAsync()
                    : null;
                var pair = OrderPlayerPair(preview.SessionPlayerIds[0], preview.SessionPlayerIds[1]);
                await db.TeamSeparationConstraints
                    .Where(item => item.SessionId == preview.SessionId &&
                                   item.FirstSessionPlayerId == pair.First &&
                                   item.SecondSessionPlayerId == pair.Second)
                    .ExecuteDeleteAsync();
                var afterChange = await BuildTeamPreferencePreviewAsync(
                    adminUserId,
                    preview.SessionId,
                    preview.SessionPlayerIds,
                    preview.Operation);
                if (!afterChange.IsSuccess || afterChange.Value is null)
                    return ServiceResult<TeamRelationshipApplyResult>.Failure(afterChange.StatusCode, afterChange.Error!);
                applyPreview = afterChange.Value;
                var beforeCount = await db.TeamPreferenceGroups.CountAsync(group => group.SessionId == preview.SessionId);
                var applied = await ApplyTeamPreferencePreviewAsync(adminUserId, applyPreview);
                if (!applied.IsSuccess || applied.Value is null)
                    return ServiceResult<TeamRelationshipApplyResult>.Failure(applied.StatusCode, applied.Error!);
                var afterCount = await db.TeamPreferenceGroups.CountAsync(group => group.SessionId == preview.SessionId);
                if (transaction is not null) await transaction.CommitAsync();
                return ServiceResult<TeamRelationshipApplyResult>.Success(new(
                    ZaloTeamRelationshipKind.Together,
                    preview.Operation,
                    applied.Value.PlayerNames,
                    afterCount != beforeCount || !refreshed.Value.AlreadyApplied));
            }

            var unchangedBeforeCount = await db.TeamPreferenceGroups.CountAsync(group => group.SessionId == preview.SessionId);
            var unchangedApplied = await ApplyTeamPreferencePreviewAsync(adminUserId, applyPreview);
            if (!unchangedApplied.IsSuccess || unchangedApplied.Value is null)
                return ServiceResult<TeamRelationshipApplyResult>.Failure(unchangedApplied.StatusCode, unchangedApplied.Error!);
            var unchangedAfterCount = await db.TeamPreferenceGroups.CountAsync(group => group.SessionId == preview.SessionId);
            return ServiceResult<TeamRelationshipApplyResult>.Success(new(
                ZaloTeamRelationshipKind.Together,
                preview.Operation,
                unchangedApplied.Value.PlayerNames,
                unchangedAfterCount != unchangedBeforeCount || !refreshed.Value.AlreadyApplied));
        }

        var separation = await BuildTeamSeparationPreviewAsync(
            adminUserId,
            preview.SessionId,
            preview.SessionPlayerIds,
            preview.Operation);
        if (!separation.IsSuccess || separation.Value is null)
            return ServiceResult<TeamRelationshipApplyResult>.Failure(separation.StatusCode, separation.Error!);
        if (!string.Equals(separation.Value.StateToken, preview.StateToken, StringComparison.Ordinal))
            return Conflict<TeamRelationshipApplyResult>("Quan hệ team hoặc danh sách người chơi đã thay đổi sau lúc xem trước. Hãy gửi lại yêu cầu.");
        if (!separation.Value.IsFeasible)
            return BadRequest<TeamRelationshipApplyResult>(separation.Value.BlockingReason ?? "Không thể áp dụng yêu cầu khác team.");

        var pairIds = OrderPlayerPair(preview.SessionPlayerIds[0], preview.SessionPlayerIds[1]);
        var existing = await db.TeamSeparationConstraints
            .SingleOrDefaultAsync(item => item.SessionId == preview.SessionId &&
                                          item.FirstSessionPlayerId == pairIds.First &&
                                          item.SecondSessionPlayerId == pairIds.Second);
        var changed = false;
        if (preview.Operation == ZaloTeamRelationshipOperation.Clear)
        {
            if (existing is not null)
            {
                db.TeamSeparationConstraints.Remove(existing);
                changed = true;
            }
        }
        else
        {
            if (preview.Operation == ZaloTeamRelationshipOperation.Change)
            {
                var exactGroup = await db.TeamPreferenceGroups
                    .Include(group => group.Players)
                    .SingleOrDefaultAsync(group => group.SessionId == preview.SessionId &&
                                                   group.Players.Count == 2 &&
                                                   group.Players.All(link => preview.SessionPlayerIds.Contains(link.SessionPlayerId)));
                if (exactGroup is not null)
                {
                    db.TeamPreferenceGroupPlayers.RemoveRange(exactGroup.Players);
                    db.TeamPreferenceGroups.Remove(exactGroup);
                    changed = true;
                }
            }
            if (existing is null)
            {
                db.TeamSeparationConstraints.Add(new TeamSeparationConstraint
                {
                    SessionId = preview.SessionId,
                    FirstSessionPlayerId = pairIds.First,
                    SecondSessionPlayerId = pairIds.Second
                });
                changed = true;
            }
        }
        if (changed)
        {
            (await LoadSessionForAdmin(adminUserId, preview.SessionId).SingleAsync()).UpdatedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
        }
        return ServiceResult<TeamRelationshipApplyResult>.Success(new(
            ZaloTeamRelationshipKind.Apart,
            preview.Operation,
            preview.PlayerNames,
            changed));
    }

    public async Task<ServiceResult<DeleteResponse>> DeleteTeamPreferenceGroupAsync(
        string adminUserId,
        string sessionId,
        string groupId)
    {
        var session = await LoadSessionForAdmin(adminUserId, sessionId).SingleOrDefaultAsync();
        if (session is null)
        {
            return NotFound<DeleteResponse>("Không tìm thấy session.");
        }

        if (session.Status is SessionStatus.Drafting or SessionStatus.Finished or SessionStatus.Cancelled)
        {
            return BadRequest<DeleteResponse>("Không thể xóa nhóm muốn chung team sau khi draft đã bắt đầu.");
        }
        if (session.StartTime is not null && session.StartTime <= DateTimeOffset.UtcNow)
        {
            return BadRequest<DeleteResponse>("Trận đã bắt đầu hoặc đã qua giờ nên không thể thay đổi yêu cầu xếp team.");
        }

        var group = await db.TeamPreferenceGroups
            .Include(item => item.Players)
            .SingleOrDefaultAsync(item => item.Id == groupId && item.SessionId == sessionId);
        if (group is null)
        {
            return NotFound<DeleteResponse>("Không tìm thấy nhóm muốn chung team.");
        }

        db.TeamPreferenceGroupPlayers.RemoveRange(group.Players);
        db.TeamPreferenceGroups.Remove(group);
        session.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();

        return ServiceResult<DeleteResponse>.Success(new DeleteResponse("Đã xóa nhóm muốn chung team."));
    }

    public async Task<ServiceResult<CaptainsResponse>> AutoSelectCaptainsAsync(
        string adminUserId,
        string sessionId)
    {
        var eligiblePlayers = await GetCaptainEligiblePlayers(adminUserId, sessionId);
        if (eligiblePlayers is null)
        {
            return NotFound<CaptainsResponse>("Không tìm thấy session.");
        }

        if (eligiblePlayers.Count < 3)
        {
            return BadRequest<CaptainsResponse>("Cần ít nhất 3 người chơi hợp lệ để chọn đại diện.");
        }

        var captains = PickBalancedCaptains(eligiblePlayers);
        return await ApplyCaptainsAsync(adminUserId, sessionId, captains.Select(player => player.Id).ToList());
    }

    public async Task<ServiceResult<CaptainsResponse>> SetManualCaptainsAsync(
        string adminUserId,
        string sessionId,
        ManualCaptainsRequest request)
    {
        return await ApplyCaptainsAsync(adminUserId, sessionId, request.CaptainSessionPlayerIds.ToList());
    }

    public async Task<ServiceResult<CaptainsResponse>> GetCaptainsAsync(
        string adminUserId,
        string sessionId)
    {
        var session = await LoadSessionForAdmin(adminUserId, sessionId)
            .Include(item => item.Teams)
            .ThenInclude(team => team.CaptainSessionPlayer)
            .SingleOrDefaultAsync();

        if (session is null)
        {
            return NotFound<CaptainsResponse>("Không tìm thấy session.");
        }

        return ServiceResult<CaptainsResponse>.Success(ToCaptainsResponse(session.Teams));
    }

    public async Task<ServiceResult<DraftStateResponse>> StartDraftAsync(
        string adminUserId,
        string sessionId)
    {
        return await StartDraftRunAsync(adminUserId, sessionId, allowRestart: false);
    }

    public async Task<ServiceResult<DraftStateResponse>> ResetDraftAsync(
        string adminUserId,
        string sessionId)
    {
        return await StartDraftRunAsync(adminUserId, sessionId, allowRestart: true);
    }

    public async Task<ServiceResult<DraftStateResponse>> AutoRunDraftAsync(
        string adminUserId,
        string sessionId,
        bool restart = false,
        string? expectedReadinessFingerprint = null)
    {
        var leaseToken = Guid.NewGuid().ToString("n");
        var now = DateTimeOffset.UtcNow;
        var currentLease = await db.MatchSessions.AsNoTracking()
            .Where(session => session.Id == sessionId && session.AdminUserId == adminUserId)
            .Select(session => new { session.BotActionLeaseToken, session.BotActionLeaseUntil })
            .SingleOrDefaultAsync();
        if (currentLease is null)
            return NotFound<DraftStateResponse>("Không tìm thấy session.");
        if (currentLease.BotActionLeaseUntil is not null && currentLease.BotActionLeaseUntil >= now)
            return ServiceResult<DraftStateResponse>.Failure(StatusCodes.Status409Conflict, "Đang có một thao tác draft khác chạy cho buổi này.");
        var claimed = await db.MatchSessions
            .Where(session => session.Id == sessionId &&
                              session.AdminUserId == adminUserId &&
                              session.BotActionLeaseToken == currentLease.BotActionLeaseToken)
            .ExecuteUpdateAsync(updates => updates
                .SetProperty(session => session.BotActionLeaseToken, leaseToken)
                .SetProperty(session => session.BotActionLeaseName, "AutoDraft")
                .SetProperty(session => session.BotActionLeaseUntil, now.AddMinutes(5)));
        if (claimed == 0)
            return ServiceResult<DraftStateResponse>.Failure(StatusCodes.Status409Conflict, "Đang có một thao tác draft khác chạy cho buổi này.");

        try
        {
            var session = await db.MatchSessions.AsNoTracking().SingleAsync(item => item.Id == sessionId);
            if (session.Status == SessionStatus.Cancelled)
                return BadRequest<DraftStateResponse>("Session đã bị huỷ.");
            if (expectedReadinessFingerprint is not null)
            {
                var readiness = await new ZaloDraftReadinessService(db).BuildAsync(sessionId);
                if (restart || readiness?.State != ZaloDraftReadinessState.Ready ||
                    !readiness.CanEscalate || readiness.Fingerprint != expectedReadinessFingerprint)
                    return Conflict<DraftStateResponse>("Danh sách hoặc trạng thái trận đã đổi sau xác nhận. Chưa chạy draft.");
            }
            var incompleteNames = await db.SessionPlayers.AsNoTracking()
                .Where(player => player.SessionId == sessionId && player.IsPresent &&
                                 (player.Gender == PlayerGender.Unknown ||
                                  (player.PlayerProfile != null &&
                                   (player.PlayerProfile.Gender == null ||
                                    player.PlayerProfile.Gender == PlayerGender.Unknown ||
                                    player.PlayerProfile.DefaultRole == null ||
                                    player.PlayerProfile.DefaultLevel == null))))
                .OrderBy(player => player.DisplayName)
                .Select(player => player.DisplayName)
                .Take(10)
                .ToListAsync();
            if (incompleteNames.Count > 0)
                return BadRequest<DraftStateResponse>(
                    $"Chưa thể draft vì chưa xác nhận hồ sơ: {string.Join(", ", incompleteNames)}. Cần cập nhật ít nhất giới tính; vị trí/trình độ có thể giữ Người mới/Mới.");

            if (restart)
            {
                if (session.Status is not (SessionStatus.Drafting or SessionStatus.Finished))
                    return BadRequest<DraftStateResponse>("Chỉ có thể draft lại khi draft đang chạy hoặc đã hoàn tất.");
                var reset = await ResetDraftAsync(adminUserId, sessionId);
                if (!reset.IsSuccess) return reset;
            }
            else if (session.Status is SessionStatus.Setup or SessionStatus.CaptainSelection)
            {
                var captains = await GetCaptainsAsync(adminUserId, sessionId);
                if (!captains.IsSuccess || captains.Value is null || captains.Value.Captains.Count != session.TeamCount)
                {
                    var selected = await AutoSelectCaptainsAsync(adminUserId, sessionId);
                    if (!selected.IsSuccess)
                        return ServiceResult<DraftStateResponse>.Failure(selected.StatusCode, selected.Error!);
                }
                var started = await StartDraftAsync(adminUserId, sessionId);
                if (!started.IsSuccess) return started;
            }

            for (var pick = 0; pick < 200; pick += 1)
            {
                var state = await GetDraftStateAsync(adminUserId, sessionId);
                if (!state.IsSuccess || state.Value is null) return state;
                if (state.Value.SessionStatus == SessionStatus.Finished) return state;
                if (state.Value.SessionStatus != SessionStatus.Drafting)
                    return BadRequest<DraftStateResponse>("Session chưa sẵn sàng để tự draft.");
                var availableBags = state.Value.Bags.Where(bag => !bag.IsOpened).ToList();
                if (availableBags.Count == 0)
                    return ServiceResult<DraftStateResponse>.Failure(StatusCodes.Status409Conflict, "Không tìm thấy túi hợp lệ cho lượt draft hiện tại.");
                var bag = availableBags[Random.Shared.Next(availableBags.Count)];
                var opened = await OpenBagAsync(adminUserId, sessionId, bag.Id);
                if (!opened.IsSuccess)
                    return ServiceResult<DraftStateResponse>.Failure(opened.StatusCode, opened.Error!);
                // OpenBagAsync uses ExecuteUpdate for optimistic concurrency. Clear tracked
                // bag/slot entities so the next automatic pick cannot reuse stale IsOpened or
                // AssignedTeamId values from this DbContext.
                db.ChangeTracker.Clear();
            }
            return ServiceResult<DraftStateResponse>.Failure(StatusCodes.Status409Conflict, "Auto draft vượt quá giới hạn 200 lượt, đã dừng để bảo vệ dữ liệu.");
        }
        finally
        {
            await db.MatchSessions
                .Where(session => session.Id == sessionId && session.BotActionLeaseToken == leaseToken)
                .ExecuteUpdateAsync(updates => updates
                    .SetProperty(session => session.BotActionLeaseToken, (string?)null)
                    .SetProperty(session => session.BotActionLeaseName, (string?)null)
                    .SetProperty(session => session.BotActionLeaseUntil, (DateTimeOffset?)null));
        }
    }

    public async Task<ServiceResult<SwapDraftPlayersResult>> SwapDraftPlayersAsync(
        string adminUserId,
        string sessionId,
        string firstPlayerReference,
        string secondPlayerReference)
    {
        var leaseToken = Guid.NewGuid().ToString("n");
        var now = DateTimeOffset.UtcNow;
        var currentLease = await db.MatchSessions.AsNoTracking()
            .Where(session => session.Id == sessionId && session.AdminUserId == adminUserId)
            .Select(session => new { session.BotActionLeaseToken, session.BotActionLeaseUntil })
            .SingleOrDefaultAsync();
        if (currentLease is null)
            return NotFound<SwapDraftPlayersResult>("Không tìm thấy session.");
        if (currentLease.BotActionLeaseUntil is not null && currentLease.BotActionLeaseUntil >= now)
            return ServiceResult<SwapDraftPlayersResult>.Failure(StatusCodes.Status409Conflict, "Đang có thao tác khác cập nhật đội hình này.");
        var claimed = await db.MatchSessions
            .Where(session => session.Id == sessionId &&
                              session.AdminUserId == adminUserId &&
                              session.BotActionLeaseToken == currentLease.BotActionLeaseToken)
            .ExecuteUpdateAsync(updates => updates
                .SetProperty(session => session.BotActionLeaseToken, leaseToken)
                .SetProperty(session => session.BotActionLeaseName, "SwapDraftPlayers")
                .SetProperty(session => session.BotActionLeaseUntil, now.AddMinutes(2)));
        if (claimed == 0)
            return ServiceResult<SwapDraftPlayersResult>.Failure(StatusCodes.Status409Conflict, "Đang có thao tác khác cập nhật đội hình này.");

        try
        {
            var session = await db.MatchSessions.AsNoTracking().SingleAsync(item => item.Id == sessionId);
            if (session.Status != SessionStatus.Finished)
                return BadRequest<SwapDraftPlayersResult>("Chỉ đổi vị trí thành viên sau khi draft đã hoàn tất.");

            var slots = await db.DraftSlots
                .Include(slot => slot.AssignedTeam)
                .Include(slot => slot.Players)
                .ThenInclude(link => link.SessionPlayer)
                .Where(slot => slot.SessionId == sessionId && slot.AssignedTeamId != null)
                .ToListAsync();
            var first = ResolveDraftPlayerSlot(slots, firstPlayerReference);
            if (first.Match is null)
                return BadRequest<SwapDraftPlayersResult>(first.Error!);
            var second = ResolveDraftPlayerSlot(slots, secondPlayerReference);
            if (second.Match is null)
                return BadRequest<SwapDraftPlayersResult>(second.Error!);

            if (first.Match.Slot.Id == second.Match.Slot.Id)
                return BadRequest<SwapDraftPlayersResult>("Hai người đang ở cùng một slot nên không cần đổi.");
            if (first.Match.Slot.AssignedTeamId == second.Match.Slot.AssignedTeamId)
                return BadRequest<SwapDraftPlayersResult>("Hai người đang ở cùng một team nên không cần đổi.");
            if (first.Match.Slot.IsCaptainSlot || second.Match.Slot.IsCaptainSlot)
                return BadRequest<SwapDraftPlayersResult>("Bot không tự đổi captain. Hãy draft lại hoặc chỉnh captain trên web.");
            if (first.Match.Slot.Type == DraftSlotType.Shared || second.Match.Slot.Type == DraftSlotType.Shared)
                return BadRequest<SwapDraftPlayersResult>("Một trong hai người thuộc slot ghép/thay phiên; bot không tách slot để tránh làm sai đội hình.");

            var firstTeamId = first.Match.Slot.AssignedTeamId!;
            var secondTeamId = second.Match.Slot.AssignedTeamId!;
            var firstTeamName = first.Match.Slot.AssignedTeam!.Name;
            var secondTeamName = second.Match.Slot.AssignedTeam!.Name;
            var teamOverrides = new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [first.Match.PlayerId] = secondTeamId,
                [second.Match.PlayerId] = firstTeamId
            };
            var relationshipError = await ValidateAssignedTeamRelationshipsAsync(
                sessionId,
                slots,
                teamOverrides);
            if (relationshipError is not null)
                return BadRequest<SwapDraftPlayersResult>(relationshipError);
            first.Match.Slot.AssignedTeamId = secondTeamId;
            second.Match.Slot.AssignedTeamId = firstTeamId;
            await db.SaveChangesAsync();
            await RecalculateTeamScore(firstTeamId);
            await RecalculateTeamScore(secondTeamId);

            var state = await GetDraftStateAsync(adminUserId, sessionId);
            if (!state.IsSuccess || state.Value is null)
                return ServiceResult<SwapDraftPlayersResult>.Failure(state.StatusCode, state.Error!);
            return ServiceResult<SwapDraftPlayersResult>.Success(new(
                first.Match.PlayerName,
                firstTeamName,
                second.Match.PlayerName,
                secondTeamName,
                state.Value));
        }
        finally
        {
            await db.MatchSessions
                .Where(session => session.Id == sessionId && session.BotActionLeaseToken == leaseToken)
                .ExecuteUpdateAsync(updates => updates
                    .SetProperty(session => session.BotActionLeaseToken, (string?)null)
                    .SetProperty(session => session.BotActionLeaseName, (string?)null)
                    .SetProperty(session => session.BotActionLeaseUntil, (DateTimeOffset?)null));
        }
    }

    public async Task<ServiceResult<TeamRebalancePlan>> PreviewTeamRebalanceAsync(
        string adminUserId,
        string sessionId,
        int firstTeamOrdinal,
        int secondTeamOrdinal,
        CancellationToken cancellationToken = default)
    {
        var session = await db.MatchSessions.AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == sessionId && item.AdminUserId == adminUserId, cancellationToken);
        if (session is null) return NotFound<TeamRebalancePlan>("Không tìm thấy session.");
        if (session.Status != SessionStatus.Finished)
            return BadRequest<TeamRebalancePlan>("Chỉ cân bằng lại team sau khi draft đã hoàn tất.");

        var teams = await db.Teams.AsNoTracking()
            .Where(team => team.SessionId == sessionId)
            .OrderBy(team => team.Name)
            .ToListAsync(cancellationToken);
        if (firstTeamOrdinal < 1 || secondTeamOrdinal < 1 ||
            firstTeamOrdinal > teams.Count || secondTeamOrdinal > teams.Count ||
            firstTeamOrdinal == secondTeamOrdinal)
        {
            return BadRequest<TeamRebalancePlan>($"Buổi này có {teams.Count} team; hãy chọn hai team khác nhau trong phạm vi đó.");
        }

        var firstTeam = teams[firstTeamOrdinal - 1];
        var secondTeam = teams[secondTeamOrdinal - 1];
        var selectedTeamIds = new[] { firstTeam.Id, secondTeam.Id };
        var allAssignedSlots = await db.DraftSlots.AsNoTracking()
            .Include(slot => slot.Players)
            .Where(slot => slot.SessionId == sessionId && slot.AssignedTeamId != null)
            .OrderBy(slot => slot.Id)
            .ToListAsync(cancellationToken);
        var slots = allAssignedSlots
            .Where(slot => selectedTeamIds.Contains(slot.AssignedTeamId))
            .ToList();
        var firstSlots = slots.Where(slot => slot.AssignedTeamId == firstTeam.Id).ToList();
        var secondSlots = slots.Where(slot => slot.AssignedTeamId == secondTeam.Id).ToList();
        if (firstSlots.Count == 0 || secondSlots.Count == 0)
            return BadRequest<TeamRebalancePlan>("Một trong hai team chưa có đội hình để cân bằng.");

        var preferenceLinks = await db.TeamPreferenceGroupPlayers.AsNoTracking()
            .Where(link => db.TeamPreferenceGroups
                .Where(group => group.SessionId == sessionId)
                .Select(group => group.Id)
                .Contains(link.TeamPreferenceGroupId))
            .Select(link => new { link.TeamPreferenceGroupId, link.SessionPlayerId })
            .ToListAsync(cancellationToken);
        var preferenceByPlayer = preferenceLinks
            .GroupBy(link => link.SessionPlayerId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Select(link => link.TeamPreferenceGroupId).First(), StringComparer.Ordinal);
        var preferenceKeyBySlot = slots.ToDictionary(
            slot => slot.Id,
            slot => slot.Players
                .Select(link => preferenceByPlayer.GetValueOrDefault(link.SessionPlayerId))
                .FirstOrDefault(groupId => !string.IsNullOrWhiteSpace(groupId)),
            StringComparer.Ordinal);
        var lockedPreferenceGroups = slots
            .Where(slot => preferenceKeyBySlot[slot.Id] is not null)
            .GroupBy(slot => preferenceKeyBySlot[slot.Id]!, StringComparer.Ordinal)
            .Where(group => group.Any(slot => slot.IsCaptainSlot) ||
                            group.Select(slot => slot.AssignedTeamId).Distinct(StringComparer.Ordinal).Count() > 1)
            .Select(group => group.Key)
            .ToHashSet(StringComparer.Ordinal);

        var fixedSlots = slots.Where(slot =>
        {
            var groupId = preferenceKeyBySlot[slot.Id];
            return slot.IsCaptainSlot || groupId is not null && lockedPreferenceGroups.Contains(groupId);
        }).ToList();
        var movableSlots = slots.Except(fixedSlots).ToList();
        var units = movableSlots
            .GroupBy(slot => preferenceKeyBySlot[slot.Id] is { } groupId ? $"preference:{groupId}" : $"slot:{slot.Id}", StringComparer.Ordinal)
            .Select(group => new TeamRebalanceUnit(
                group.Key,
                group.ToList(),
                group.Count(),
                group.Sum(slot => slot.AverageScore)))
            .OrderBy(unit => unit.Key, StringComparer.Ordinal)
            .ToList();
        var selectedPlayerIds = slots
            .SelectMany(slot => slot.Players)
            .Select(link => link.SessionPlayerId)
            .ToHashSet(StringComparer.Ordinal);
        var separations = await db.TeamSeparationConstraints.AsNoTracking()
            .Where(item => item.SessionId == sessionId &&
                           selectedPlayerIds.Contains(item.FirstSessionPlayerId) &&
                           selectedPlayerIds.Contains(item.SecondSessionPlayerId))
            .ToListAsync(cancellationToken);

        var targetFirstMovableCount = firstSlots.Count - fixedSlots.Count(slot => slot.AssignedTeamId == firstTeam.Id);
        var fixedFirstScore = fixedSlots.Where(slot => slot.AssignedTeamId == firstTeam.Id).Sum(slot => slot.AverageScore);
        var fixedSecondScore = fixedSlots.Where(slot => slot.AssignedTeamId == secondTeam.Id).Sum(slot => slot.AverageScore);
        HashSet<string>? bestFirstUnitKeys = null;
        var bestDifference = double.MaxValue;
        var bestMovedSlots = int.MaxValue;
        var selectedUnitKeys = new HashSet<string>(StringComparer.Ordinal);

        void Search(int index, int selectedSlotCount, double selectedScore)
        {
            if (selectedSlotCount > targetFirstMovableCount) return;
            if (index == units.Count)
            {
                if (selectedSlotCount != targetFirstMovableCount) return;
                var firstPlayerIds = fixedSlots
                    .Where(slot => slot.AssignedTeamId == firstTeam.Id)
                    .SelectMany(slot => slot.Players)
                    .Select(link => link.SessionPlayerId)
                    .Concat(units
                        .Where(unit => selectedUnitKeys.Contains(unit.Key))
                        .SelectMany(unit => unit.Slots)
                        .SelectMany(slot => slot.Players)
                        .Select(link => link.SessionPlayerId))
                    .ToHashSet(StringComparer.Ordinal);
                var secondPlayerIds = fixedSlots
                    .Where(slot => slot.AssignedTeamId == secondTeam.Id)
                    .SelectMany(slot => slot.Players)
                    .Select(link => link.SessionPlayerId)
                    .Concat(units
                        .Where(unit => !selectedUnitKeys.Contains(unit.Key))
                        .SelectMany(unit => unit.Slots)
                        .SelectMany(slot => slot.Players)
                        .Select(link => link.SessionPlayerId))
                    .ToHashSet(StringComparer.Ordinal);
                if (separations.Any(item =>
                        firstPlayerIds.Contains(item.FirstSessionPlayerId) &&
                        firstPlayerIds.Contains(item.SecondSessionPlayerId) ||
                        secondPlayerIds.Contains(item.FirstSessionPlayerId) &&
                        secondPlayerIds.Contains(item.SecondSessionPlayerId)))
                    return;
                var firstScore = fixedFirstScore + selectedScore;
                var secondScore = fixedSecondScore + units.Sum(unit => unit.TotalScore) - selectedScore;
                var difference = Math.Abs(firstScore - secondScore);
                var movedSlots = units.Sum(unit => unit.Slots.Count(slot =>
                    selectedUnitKeys.Contains(unit.Key)
                        ? slot.AssignedTeamId != firstTeam.Id
                        : slot.AssignedTeamId != secondTeam.Id));
                if (difference < bestDifference - .000001 ||
                    Math.Abs(difference - bestDifference) <= .000001 && movedSlots < bestMovedSlots)
                {
                    bestDifference = difference;
                    bestMovedSlots = movedSlots;
                    bestFirstUnitKeys = new HashSet<string>(selectedUnitKeys, StringComparer.Ordinal);
                }
                return;
            }

            Search(index + 1, selectedSlotCount, selectedScore);
            var unit = units[index];
            selectedUnitKeys.Add(unit.Key);
            Search(index + 1, selectedSlotCount + unit.SlotCount, selectedScore + unit.TotalScore);
            selectedUnitKeys.Remove(unit.Key);
        }

        Search(0, 0, 0);
        if (bestFirstUnitKeys is null)
            return Conflict<TeamRebalancePlan>("Không tìm được phương án vừa giữ số slot mỗi team vừa giữ các quan hệ chung team/khác team.");

        var moves = units
            .SelectMany(unit => unit.Slots.Select(slot => new
            {
                Slot = slot,
                TargetTeam = bestFirstUnitKeys.Contains(unit.Key) ? firstTeam : secondTeam
            }))
            .Where(item => item.Slot.AssignedTeamId != item.TargetTeam.Id)
            .Select(item => new TeamRebalanceMove(
                item.Slot.Id,
                item.Slot.DisplayName,
                item.Slot.AssignedTeamId!,
                item.Slot.AssignedTeamId == firstTeam.Id ? firstTeam.Name : secondTeam.Name,
                item.TargetTeam.Id,
                item.TargetTeam.Name,
                item.Slot.AverageScore))
            .OrderBy(move => move.FromTeamName, StringComparer.Ordinal)
            .ThenBy(move => move.SlotDisplayName, StringComparer.Ordinal)
            .ToList();
        var relationshipOverrides = moves
            .SelectMany(move => slots
                .Where(slot => slot.Id == move.SlotId)
                .SelectMany(slot => slot.Players)
                .Select(link => new { link.SessionPlayerId, TeamId = (string?)move.ToTeamId }))
            .ToDictionary(
                item => item.SessionPlayerId,
                item => item.TeamId,
                StringComparer.Ordinal);
        var relationshipError = await ValidateAssignedTeamRelationshipsAsync(
            sessionId,
            allAssignedSlots,
            relationshipOverrides,
            cancellationToken: cancellationToken);
        if (relationshipError is not null)
            return Conflict<TeamRebalancePlan>(relationshipError);
        var firstAfterScore = fixedFirstScore + units
            .Where(unit => bestFirstUnitKeys.Contains(unit.Key))
            .Sum(unit => unit.TotalScore);
        var secondAfterScore = fixedSecondScore + units
            .Where(unit => !bestFirstUnitKeys.Contains(unit.Key))
            .Sum(unit => unit.TotalScore);
        var expectations = slots
            .Select(slot => new TeamRebalanceExpectation(
                slot.Id,
                slot.AssignedTeamId!,
                slot.DisplayName,
                slot.AverageScore,
                slot.IsCaptainSlot))
            .ToList();

        return ServiceResult<TeamRebalancePlan>.Success(new TeamRebalancePlan(
            sessionId,
            firstTeamOrdinal,
            firstTeam.Id,
            firstTeam.Name,
            firstSlots.Sum(slot => slot.AverageScore),
            firstAfterScore,
            secondTeamOrdinal,
            secondTeam.Id,
            secondTeam.Name,
            secondSlots.Sum(slot => slot.AverageScore),
            secondAfterScore,
            moves,
            expectations));
    }

    public async Task<ServiceResult<TeamRebalanceResult>> ApplyTeamRebalanceAsync(
        string adminUserId,
        TeamRebalancePlan plan,
        CancellationToken cancellationToken = default)
    {
        var leaseToken = Guid.NewGuid().ToString("n");
        var now = DateTimeOffset.UtcNow;
        var currentLease = await db.MatchSessions.AsNoTracking()
            .Where(session => session.Id == plan.SessionId && session.AdminUserId == adminUserId)
            .Select(session => new { session.BotActionLeaseToken, session.BotActionLeaseUntil })
            .SingleOrDefaultAsync(cancellationToken);
        if (currentLease is null) return NotFound<TeamRebalanceResult>("Không tìm thấy session.");
        if (currentLease.BotActionLeaseUntil is not null && currentLease.BotActionLeaseUntil >= now)
            return Conflict<TeamRebalanceResult>("Đang có thao tác khác cập nhật đội hình này.");
        var claimed = await db.MatchSessions
            .Where(session => session.Id == plan.SessionId &&
                              session.AdminUserId == adminUserId &&
                              session.BotActionLeaseToken == currentLease.BotActionLeaseToken)
            .ExecuteUpdateAsync(updates => updates
                .SetProperty(session => session.BotActionLeaseToken, leaseToken)
                .SetProperty(session => session.BotActionLeaseName, "RebalanceTeams")
                .SetProperty(session => session.BotActionLeaseUntil, now.AddMinutes(2)), cancellationToken);
        if (claimed == 0) return Conflict<TeamRebalanceResult>("Đang có thao tác khác cập nhật đội hình này.");

        try
        {
            var sessionStatus = await db.MatchSessions.AsNoTracking()
                .Where(session => session.Id == plan.SessionId)
                .Select(session => session.Status)
                .SingleAsync(cancellationToken);
            if (sessionStatus != SessionStatus.Finished)
                return BadRequest<TeamRebalanceResult>("Đội hình không còn ở trạng thái đã draft xong.");

            var teamIds = await db.Teams.AsNoTracking()
                .Where(team => team.SessionId == plan.SessionId)
                .Select(team => team.Id)
                .ToListAsync(cancellationToken);
            if (!teamIds.Contains(plan.FirstTeamId, StringComparer.Ordinal) ||
                !teamIds.Contains(plan.SecondTeamId, StringComparer.Ordinal))
                return BadRequest<TeamRebalanceResult>("Hai team trong phương án không còn tồn tại.");

            var expectedBySlot = plan.ExpectedAssignments
                .ToDictionary(item => item.SlotId, StringComparer.Ordinal);
            var selectedTeamIds = new[] { plan.FirstTeamId, plan.SecondTeamId };
            var slots = await db.DraftSlots
                .Include(slot => slot.Players)
                .Where(slot => slot.SessionId == plan.SessionId &&
                               (expectedBySlot.Keys.Contains(slot.Id) ||
                                slot.AssignedTeamId != null && selectedTeamIds.Contains(slot.AssignedTeamId)))
                .ToListAsync(cancellationToken);
            if (slots.Count != expectedBySlot.Count || slots.Any(slot =>
                    !expectedBySlot.ContainsKey(slot.Id) ||
                    slot.AssignedTeamId is null ||
                    !string.Equals(slot.AssignedTeamId, expectedBySlot[slot.Id].TeamId, StringComparison.Ordinal) ||
                    !string.Equals(slot.DisplayName, expectedBySlot[slot.Id].SlotDisplayName, StringComparison.Ordinal) ||
                    Math.Abs(slot.AverageScore - expectedBySlot[slot.Id].AverageScore) > .000001 ||
                    slot.IsCaptainSlot != expectedBySlot[slot.Id].IsCaptainSlot))
            {
                return Conflict<TeamRebalanceResult>("Đội hình đã thay đổi sau lúc xem trước. Hãy yêu cầu bot cân bằng lại để tính phương án mới.");
            }

            var movesBySlot = plan.Moves.ToDictionary(move => move.SlotId, StringComparer.Ordinal);
            if (plan.Moves.Any(move =>
                    !expectedBySlot.ContainsKey(move.SlotId) ||
                    move.ToTeamId != plan.FirstTeamId && move.ToTeamId != plan.SecondTeamId))
                return BadRequest<TeamRebalanceResult>("Phương án cân bằng không hợp lệ.");
            if (slots.Where(slot => movesBySlot.ContainsKey(slot.Id)).Any(slot => slot.IsCaptainSlot))
                return BadRequest<TeamRebalanceResult>("Phương án có thay đổi đội trưởng nên đã bị từ chối.");

            var allAssignedSlots = await db.DraftSlots
                .Include(slot => slot.Players)
                .Where(slot => slot.SessionId == plan.SessionId && slot.AssignedTeamId != null)
                .ToListAsync(cancellationToken);
            var relationshipOverrides = slots
                .Where(slot => movesBySlot.ContainsKey(slot.Id))
                .SelectMany(slot => slot.Players.Select(link => new
                {
                    link.SessionPlayerId,
                    TeamId = (string?)movesBySlot[slot.Id].ToTeamId
                }))
                .ToDictionary(
                    item => item.SessionPlayerId,
                    item => item.TeamId,
                    StringComparer.Ordinal);
            var relationshipError = await ValidateAssignedTeamRelationshipsAsync(
                plan.SessionId,
                allAssignedSlots,
                relationshipOverrides,
                cancellationToken: cancellationToken);
            if (relationshipError is not null)
                return Conflict<TeamRebalanceResult>(relationshipError);

            foreach (var slot in slots.Where(slot => movesBySlot.ContainsKey(slot.Id)))
            {
                slot.AssignedTeamId = movesBySlot[slot.Id].ToTeamId;
            }
            await db.SaveChangesAsync(cancellationToken);
            await RecalculateTeamScore(plan.FirstTeamId);
            await RecalculateTeamScore(plan.SecondTeamId);

            var state = await GetDraftStateAsync(adminUserId, plan.SessionId);
            if (!state.IsSuccess || state.Value is null)
                return ServiceResult<TeamRebalanceResult>.Failure(state.StatusCode, state.Error!);
            return ServiceResult<TeamRebalanceResult>.Success(new TeamRebalanceResult(plan, state.Value));
        }
        finally
        {
            await db.MatchSessions
                .Where(session => session.Id == plan.SessionId && session.BotActionLeaseToken == leaseToken)
                .ExecuteUpdateAsync(updates => updates
                    .SetProperty(session => session.BotActionLeaseToken, (string?)null)
                    .SetProperty(session => session.BotActionLeaseName, (string?)null)
                    .SetProperty(session => session.BotActionLeaseUntil, (DateTimeOffset?)null), cancellationToken);
        }
    }

    public Task<ServiceResult<PostDraftSharedSlotResult>> SharePostDraftSlotAsync(
        string adminUserId,
        string sessionId,
        string anchorPlayerReference,
        string partnerReference)
        => SharePostDraftSlotAsync(
            adminUserId,
            sessionId,
            anchorPlayerReference,
            new ShareSlotParticipantInput(partnerReference));

    public async Task<ServiceResult<PostDraftSharedSlotResult>> SharePostDraftSlotAsync(
        string adminUserId,
        string sessionId,
        string anchorPlayerReference,
        ShareSlotParticipantInput partnerInput)
    {
        var leaseToken = Guid.NewGuid().ToString("n");
        var now = DateTimeOffset.UtcNow;
        var currentLease = await db.MatchSessions.AsNoTracking()
            .Where(session => session.Id == sessionId && session.AdminUserId == adminUserId)
            .Select(session => new { session.BotActionLeaseToken, session.BotActionLeaseUntil })
            .SingleOrDefaultAsync();
        if (currentLease is null) return NotFound<PostDraftSharedSlotResult>("Không tìm thấy session.");
        if (currentLease.BotActionLeaseUntil is not null && currentLease.BotActionLeaseUntil >= now)
            return ServiceResult<PostDraftSharedSlotResult>.Failure(StatusCodes.Status409Conflict, "Đang có thao tác khác cập nhật đội hình này.");
        var claimed = await db.MatchSessions
            .Where(session => session.Id == sessionId &&
                              session.AdminUserId == adminUserId &&
                              session.BotActionLeaseToken == currentLease.BotActionLeaseToken)
            .ExecuteUpdateAsync(updates => updates
                .SetProperty(session => session.BotActionLeaseToken, leaseToken)
                .SetProperty(session => session.BotActionLeaseName, "SharePostDraftSlot")
                .SetProperty(session => session.BotActionLeaseUntil, now.AddMinutes(2)));
        if (claimed == 0)
            return ServiceResult<PostDraftSharedSlotResult>.Failure(StatusCodes.Status409Conflict, "Đang có thao tác khác cập nhật đội hình này.");

        try
        {
            var partnerReference = partnerInput.DisplayName.Trim().TrimStart('@');
            if (partnerReference.Length is < 2 or > 160)
                return BadRequest<PostDraftSharedSlotResult>("Tên người share slot không hợp lệ.");
            var partnerZaloId = string.IsNullOrWhiteSpace(partnerInput.ZaloUserId)
                ? null
                : NormalizeZaloId(partnerInput.ZaloUserId);
            var session = await db.MatchSessions.SingleAsync(item => item.Id == sessionId);
            if (session.Status != SessionStatus.Finished)
                return BadRequest<PostDraftSharedSlotResult>("Chỉ ghép share slot sau khi draft đã hoàn tất.");
            if (session.StartTime is not null && session.StartTime <= now)
                return BadRequest<PostDraftSharedSlotResult>("Trận đã bắt đầu hoặc đã qua giờ nên không thể đổi share slot.");
            var slots = await db.DraftSlots
                .Include(slot => slot.AssignedTeam)
                .Include(slot => slot.Players.OrderBy(link => link.RotationOrder))
                .ThenInclude(link => link.SessionPlayer)
                .Where(slot => slot.SessionId == sessionId && slot.AssignedTeamId != null)
                .ToListAsync();
            var anchor = ResolveDraftPlayerSlot(slots, anchorPlayerReference);
            if (anchor.Match is null) return BadRequest<PostDraftSharedSlotResult>(anchor.Error!);

            var sessionPlayers = await db.SessionPlayers
                .Include(player => player.PlayerProfile)
                .Where(player => player.SessionId == sessionId && player.IsPresent)
                .ToListAsync();
            var normalizedPartnerReference = ZaloBotIntelligence.Normalize(partnerReference);
            var partnerByZaloId = partnerZaloId is null
                ? null
                : sessionPlayers.FirstOrDefault(player =>
                    NormalizeZaloId(player.PlayerProfile?.ZaloUserId) == partnerZaloId);
            var exactPartner = sessionPlayers
                .Where(player => ZaloBotIntelligence.Normalize(player.DisplayName) == normalizedPartnerReference)
                .ToList();
            if (partnerZaloId is not null)
            {
                var profileByUid = await db.PlayerProfiles.SingleOrDefaultAsync(profile => profile.ZaloUserId == partnerZaloId);
                if (profileByUid is not null &&
                    NormalizePlayerLookup(profileByUid.DisplayName) != NormalizePlayerLookup(partnerReference))
                {
                    return Conflict<PostDraftSharedSlotResult>(
                        $"Xung đột định danh: @mention '{partnerReference}' mang UID thuộc hồ sơ '{profileByUid.DisplayName}'. Đã chặn ghi share slot.");
                }
                if (partnerByZaloId is not null)
                {
                    var matchesPlayer = NormalizePlayerLookup(partnerByZaloId.DisplayName) == NormalizePlayerLookup(partnerReference);
                    var matchesProfile = partnerByZaloId.PlayerProfile is null ||
                                         NormalizePlayerLookup(partnerByZaloId.PlayerProfile.DisplayName) == NormalizePlayerLookup(partnerReference);
                    if (!matchesPlayer || !matchesProfile)
                    {
                        return Conflict<PostDraftSharedSlotResult>(
                            $"Xung đột định danh: @mention '{partnerReference}' mang UID đang gắn với '{partnerByZaloId.DisplayName}'. Đã chặn ghi share slot.");
                    }
                    if (exactPartner.Count == 1 && exactPartner[0].Id != partnerByZaloId.Id)
                    {
                        return Conflict<PostDraftSharedSlotResult>(
                            $"Xung đột định danh: label '{partnerReference}' và UID đang trỏ tới hai player khác nhau. Đã chặn ghi share slot.");
                    }
                }
                else if (exactPartner.Count == 1)
                {
                    var exactPlayer = exactPartner[0];
                    var exactPlayerUid = NormalizeZaloId(exactPlayer.PlayerProfile?.ZaloUserId);
                    if (exactPlayerUid.Length > 0 && exactPlayerUid != partnerZaloId)
                    {
                        return Conflict<PostDraftSharedSlotResult>(
                            $"Xung đột định danh: '{partnerReference}' đang gắn với UID khác. Đã chặn ghi share slot.");
                    }
                    if (profileByUid is not null &&
                        exactPlayer.PlayerProfileId is not null &&
                        exactPlayer.PlayerProfileId != profileByUid.Id)
                    {
                        return Conflict<PostDraftSharedSlotResult>(
                            $"Xung đột định danh: label/UID/profile của '{partnerReference}' không cùng một identity. Đã chặn ghi share slot.");
                    }
                    // Exact label/player match plus no conflicting UID/profile is a verified
                    // backfill case. The existing write path may create or enrich that profile.
                }
            }
            var isExternalGuestLabel = normalizedPartnerReference.StartsWith("ban cua ", StringComparison.Ordinal) ||
                                       normalizedPartnerReference.StartsWith("ban share cung ", StringComparison.Ordinal);
            var partnerResolution = partnerByZaloId is not null
                ? new SessionPlayerResolution(partnerByZaloId, null, false)
                : exactPartner.Count == 1
                    ? new SessionPlayerResolution(exactPartner[0], null, false)
                : isExternalGuestLabel
                    ? new SessionPlayerResolution(null, $"Không tìm thấy '{partnerReference}' trong danh sách.", true)
                    : ResolveSessionPlayer(sessionPlayers, partnerReference);
            SessionPlayer partner;
            var partnerWasAdded = false;
            DraftSlot? previousPartnerSlot = null;
            if (partnerResolution.Player is null)
            {
                if (!partnerResolution.CanCreateNew && partnerZaloId is null)
                    return BadRequest<PostDraftSharedSlotResult>(partnerResolution.Error!);
                PlayerProfile? profile = null;
                if (partnerZaloId is not null)
                {
                    profile = await db.PlayerProfiles.SingleOrDefaultAsync(item => item.ZaloUserId == partnerZaloId);
                    if (profile is null)
                    {
                        profile = new PlayerProfile
                        {
                            ZaloUserId = partnerZaloId,
                            DisplayName = partnerReference,
                            AvatarUrl = partnerInput.AvatarUrl,
                            DefaultRole = PlayerRole.New,
                            DefaultLevel = PlayerLevel.New,
                            CreatedAt = now,
                            UpdatedAt = now,
                            LastSyncedAt = now
                        };
                        db.PlayerProfiles.Add(profile);
                    }
                    else
                    {
                        // Keep the canonical profile label after identity validation.
                        if (!string.IsNullOrWhiteSpace(partnerInput.AvatarUrl))
                            profile.AvatarUrl = partnerInput.AvatarUrl;
                        profile.DefaultRole ??= PlayerRole.New;
                        profile.DefaultLevel ??= PlayerLevel.New;
                        profile.UpdatedAt = now;
                        profile.LastSyncedAt = now;
                    }
                }
                partner = new SessionPlayer
                {
                    SessionId = sessionId,
                    PlayerProfileId = profile?.Id,
                    PlayerProfile = profile,
                    DisplayName = partnerReference,
                    AvatarUrl = partnerInput.AvatarUrl ?? profile?.AvatarUrl,
                    Gender = profile?.Gender is PlayerGender.Male or PlayerGender.Female
                        ? profile.Gender.Value
                        : PlayerGender.Unknown,
                    Role = profile?.DefaultRole ?? PlayerRole.New,
                    Level = profile?.DefaultLevel ?? PlayerLevel.New,
                    Score = CalculateScore(profile?.DefaultRole ?? PlayerRole.New, profile?.DefaultLevel ?? PlayerLevel.New),
                    IsPresent = true,
                    IsCaptainEligible = false,
                    IsInsideSharedSlot = true
                };
                db.SessionPlayers.Add(partner);
                partnerWasAdded = true;
            }
            else
            {
                partner = partnerResolution.Player;
                if (partnerZaloId is not null)
                {
                    var profile = partner.PlayerProfile ??
                                  await db.PlayerProfiles.SingleOrDefaultAsync(item => item.ZaloUserId == partnerZaloId);
                    if (profile is null)
                    {
                        profile = new PlayerProfile
                        {
                            ZaloUserId = partnerZaloId,
                            DisplayName = partner.DisplayName,
                            AvatarUrl = partnerInput.AvatarUrl,
                            Gender = partner.Gender,
                            DefaultRole = partner.Role,
                            DefaultLevel = partner.Level,
                            CreatedAt = now,
                            UpdatedAt = now,
                            LastSyncedAt = now
                        };
                        db.PlayerProfiles.Add(profile);
                    }
                    else
                    {
                        if (!string.IsNullOrWhiteSpace(partnerInput.AvatarUrl))
                            profile.AvatarUrl = partnerInput.AvatarUrl;
                        profile.UpdatedAt = now;
                        profile.LastSyncedAt = now;
                    }
                    partner.PlayerProfile = profile;
                    partner.PlayerProfileId = profile.Id;
                    if (!string.IsNullOrWhiteSpace(partnerInput.AvatarUrl))
                        partner.AvatarUrl = partnerInput.AvatarUrl;
                    else
                        partner.AvatarUrl ??= profile.AvatarUrl;
                }
                partner.AvatarUrl ??= partner.PlayerProfile?.AvatarUrl;
                if (partner.Id == anchor.Match.PlayerId)
                    return BadRequest<PostDraftSharedSlotResult>("Không thể share slot một người với chính họ.");
                previousPartnerSlot = slots.SingleOrDefault(slot => slot.Players.Any(link => link.SessionPlayerId == partner.Id));
                if (previousPartnerSlot is null)
                    return BadRequest<PostDraftSharedSlotResult>($"{partner.DisplayName} chưa có slot trong đội hình đã draft.");
                if (previousPartnerSlot.Id == anchor.Match.Slot.Id)
                {
                    // The relationship may already be correct while an older record is
                    // still missing its Zalo profile/avatar. Persist that enrichment even
                    // though no team-slot move is required.
                    await db.SaveChangesAsync();
                    return ServiceResult<PostDraftSharedSlotResult>.Success(new(
                        anchor.Match.PlayerName,
                        partner.DisplayName,
                        anchor.Match.Slot.AssignedTeam!.Name,
                        false,
                        partner.Gender == PlayerGender.Unknown));
                }
                if (previousPartnerSlot.IsCaptainSlot)
                    return BadRequest<PostDraftSharedSlotResult>("Không thể chuyển captain vào share slot khác.");
                if (previousPartnerSlot.Type == DraftSlotType.Shared || partner.IsInsideSharedSlot)
                    return BadRequest<PostDraftSharedSlotResult>($"{partner.DisplayName} đang thuộc một share slot khác.");
            }

            var anchorSlot = anchor.Match.Slot;
            if (anchorSlot.Players.Count >= 3)
                return BadRequest<PostDraftSharedSlotResult>("Một share slot chỉ gồm người chính và tối đa 2 người chơi chung.");
            var relationshipError = await ValidateAssignedTeamRelationshipsAsync(
                sessionId,
                slots,
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    [partner.Id] = anchorSlot.AssignedTeamId
                });
            if (relationshipError is not null)
                return BadRequest<PostDraftSharedSlotResult>(relationshipError);
            var previousPartnerTeamId = previousPartnerSlot?.AssignedTeamId;
            if (previousPartnerSlot is not null)
            {
                var oldLinks = previousPartnerSlot.Players.Where(link => link.SessionPlayerId == partner.Id).ToList();
                db.DraftSlotPlayers.RemoveRange(oldLinks);
                previousPartnerSlot.AssignedTeamId = null;
            }

            var nextRotation = anchorSlot.Players.Count == 0 ? 1 : anchorSlot.Players.Max(link => link.RotationOrder) + 1;
            anchorSlot.Players.Add(new DraftSlotPlayer
            {
                DraftSlotId = anchorSlot.Id,
                SessionPlayerId = partner.Id,
                SessionPlayer = partner,
                RotationOrder = nextRotation
            });
            anchorSlot.Type = DraftSlotType.Shared;
            partner.IsInsideSharedSlot = true;
            foreach (var link in anchorSlot.Players) link.SessionPlayer.IsInsideSharedSlot = true;
            var combinedPlayers = anchorSlot.Players.OrderBy(link => link.RotationOrder).Select(link => link.SessionPlayer).ToList();
            anchorSlot.DisplayName = string.Join(" / ", combinedPlayers.Select(player => player.DisplayName));
            anchorSlot.AverageScore = combinedPlayers.Average(player => player.Score);
            anchorSlot.Gender = CombinedGender(combinedPlayers);
            session.UpdatedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
            await RecalculateTeamScore(anchorSlot.AssignedTeamId!);
            if (previousPartnerTeamId is not null && previousPartnerTeamId != anchorSlot.AssignedTeamId)
                await RecalculateTeamScore(previousPartnerTeamId);
            return ServiceResult<PostDraftSharedSlotResult>.Success(new(
                anchor.Match.PlayerName,
                partner.DisplayName,
                anchorSlot.AssignedTeam!.Name,
                partnerWasAdded,
                partner.Gender == PlayerGender.Unknown));
        }
        finally
        {
            await db.MatchSessions
                .Where(session => session.Id == sessionId && session.BotActionLeaseToken == leaseToken)
                .ExecuteUpdateAsync(updates => updates
                    .SetProperty(session => session.BotActionLeaseToken, (string?)null)
                    .SetProperty(session => session.BotActionLeaseName, (string?)null)
                    .SetProperty(session => session.BotActionLeaseUntil, (DateTimeOffset?)null));
        }
    }

    public async Task<ServiceResult<PostDraftSlotTransferPreview>> PreviewPostDraftSlotTransferAsync(
        string adminUserId,
        string sessionId,
        string fromPlayerReference,
        ShareSlotParticipantInput replacement,
        CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow;
        var session = await db.MatchSessions.AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == sessionId && item.AdminUserId == adminUserId, cancellationToken);
        if (session is null)
            return NotFound<PostDraftSlotTransferPreview>("Không tìm thấy session.");
        if (session.Status != SessionStatus.Finished)
            return BadRequest<PostDraftSlotTransferPreview>("Chỉ chuyển slot sau khi draft đã hoàn tất.");
        if (session.StartTime is not null && session.StartTime <= now)
            return BadRequest<PostDraftSlotTransferPreview>("Trận đã bắt đầu hoặc đã qua giờ nên không thể chuyển slot.");

        var cleanReplacementName = replacement.DisplayName.Trim().TrimStart('@');
        if (cleanReplacementName.Length is < 2 or > 160)
            return BadRequest<PostDraftSlotTransferPreview>("Tên người nhận slot không hợp lệ.");
        var slots = await db.DraftSlots.AsNoTracking()
            .Include(slot => slot.AssignedTeam)
            .Include(slot => slot.Players)
            .ThenInclude(link => link.SessionPlayer)
            .Where(slot => slot.SessionId == sessionId && slot.AssignedTeamId != null)
            .ToListAsync(cancellationToken);
        var source = ResolveDraftPlayerSlot(slots, fromPlayerReference);
        if (source.Match is null)
            return BadRequest<PostDraftSlotTransferPreview>(source.Error!);

        var replacementZaloId = string.IsNullOrWhiteSpace(replacement.ZaloUserId)
            ? null
            : NormalizeZaloId(replacement.ZaloUserId);
        var players = await db.SessionPlayers.AsNoTracking()
            .Include(player => player.PlayerProfile)
            .Where(player => player.SessionId == sessionId)
            .ToListAsync(cancellationToken);
        var target = replacementZaloId is null
            ? players.FirstOrDefault(player =>
                ZaloBotIntelligence.Normalize(player.DisplayName) == ZaloBotIntelligence.Normalize(cleanReplacementName))
            : players.FirstOrDefault(player => NormalizeZaloId(player.PlayerProfile?.ZaloUserId) == replacementZaloId);
        target ??= players.FirstOrDefault(player =>
            ZaloBotIntelligence.Normalize(player.DisplayName) == ZaloBotIntelligence.Normalize(cleanReplacementName));
        if (target is not null && target.Id == source.Match.PlayerId)
            return BadRequest<PostDraftSlotTransferPreview>("Người nhường và người nhận slot không thể là cùng một người.");
        if (target is not null && slots.Any(slot => slot.Players.Any(link => link.SessionPlayerId == target.Id)))
            return BadRequest<PostDraftSlotTransferPreview>($"{target.DisplayName} đã có slot trong đội hình nên không thể nhận thêm slot.");
        if (target is not null)
        {
            var relationshipError = await ValidateAssignedTeamRelationshipsAsync(
                sessionId,
                slots,
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    [source.Match.PlayerId] = null,
                    [target.Id] = source.Match.Slot.AssignedTeamId
                },
                new HashSet<string>(StringComparer.Ordinal) { source.Match.PlayerId },
                cancellationToken);
            if (relationshipError is not null)
                return BadRequest<PostDraftSlotTransferPreview>(relationshipError);
        }

        return ServiceResult<PostDraftSlotTransferPreview>.Success(new(
            source.Match.PlayerName,
            target?.DisplayName ?? cleanReplacementName,
            source.Match.Slot.AssignedTeam!.Name,
            source.Match.Slot.IsCaptainSlot));
    }

    public async Task<ServiceResult<PostDraftSlotTransferResult>> TransferPostDraftSlotAsync(
        string adminUserId,
        string sessionId,
        string fromPlayerReference,
        ShareSlotParticipantInput replacement)
    {
        var leaseToken = Guid.NewGuid().ToString("n");
        var now = DateTimeOffset.UtcNow;
        var currentLease = await db.MatchSessions.AsNoTracking()
            .Where(session => session.Id == sessionId && session.AdminUserId == adminUserId)
            .Select(session => new { session.BotActionLeaseToken, session.BotActionLeaseUntil })
            .SingleOrDefaultAsync();
        if (currentLease is null) return NotFound<PostDraftSlotTransferResult>("Không tìm thấy session.");
        if (currentLease.BotActionLeaseUntil is not null && currentLease.BotActionLeaseUntil >= now)
            return Conflict<PostDraftSlotTransferResult>("Đang có thao tác khác cập nhật đội hình này.");
        var claimed = await db.MatchSessions
            .Where(session => session.Id == sessionId &&
                              session.AdminUserId == adminUserId &&
                              session.BotActionLeaseToken == currentLease.BotActionLeaseToken)
            .ExecuteUpdateAsync(updates => updates
                .SetProperty(session => session.BotActionLeaseToken, leaseToken)
                .SetProperty(session => session.BotActionLeaseName, "TransferPostDraftSlot")
                .SetProperty(session => session.BotActionLeaseUntil, now.AddMinutes(2)));
        if (claimed == 0)
            return Conflict<PostDraftSlotTransferResult>("Đang có thao tác khác cập nhật đội hình này.");

        await using var transaction = await db.Database.BeginTransactionAsync();
        try
        {
            var session = await db.MatchSessions.SingleAsync(item => item.Id == sessionId);
            if (session.Status != SessionStatus.Finished)
                return BadRequest<PostDraftSlotTransferResult>("Chỉ chuyển slot sau khi draft đã hoàn tất.");
            if (session.StartTime is not null && session.StartTime <= now)
                return BadRequest<PostDraftSlotTransferResult>("Trận đã bắt đầu hoặc đã qua giờ nên không thể chuyển slot.");

            var slots = await db.DraftSlots
                .Include(slot => slot.AssignedTeam)
                .Include(slot => slot.Players.OrderBy(link => link.RotationOrder))
                .ThenInclude(link => link.SessionPlayer)
                .Where(slot => slot.SessionId == sessionId && slot.AssignedTeamId != null)
                .ToListAsync();
            var source = ResolveDraftPlayerSlot(slots, fromPlayerReference);
            if (source.Match is null)
                return BadRequest<PostDraftSlotTransferResult>(source.Error!);
            var captainTransferred = source.Match.Slot.IsCaptainSlot;

            var cleanReplacementName = replacement.DisplayName.Trim().TrimStart('@');
            if (cleanReplacementName.Length is < 2 or > 160)
                return BadRequest<PostDraftSlotTransferResult>("Tên người nhận slot không hợp lệ.");
            var replacementZaloId = string.IsNullOrWhiteSpace(replacement.ZaloUserId)
                ? null
                : NormalizeZaloId(replacement.ZaloUserId);
            var sessionPlayers = await db.SessionPlayers
                .Include(player => player.PlayerProfile)
                .Where(player => player.SessionId == sessionId)
                .ToListAsync();
            var target = replacementZaloId is null
                ? sessionPlayers.FirstOrDefault(player =>
                    ZaloBotIntelligence.Normalize(player.DisplayName) == ZaloBotIntelligence.Normalize(cleanReplacementName))
                : sessionPlayers.FirstOrDefault(player =>
                    NormalizeZaloId(player.PlayerProfile?.ZaloUserId) == replacementZaloId);
            target ??= sessionPlayers.FirstOrDefault(player =>
                ZaloBotIntelligence.Normalize(player.DisplayName) == ZaloBotIntelligence.Normalize(cleanReplacementName));
            if (target is not null && target.Id == source.Match.PlayerId)
                return BadRequest<PostDraftSlotTransferResult>("Người nhường và người nhận slot không thể là cùng một người.");

            var targetSlot = target is null
                ? null
                : slots.FirstOrDefault(slot => slot.Players.Any(link => link.SessionPlayerId == target.Id));
            if (targetSlot is not null)
                return BadRequest<PostDraftSlotTransferResult>($"{target!.DisplayName} đã có slot trong đội hình nên không thể nhận thêm slot.");

            if (target is not null && replacementZaloId is not null)
            {
                var profile = target.PlayerProfile ??
                              await db.PlayerProfiles.SingleOrDefaultAsync(item => item.ZaloUserId == replacementZaloId);
                if (profile is null)
                {
                    profile = new PlayerProfile
                    {
                        ZaloUserId = replacementZaloId,
                        DisplayName = target.DisplayName,
                        AvatarUrl = replacement.AvatarUrl,
                        Gender = target.Gender,
                        DefaultRole = target.Role,
                        DefaultLevel = target.Level,
                        CreatedAt = now,
                        UpdatedAt = now,
                        LastSyncedAt = now
                    };
                    db.PlayerProfiles.Add(profile);
                }
                else
                {
                    profile.AvatarUrl ??= replacement.AvatarUrl;
                    profile.UpdatedAt = now;
                    profile.LastSyncedAt = now;
                }
                target.PlayerProfile = profile;
                target.PlayerProfileId = profile.Id;
                target.AvatarUrl ??= replacement.AvatarUrl ?? profile.AvatarUrl;
            }
            else if (target is not null)
            {
                target.AvatarUrl ??= target.PlayerProfile?.AvatarUrl;
            }

            var targetWasAdded = target is null;
            if (target is null)
            {
                PlayerProfile? profile = null;
                if (replacementZaloId is not null)
                {
                    profile = await db.PlayerProfiles.SingleOrDefaultAsync(item => item.ZaloUserId == replacementZaloId);
                    if (profile is null)
                    {
                        profile = new PlayerProfile
                        {
                            ZaloUserId = replacementZaloId,
                            DisplayName = cleanReplacementName,
                            AvatarUrl = replacement.AvatarUrl,
                            DefaultRole = PlayerRole.New,
                            DefaultLevel = PlayerLevel.New,
                            CreatedAt = now,
                            UpdatedAt = now,
                            LastSyncedAt = now
                        };
                        db.PlayerProfiles.Add(profile);
                    }
                    else
                    {
                        profile.DisplayName = cleanReplacementName;
                        profile.AvatarUrl ??= replacement.AvatarUrl;
                        profile.DefaultRole ??= PlayerRole.New;
                        profile.DefaultLevel ??= PlayerLevel.New;
                        profile.UpdatedAt = now;
                        profile.LastSyncedAt = now;
                    }
                }
                target = new SessionPlayer
                {
                    SessionId = sessionId,
                    PlayerProfile = profile,
                    PlayerProfileId = profile?.Id,
                    DisplayName = cleanReplacementName,
                    AvatarUrl = replacement.AvatarUrl ?? profile?.AvatarUrl,
                    Gender = profile?.Gender is PlayerGender.Male or PlayerGender.Female ? profile.Gender.Value : PlayerGender.Unknown,
                    Role = profile?.DefaultRole ?? PlayerRole.New,
                    Level = profile?.DefaultLevel ?? PlayerLevel.New,
                    Score = CalculateScore(profile?.DefaultRole ?? PlayerRole.New, profile?.DefaultLevel ?? PlayerLevel.New),
                    IsPresent = true,
                    IsCaptainEligible = false
                };
                db.SessionPlayers.Add(target);
            }

            var sourceSlot = source.Match.Slot;
            var relationshipError = await ValidateAssignedTeamRelationshipsAsync(
                sessionId,
                slots,
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    [source.Match.PlayerId] = null,
                    [target.Id] = sourceSlot.AssignedTeamId
                },
                new HashSet<string>(StringComparer.Ordinal) { source.Match.PlayerId });
            if (relationshipError is not null)
                return BadRequest<PostDraftSlotTransferResult>(relationshipError);
            var sourceLink = sourceSlot.Players.Single(link => link.SessionPlayerId == source.Match!.PlayerId);
            sourceSlot.Players.Remove(sourceLink);
            db.DraftSlotPlayers.Remove(sourceLink);
            sourceLink.SessionPlayer.IsPresent = false;
            sourceLink.SessionPlayer.IsInsideSharedSlot = false;
            target.IsPresent = true;
            sourceSlot.Players.Add(new DraftSlotPlayer
            {
                DraftSlotId = sourceSlot.Id,
                SessionPlayerId = target.Id,
                SessionPlayer = target,
                RotationOrder = sourceLink.RotationOrder
            });
            foreach (var link in sourceSlot.Players)
                link.SessionPlayer.IsInsideSharedSlot = sourceSlot.Players.Count > 1;
            if (captainTransferred)
            {
                sourceSlot.AssignedTeam!.CaptainSessionPlayerId = target.Id;
                target.IsCaptainEligible = true;
                sourceLink.SessionPlayer.IsCaptainEligible = false;
            }
            RefreshDraftSlotSummary(sourceSlot);

            session.UpdatedAt = now;
            await db.SaveChangesAsync();

            if (replacementZaloId is not null)
            {
                var waitlistEntry = await db.SessionWaitlistEntries.SingleOrDefaultAsync(item =>
                    item.SessionId == sessionId && item.ZaloUserId == replacementZaloId &&
                    (item.Status == SessionWaitlistStatus.Waiting || item.Status == SessionWaitlistStatus.Invited));
                if (waitlistEntry is not null)
                {
                    waitlistEntry.Status = SessionWaitlistStatus.Accepted;
                    waitlistEntry.SessionPlayerId = target.Id;
                    waitlistEntry.AcceptedAt = now;
                    waitlistEntry.InviteExpiresAt = null;
                    waitlistEntry.UpdatedAt = now;
                    waitlistEntry.Version += 1;
                }
            }
            await db.SaveChangesAsync();
            await RecalculateTeamScore(sourceSlot.AssignedTeamId!);
            await transaction.CommitAsync();

            return ServiceResult<PostDraftSlotTransferResult>.Success(new(
                source.Match.PlayerName,
                target.DisplayName,
                sourceSlot.AssignedTeam!.Name,
                targetWasAdded,
                target.Gender == PlayerGender.Unknown,
                captainTransferred));
        }
        finally
        {
            await db.MatchSessions
                .Where(session => session.Id == sessionId && session.BotActionLeaseToken == leaseToken)
                .ExecuteUpdateAsync(updates => updates
                    .SetProperty(session => session.BotActionLeaseToken, (string?)null)
                    .SetProperty(session => session.BotActionLeaseName, (string?)null)
                    .SetProperty(session => session.BotActionLeaseUntil, (DateTimeOffset?)null));
        }
    }

    public async Task<ServiceResult<PostDraftShareRepairResult>> RepairPostDraftSharedSlotAsync(
        string adminUserId,
        string sessionId,
        string wrongAnchorPlayerReference,
        string partnerReference,
        string correctAnchorPlayerReference)
    {
        var leaseToken = Guid.NewGuid().ToString("n");
        var now = DateTimeOffset.UtcNow;
        var currentLease = await db.MatchSessions.AsNoTracking()
            .Where(session => session.Id == sessionId && session.AdminUserId == adminUserId)
            .Select(session => new { session.BotActionLeaseToken, session.BotActionLeaseUntil })
            .SingleOrDefaultAsync();
        if (currentLease is null) return NotFound<PostDraftShareRepairResult>("Không tìm thấy session.");
        if (currentLease.BotActionLeaseUntil is not null && currentLease.BotActionLeaseUntil >= now)
            return ServiceResult<PostDraftShareRepairResult>.Failure(StatusCodes.Status409Conflict, "Đang có thao tác khác cập nhật đội hình này.");
        var claimed = await db.MatchSessions
            .Where(session => session.Id == sessionId &&
                              session.AdminUserId == adminUserId &&
                              session.BotActionLeaseToken == currentLease.BotActionLeaseToken)
            .ExecuteUpdateAsync(updates => updates
                .SetProperty(session => session.BotActionLeaseToken, leaseToken)
                .SetProperty(session => session.BotActionLeaseName, "RepairPostDraftShareSlot")
                .SetProperty(session => session.BotActionLeaseUntil, now.AddMinutes(2)));
        if (claimed == 0)
            return ServiceResult<PostDraftShareRepairResult>.Failure(StatusCodes.Status409Conflict, "Đang có thao tác khác cập nhật đội hình này.");

        try
        {
            var session = await db.MatchSessions.SingleAsync(item => item.Id == sessionId);
            if (session.Status != SessionStatus.Finished)
                return BadRequest<PostDraftShareRepairResult>("Chỉ dùng sửa share slot này sau khi draft đã hoàn tất.");

            var slots = await db.DraftSlots
                .Include(slot => slot.AssignedTeam)
                .Include(slot => slot.Players.OrderBy(link => link.RotationOrder))
                .ThenInclude(link => link.SessionPlayer)
                .Where(slot => slot.SessionId == sessionId && slot.AssignedTeamId != null)
                .ToListAsync();
            var wrongAnchor = ResolveDraftPlayerSlot(slots, wrongAnchorPlayerReference);
            if (wrongAnchor.Match is null)
                return BadRequest<PostDraftShareRepairResult>(wrongAnchor.Error!);
            var correctAnchor = ResolveDraftPlayerSlot(slots, correctAnchorPlayerReference);
            if (correctAnchor.Match is null)
                return BadRequest<PostDraftShareRepairResult>(correctAnchor.Error!);
            if (wrongAnchor.Match.Slot.Id == correctAnchor.Match.Slot.Id)
                return BadRequest<PostDraftShareRepairResult>("Slot cũ và slot mới đang là cùng một slot.");

            var sourceSlot = wrongAnchor.Match.Slot;
            var targetSlot = correctAnchor.Match.Slot;
            if (sourceSlot.Type != DraftSlotType.Shared)
                return BadRequest<PostDraftShareRepairResult>($"{wrongAnchorPlayerReference} hiện không nằm trong shared slot.");
            if (targetSlot.Type == DraftSlotType.Shared)
                return BadRequest<PostDraftShareRepairResult>($"Slot của {correctAnchorPlayerReference} đã là shared slot; bot không tự ghép chồng thêm.");

            var partnerResolution = ResolveSessionPlayer(
                slots.SelectMany(slot => slot.Players.Select(link => link.SessionPlayer)).DistinctBy(player => player.Id).ToList(),
                partnerReference);
            if (partnerResolution.Player is null)
                return BadRequest<PostDraftShareRepairResult>(partnerResolution.Error!);
            var partner = partnerResolution.Player;
            var sourceLink = sourceSlot.Players.SingleOrDefault(link => link.SessionPlayerId == partner.Id);
            if (sourceLink is null)
                return BadRequest<PostDraftShareRepairResult>($"Không tìm thấy {partner.DisplayName} trong shared slot của {wrongAnchorPlayerReference}.");
            if (targetSlot.Players.Any(link => link.SessionPlayerId == partner.Id))
                return BadRequest<PostDraftShareRepairResult>($"{partner.DisplayName} đã nằm trong slot của {correctAnchorPlayerReference}.");

            var fromTeamName = sourceSlot.AssignedTeam!.Name;
            var toTeamName = targetSlot.AssignedTeam!.Name;
            var relationshipError = await ValidateAssignedTeamRelationshipsAsync(
                sessionId,
                slots,
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    [partner.Id] = targetSlot.AssignedTeamId
                });
            if (relationshipError is not null)
                return BadRequest<PostDraftShareRepairResult>(relationshipError);
            sourceSlot.Players.Remove(sourceLink);
            db.DraftSlotPlayers.Remove(sourceLink);
            partner.IsInsideSharedSlot = false;
            RefreshDraftSlotSummary(sourceSlot);

            targetSlot.Players.Add(new DraftSlotPlayer
            {
                DraftSlotId = targetSlot.Id,
                SessionPlayerId = partner.Id,
                SessionPlayer = partner,
                RotationOrder = targetSlot.Players.Count == 0 ? 1 : targetSlot.Players.Max(link => link.RotationOrder) + 1
            });
            targetSlot.Type = DraftSlotType.Shared;
            partner.IsInsideSharedSlot = true;
            RefreshDraftSlotSummary(targetSlot);
            session.UpdatedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
            await RecalculateTeamScore(sourceSlot.AssignedTeamId!);
            await RecalculateTeamScore(targetSlot.AssignedTeamId!);

            return ServiceResult<PostDraftShareRepairResult>.Success(new(
                partner.DisplayName,
                wrongAnchor.Match.PlayerName,
                fromTeamName,
                correctAnchor.Match.PlayerName,
                toTeamName,
                targetSlot.DisplayName));
        }
        finally
        {
            await db.MatchSessions
                .Where(session => session.Id == sessionId && session.BotActionLeaseToken == leaseToken)
                .ExecuteUpdateAsync(updates => updates
                    .SetProperty(session => session.BotActionLeaseToken, (string?)null)
                    .SetProperty(session => session.BotActionLeaseName, (string?)null)
                    .SetProperty(session => session.BotActionLeaseUntil, (DateTimeOffset?)null));
        }
    }

    private static void RefreshDraftSlotSummary(DraftSlot slot)
    {
        var players = slot.Players
            .OrderBy(link => link.RotationOrder)
            .Select(link => link.SessionPlayer)
            .ToList();
        if (players.Count == 0) return;
        slot.Type = players.Count > 1 ? DraftSlotType.Shared : DraftSlotType.Single;
        slot.DisplayName = string.Join(" / ", players.Select(player => player.DisplayName));
        slot.AverageScore = players.Average(player => player.Score);
        slot.Gender = CombinedGender(players);
    }

    private async Task<ServiceResult<DraftStateResponse>> StartDraftRunAsync(
        string adminUserId,
        string sessionId,
        bool allowRestart)
    {
        await using var transaction = await db.Database.BeginTransactionAsync();
        var session = await LoadSessionForAdmin(adminUserId, sessionId)
            .Include(item => item.Teams)
            .ThenInclude(team => team.CaptainSessionPlayer)
            .SingleOrDefaultAsync();

        if (session is null)
        {
            return NotFound<DraftStateResponse>("Không tìm thấy session.");
        }

        if (session.Status == SessionStatus.Drafting && !allowRestart)
        {
            return BadRequest<DraftStateResponse>("Draft đang chạy.");
        }

        if (session.Teams.Count != session.TeamCount || session.Teams.Any(team => team.CaptainSessionPlayer is null))
        {
            return BadRequest<DraftStateResponse>("Cần chọn đủ 3 đại diện trước khi bắt đầu draft.");
        }

        var captainIds = session.Teams
            .Select(team => team.CaptainSessionPlayerId!)
            .ToHashSet();

        if (session.Teams.Any(team => !IsValidCaptain(team.CaptainSessionPlayer!)))
        {
            return BadRequest<DraftStateResponse>("Đại diện phải có mặt và hợp lệ.");
        }

        var teamIdByCaptainId = session.Teams.ToDictionary(
            team => team.CaptainSessionPlayerId!,
            team => team.Id);
        // Final mutation boundary: reconcile durable preferences against the authoritative current roster.
        await new TeamPreferenceRosterReconciler(db).ReconcileAsync(sessionId);

        var preferenceError = await ValidateCaptainPreferenceGroupsAsync(sessionId, teamIdByCaptainId);
        if (preferenceError is not null)
        {
            return BadRequest<DraftStateResponse>(preferenceError);
        }
        var sharedSlotError = await ValidateCaptainSharedSlotsAsync(sessionId, teamIdByCaptainId);
        if (sharedSlotError is not null)
        {
            return BadRequest<DraftStateResponse>(sharedSlotError);
        }
        var relationshipError = await ValidatePreDraftRelationshipGraphAsync(sessionId, teamIdByCaptainId);
        if (relationshipError is not null)
        {
            return BadRequest<DraftStateResponse>(relationshipError);
        }

        var players = await db.SessionPlayers
            .Where(player => player.SessionId == sessionId && player.IsPresent)
            .ToListAsync();
        var sharedMemberships = await db.DraftSlotPlayers
            .Where(link =>
                link.DraftSlot.SessionId == sessionId &&
                link.DraftSlot.Type == DraftSlotType.Shared &&
                link.SessionPlayer.IsPresent)
            .Select(link => new { link.DraftSlotId, link.SessionPlayerId })
            .Distinct()
            .ToListAsync();
        var duplicatedSharedPlayer = sharedMemberships
            .GroupBy(link => link.SessionPlayerId)
            .FirstOrDefault(group => group.Select(link => link.DraftSlotId).Distinct().Count() > 1);
        if (duplicatedSharedPlayer is not null)
        {
            var duplicatedName = players
                .FirstOrDefault(player => player.Id == duplicatedSharedPlayer.Key)?.DisplayName ?? duplicatedSharedPlayer.Key;
            return BadRequest<DraftStateResponse>(
                $"Dữ liệu share slot không hợp lệ: {duplicatedName} đang nằm trong nhiều slot. Hãy sửa share slot trước khi draft lại.");
        }

        // Draft-slot membership is the source of truth. IsInsideSharedSlot is only a
        // denormalized flag and older post-draft operations could leave the anchor flag
        // stale. Trusting that flag caused the anchor to be generated once as a regular
        // slot and once again inside the shared slot, displacing another player.
        var sharedPlayerIds = sharedMemberships
            .Select(link => link.SessionPlayerId)
            .ToHashSet(StringComparer.Ordinal);
        var sharedSlotCount = sharedMemberships
            .Select(link => link.DraftSlotId)
            .Distinct(StringComparer.Ordinal)
            .Count();
        var effectiveSlotCount = players.Count - sharedPlayerIds.Count + sharedSlotCount;
        if (!IsValidRosterSize(effectiveSlotCount, session.TeamCount))
        {
            return BadRequest<DraftStateResponse>(
                $"Cần ít nhất {session.TeamCount * 2} slot và tổng số slot sau khi tính người share ({effectiveSlotCount}) phải chia hết cho {session.TeamCount} team.");
        }

        // Active pass-slot offers are intentionally not a draft gate. Draft always uses
        // the authoritative roster/share-slot state that exists at execution time. Any
        // still-open pass/claim ledger entry can continue through the post-draft transfer
        // flow instead of freezing team creation for the whole group.

        await ClearDraftRunArtifacts(sessionId);
        await EnsureCaptainSlots(session);
        await AttachCaptainSharedSlots(sessionId, teamIdByCaptainId);

        foreach (var player in players)
            player.IsInsideSharedSlot = sharedPlayerIds.Contains(player.Id);

        var singlePlayers = players
            .Where(player => !sharedPlayerIds.Contains(player.Id) && !captainIds.Contains(player.Id))
            .ToList();

        foreach (var player in singlePlayers)
        {
            var slot = new DraftSlot
            {
                SessionId = sessionId,
                Type = DraftSlotType.Single,
                DisplayName = player.DisplayName,
                Role = player.Role,
                Gender = player.Gender,
                AverageScore = player.Score
            };
            slot.Players.Add(new DraftSlotPlayer
            {
                DraftSlotId = slot.Id,
                SessionPlayerId = player.Id,
                RotationOrder = 1
            });
            db.DraftSlots.Add(slot);
        }

        await db.SaveChangesAsync();

        var draftPool = await db.DraftSlots
            .Where(slot =>
                slot.SessionId == sessionId &&
                !slot.IsCaptainSlot &&
                slot.AssignedTeamId == null)
            .ToListAsync();

        var totalDraftSlotCount = draftPool.Count + session.TeamCount;
        if (!IsValidRosterSize(totalDraftSlotCount, session.TeamCount))
        {
            return BadRequest<DraftStateResponse>(
                $"Sau khi tính slot thay phiên, tổng số slot ({totalDraftSlotCount}) phải chia hết cho {session.TeamCount}.");
        }

        session.TeamSize = totalDraftSlotCount / session.TeamCount;
        var expectedSlots = session.TeamCount * (session.TeamSize - 1);

        if (draftPool.Count != expectedSlots)
        {
            return BadRequest<DraftStateResponse>(
                $"Cần đúng {expectedSlots} slot còn lại để draft, hiện có {draftPool.Count} slot.");
        }

        var balancedRandomPool = BuildGenderBalancedRandomPool(draftPool, session.TeamCount);
        var rounds = balancedRandomPool
            .Chunk(session.TeamCount)
            .Select((slots, index) =>
            {
                var round = new DraftRound
                {
                    SessionId = sessionId,
                    RoundNumber = index + 1,
                    Label = RoundLabels.ElementAtOrDefault(index) ?? $"Vòng {index + 1}",
                    Status = index == 0 ? DraftRoundStatus.Active : DraftRoundStatus.Waiting
                };

                var shuffledSlots = Shuffle(slots).ToList();
                for (var bagIndex = 0; bagIndex < shuffledSlots.Count; bagIndex += 1)
                {
                    round.BlindBags.Add(new BlindBag
                    {
                        SessionId = sessionId,
                        RoundId = round.Id,
                        DraftSlotId = shuffledSlots[bagIndex].Id,
                        BagNumber = bagIndex + 1
                    });
                }

                return round;
            })
            .ToList();

        db.DraftRounds.AddRange(rounds);
        await db.SaveChangesAsync();

        var orderedTeams = session.Teams.OrderBy(team => team.Name).ToList();
        var turnOrder = 1;
        foreach (var round in rounds)
        {
            foreach (var team in orderedTeams)
            {
                db.DraftTurns.Add(new DraftTurn
                {
                    SessionId = sessionId,
                    RoundId = round.Id,
                    TeamId = team.Id,
                    CaptainSessionPlayerId = team.CaptainSessionPlayerId!,
                    TurnOrder = turnOrder,
                    Status = turnOrder == 1 ? DraftTurnStatus.Active : DraftTurnStatus.Waiting
                });
                turnOrder += 1;
            }
        }

        var firstTeam = orderedTeams[0];
        session.Status = SessionStatus.Drafting;
        session.CurrentRoundNumber = 1;
        session.CurrentTurnTeamId = firstTeam.Id;
        session.CurrentTurnCaptainSessionPlayerId = firstTeam.CaptainSessionPlayerId;
        session.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();
        await transaction.CommitAsync();

        return await GetDraftStateAsync(adminUserId, sessionId);
    }

    public async Task<ServiceResult<DraftStateResponse>> UndoLastDraftPickAsync(
        string adminUserId,
        string sessionId)
    {
        await using var transaction = await db.Database.BeginTransactionAsync();
        var session = await LoadSessionForAdmin(adminUserId, sessionId).SingleOrDefaultAsync();
        if (session is null)
        {
            return NotFound<DraftStateResponse>("Không tìm thấy session.");
        }

        if (session.Status is not (SessionStatus.Drafting or SessionStatus.Finished))
        {
            return BadRequest<DraftStateResponse>("Chỉ có thể hoàn tác khi draft đang chạy hoặc vừa hoàn tất.");
        }

        var lastCompletedTurn = await db.DraftTurns
            .Include(turn => turn.Round)
            .Include(turn => turn.Team)
            .Include(turn => turn.CaptainSessionPlayer)
            .Include(turn => turn.OpenedBag)
            .Where(turn =>
                turn.SessionId == sessionId &&
                turn.Status == DraftTurnStatus.Completed &&
                turn.OpenedBagId != null)
            .OrderByDescending(turn => turn.CompletedAt)
            .ThenByDescending(turn => turn.TurnOrder)
            .FirstOrDefaultAsync();

        if (lastCompletedTurn is null || lastCompletedTurn.OpenedBag is null)
        {
            return BadRequest<DraftStateResponse>("Chưa có lượt bốc nào để hoàn tác.");
        }

        var openedBag = lastCompletedTurn.OpenedBag;
        var assignedSlotId = openedBag.PreparedDraftSlotId ?? openedBag.DraftSlotId;
        var now = DateTimeOffset.UtcNow;

        await db.DraftTurns
            .Where(turn =>
                turn.SessionId == sessionId &&
                turn.TurnOrder > lastCompletedTurn.TurnOrder &&
                turn.Status != DraftTurnStatus.Completed)
            .ExecuteUpdateAsync(updates => updates
                .SetProperty(turn => turn.Status, DraftTurnStatus.Waiting)
                .SetProperty(turn => turn.OpenedBagId, (string?)null)
                .SetProperty(turn => turn.CompletedAt, (DateTimeOffset?)null));

        var bagRows = await db.BlindBags
            .Where(bag => bag.Id == openedBag.Id && bag.IsOpened)
            .ExecuteUpdateAsync(updates => updates
                .SetProperty(bag => bag.IsOpened, false)
                .SetProperty(bag => bag.OpenedByUserId, (string?)null)
                .SetProperty(bag => bag.OpenedForTeamId, (string?)null)
                .SetProperty(bag => bag.OpenedAt, (DateTimeOffset?)null)
                .SetProperty(bag => bag.PreparedDraftSlotId, (string?)null));

        var slotRows = await db.DraftSlots
            .Where(slot => slot.Id == assignedSlotId && slot.AssignedTeamId == lastCompletedTurn.TeamId)
            .ExecuteUpdateAsync(updates => updates
                .SetProperty(slot => slot.AssignedTeamId, (string?)null));

        var turnRows = await db.DraftTurns
            .Where(turn => turn.Id == lastCompletedTurn.Id && turn.Status == DraftTurnStatus.Completed)
            .ExecuteUpdateAsync(updates => updates
                .SetProperty(turn => turn.Status, DraftTurnStatus.Active)
                .SetProperty(turn => turn.OpenedBagId, (string?)null)
                .SetProperty(turn => turn.CompletedAt, (DateTimeOffset?)null));

        if (bagRows != 1 || slotRows != 1 || turnRows != 1)
        {
            await transaction.RollbackAsync();
            return Conflict<DraftStateResponse>("Không thể hoàn tác lượt bốc này. Vui lòng tải lại trạng thái draft.");
        }

        await db.DraftRounds
            .Where(round => round.SessionId == sessionId && round.RoundNumber < lastCompletedTurn.Round.RoundNumber)
            .ExecuteUpdateAsync(updates => updates.SetProperty(round => round.Status, DraftRoundStatus.Completed));
        await db.DraftRounds
            .Where(round => round.Id == lastCompletedTurn.RoundId)
            .ExecuteUpdateAsync(updates => updates.SetProperty(round => round.Status, DraftRoundStatus.Active));
        await db.DraftRounds
            .Where(round => round.SessionId == sessionId && round.RoundNumber > lastCompletedTurn.Round.RoundNumber)
            .ExecuteUpdateAsync(updates => updates.SetProperty(round => round.Status, DraftRoundStatus.Waiting));

        session.Status = SessionStatus.Drafting;
        session.CurrentRoundNumber = lastCompletedTurn.Round.RoundNumber;
        session.CurrentTurnTeamId = lastCompletedTurn.TeamId;
        session.CurrentTurnCaptainSessionPlayerId = lastCompletedTurn.CaptainSessionPlayerId;
        session.UpdatedAt = now;

        await RecalculateTeamScore(lastCompletedTurn.TeamId);
        await db.SaveChangesAsync();
        await transaction.CommitAsync();

        return await GetDraftStateAsync(adminUserId, sessionId);
    }

    public async Task<ServiceResult<DraftStateResponse>> GetDraftStateAsync(
        string adminUserId,
        string sessionId)
    {
        var session = await LoadSessionForAdmin(adminUserId, sessionId).SingleOrDefaultAsync();
        if (session is null)
        {
            return NotFound<DraftStateResponse>("Không tìm thấy session.");
        }

        var totalRounds = await db.DraftRounds.CountAsync(round => round.SessionId == sessionId);
        var activeTurn = await db.DraftTurns
            .Include(turn => turn.Team)
            .Include(turn => turn.Round)
            .Include(turn => turn.CaptainSessionPlayer)
            .Where(turn => turn.SessionId == sessionId && turn.Status == DraftTurnStatus.Active)
            .SingleOrDefaultAsync();

        var bags = activeTurn is null
            ? []
            : await db.BlindBags
                .Include(bag => bag.DraftSlot)
                .Where(bag => bag.RoundId == activeTurn.RoundId)
                .OrderBy(bag => bag.BagNumber)
                .Select(bag => new BlindBagStateResponse(
                    bag.Id,
                    $"Túi {bag.BagNumber}",
                    bag.IsOpened,
                    bag.IsOpened
                        ? new RevealedSlotResponse(
                            bag.DraftSlot.Id,
                            bag.DraftSlot.DisplayName,
                            bag.DraftSlot.Type,
                            bag.DraftSlot.Role,
                            bag.DraftSlot.Gender,
                            bag.DraftSlot.AverageScore)
                        : null))
                .ToListAsync();

        if (activeTurn is not null)
        {
            var preparedBagRows = await db.BlindBags
                .Include(bag => bag.DraftSlot)
                .Include(bag => bag.PreparedDraftSlot)
                .Where(bag => bag.RoundId == activeTurn.RoundId)
                .OrderBy(bag => bag.BagNumber)
                .ToListAsync();

            bags = preparedBagRows
                .Select(bag =>
                {
                    var revealedSlot = bag.PreparedDraftSlot ?? bag.DraftSlot;
                    return new BlindBagStateResponse(
                        bag.Id,
                        $"Túi {bag.BagNumber}",
                        bag.IsOpened,
                        bag.IsOpened ? ToRevealedSlot(revealedSlot) : null);
                })
                .ToList();
        }

        var teamPreview = await BuildTeamPreview(sessionId);
        var lastOpened = await db.BlindBags
            .Include(bag => bag.Round)
            .Include(bag => bag.DraftSlot)
            .Include(bag => bag.PreparedDraftSlot)
            .Include(bag => bag.OpenedForTeam)
            .Where(bag => bag.SessionId == sessionId && bag.IsOpened)
            .OrderByDescending(bag => bag.Round.RoundNumber)
            .ThenByDescending(bag => bag.BagNumber)
            .FirstOrDefaultAsync();

        var lastOpenedResponse = lastOpened is null || lastOpened.OpenedForTeam is null
            ? null
            : new OpenedBagResultResponse(
                $"{GetCaptainNameForTeam(teamPreview, lastOpened.OpenedForTeamId)} đã khui túi và bốc được {lastOpened.DraftSlot.DisplayName} cho {lastOpened.OpenedForTeam.Name}.",
                ToRevealedSlot(lastOpened.DraftSlot),
                new TeamSummary(lastOpened.OpenedForTeam.Id, lastOpened.OpenedForTeam.Name));

        if (lastOpened is not null && lastOpened.OpenedForTeam is not null)
        {
            var lastOpenedSlot = lastOpened.PreparedDraftSlot ?? lastOpened.DraftSlot;
            lastOpenedResponse = new OpenedBagResultResponse(
                $"{GetCaptainNameForTeam(teamPreview, lastOpened.OpenedForTeamId)} đã khui túi và bốc được {lastOpenedSlot.DisplayName} cho {lastOpened.OpenedForTeam.Name}.",
                ToRevealedSlot(lastOpenedSlot),
                new TeamSummary(lastOpened.OpenedForTeam.Id, lastOpened.OpenedForTeam.Name));
        }

        var canOpen = session.Status == SessionStatus.Drafting && activeTurn is not null;
        var message = activeTurn is null
            ? session.Status == SessionStatus.Finished
                ? "Draft đã hoàn tất."
                : "Chưa có lượt draft đang hoạt động."
            : $"Đưa điện thoại cho {activeTurn.CaptainSessionPlayer.DisplayName} khui túi cho {activeTurn.Team.Name}.";

        var response = new DraftStateResponse(
            session.Status,
            activeTurn?.Round.RoundNumber,
            totalRounds,
            activeTurn is null ? null : new TeamSummary(activeTurn.Team.Id, activeTurn.Team.Name),
            activeTurn is null ? null : new CaptainSummary(activeTurn.CaptainSessionPlayer.Id, activeTurn.CaptainSessionPlayer.DisplayName),
            new DraftViewerResponse(adminUserId, "Admin", canOpen, "OneDeviceAdmin"),
            bags,
            teamPreview,
            message,
            lastOpenedResponse,
            DraftBoardStateToken.Create(teamPreview));

        return ServiceResult<DraftStateResponse>.Success(response);
    }

    public async Task<ServiceResult<OpenBagResponse>> OpenBagAsync(
        string adminUserId,
        string sessionId,
        string bagId)
    {
        await using var transaction = await db.Database.BeginTransactionAsync();
        var session = await LoadSessionForAdmin(adminUserId, sessionId).SingleOrDefaultAsync();
        if (session is null)
        {
            return NotFound<OpenBagResponse>("Không tìm thấy session.");
        }

        if (session.Status != SessionStatus.Drafting)
        {
            return BadRequest<OpenBagResponse>("Session chưa ở trạng thái Drafting.");
        }

        var activeTurns = await db.DraftTurns
            .Include(turn => turn.Team)
            .Include(turn => turn.Round)
            .Include(turn => turn.CaptainSessionPlayer)
            .Where(turn => turn.SessionId == sessionId && turn.Status == DraftTurnStatus.Active)
            .ToListAsync();

        if (activeTurns.Count != 1)
        {
            return ServiceResult<OpenBagResponse>.Failure(
                StatusCodes.Status409Conflict,
                "Trạng thái lượt bốc không hợp lệ. Vui lòng tải lại.");
        }

        var activeTurn = activeTurns[0];
        var bag = await db.BlindBags
            .Include(item => item.DraftSlot)
            .Include(item => item.PreparedDraftSlot)
            .SingleOrDefaultAsync(item => item.Id == bagId && item.SessionId == sessionId);

        if (bag is null)
        {
            return NotFound<OpenBagResponse>("Không tìm thấy túi.");
        }

        if (bag.RoundId != activeTurn.RoundId)
        {
            return BadRequest<OpenBagResponse>("Túi này không thuộc vòng bốc hiện tại.");
        }

        if (bag.IsOpened)
        {
            return Conflict<OpenBagResponse>("Túi đã được mở. Vui lòng tải lại trạng thái draft.");
        }

        if (false && bag.DraftSlot.AssignedTeamId is not null)
        {
            return Conflict<OpenBagResponse>("Slot trong túi đã được xếp vào team khác.");
        }

        var preparedSlot = bag.PreparedDraftSlot;
        if (preparedSlot is null || preparedSlot.AssignedTeamId is not null)
        {
            preparedSlot = await PrepareSlotForBagAsync(session, activeTurn.TeamId, bag);
        }

        if (preparedSlot is null)
        {
            return Conflict<OpenBagResponse>("Không còn slot hợp lệ để khui cho team hiện tại.");
        }

        var now = DateTimeOffset.UtcNow;
        var bagRows = await db.BlindBags
            .Where(item =>
                item.Id == bag.Id &&
                item.RoundId == activeTurn.RoundId &&
                !item.IsOpened)
            .ExecuteUpdateAsync(updates => updates
                .SetProperty(item => item.IsOpened, true)
                .SetProperty(item => item.OpenedByUserId, adminUserId)
                .SetProperty(item => item.OpenedForTeamId, activeTurn.TeamId)
                .SetProperty(item => item.OpenedAt, now));

        var slotRows = await db.DraftSlots
            .Where(slot => slot.Id == preparedSlot.Id && slot.AssignedTeamId == null)
            .ExecuteUpdateAsync(updates => updates
                .SetProperty(slot => slot.AssignedTeamId, activeTurn.TeamId));

        var turnRows = await db.DraftTurns
            .Where(turn => turn.Id == activeTurn.Id && turn.Status == DraftTurnStatus.Active)
            .ExecuteUpdateAsync(updates => updates
                .SetProperty(turn => turn.Status, DraftTurnStatus.Completed)
                .SetProperty(turn => turn.OpenedBagId, bag.Id)
                .SetProperty(turn => turn.CompletedAt, now));

        if (bagRows != 1 || slotRows != 1 || turnRows != 1)
        {
            await transaction.RollbackAsync();
            return Conflict<OpenBagResponse>("Túi đã được mở hoặc lượt bốc đã thay đổi. Vui lòng tải lại.");
        }

        var preferenceAssignment = await ApplyTeamPreferenceGroupAsync(
            session,
            preparedSlot.Id,
            activeTurn.TeamId);
        if (!preferenceAssignment.IsSuccess)
        {
            await transaction.RollbackAsync();
            return Conflict<OpenBagResponse>(
                preferenceAssignment.ErrorMessage ?? "Không thể giữ nhóm muốn chung team trong lượt draft này.");
        }

        await RecalculateTeamScore(activeTurn.TeamId);

        var nextTurn = await ActivateNextAvailableTurn(session, sessionId, now);

        session.UpdatedAt = now;
        await db.SaveChangesAsync();
        await transaction.CommitAsync();

        var assignedTeam = new TeamSummary(activeTurn.Team.Id, activeTurn.Team.Name);
        var revealedSlot = ToRevealedSlot(preparedSlot);
        var groupedNames = new List<string>();
        var groupedText = string.Empty;
        var response = new OpenBagResponse(
            $"{activeTurn.CaptainSessionPlayer.DisplayName} đã khui túi và bốc được {bag.DraftSlot.DisplayName} cho {activeTurn.Team.Name}.",
            revealedSlot,
            assignedTeam,
            nextTurn is null
                ? null
                : new NextTurnResponse(
                    nextTurn.Team.Name,
                    nextTurn.CaptainSessionPlayer.DisplayName,
                    nextTurn.Round.RoundNumber));

        response = response with
        {
            Message = $"{activeTurn.CaptainSessionPlayer.DisplayName} đã khui túi và bốc được {preparedSlot.DisplayName} cho {activeTurn.Team.Name}."
        };

        if (groupedNames.Count > 0)
        {
            response = response with { Message = $"{response.Message}{groupedText}" };
        }

        return ServiceResult<OpenBagResponse>.Success(response);
    }

    public async Task<ServiceResult<PrepareRevealResponse>> PrepareBagRevealAsync(
        string adminUserId,
        string sessionId,
        string bagId)
    {
        var session = await LoadSessionForAdmin(adminUserId, sessionId).SingleOrDefaultAsync();
        if (session is null)
        {
            return NotFound<PrepareRevealResponse>("Không tìm thấy session.");
        }

        if (session.Status != SessionStatus.Drafting)
        {
            return BadRequest<PrepareRevealResponse>("Session chưa ở trạng thái Drafting.");
        }

        var activeTurns = await db.DraftTurns
            .Include(turn => turn.Team)
            .Include(turn => turn.Round)
            .Include(turn => turn.CaptainSessionPlayer)
            .Where(turn => turn.SessionId == sessionId && turn.Status == DraftTurnStatus.Active)
            .ToListAsync();

        if (activeTurns.Count != 1)
        {
            return ServiceResult<PrepareRevealResponse>.Failure(
                StatusCodes.Status409Conflict,
                "Trạng thái lượt bốc không hợp lệ. Vui lòng tải lại.");
        }

        var activeTurn = activeTurns[0];
        var bag = await db.BlindBags
            .Include(item => item.DraftSlot)
            .Include(item => item.PreparedDraftSlot)
            .SingleOrDefaultAsync(item => item.Id == bagId && item.SessionId == sessionId);

        if (bag is null)
        {
            return NotFound<PrepareRevealResponse>("Không tìm thấy túi.");
        }

        if (bag.RoundId != activeTurn.RoundId)
        {
            return BadRequest<PrepareRevealResponse>("Túi này không thuộc vòng bốc hiện tại.");
        }

        if (bag.IsOpened)
        {
            return Conflict<PrepareRevealResponse>("Túi đã được mở. Vui lòng tải lại trạng thái draft.");
        }

        if (false && bag.DraftSlot.AssignedTeamId is not null)
        {
            return Conflict<PrepareRevealResponse>("Slot trong túi đã được xếp vào team khác.");
        }

        var preparedSlot = bag.PreparedDraftSlot;
        if (preparedSlot is null || preparedSlot.AssignedTeamId is not null)
        {
            preparedSlot = await PrepareSlotForBagAsync(session, activeTurn.TeamId, bag);
        }

        if (preparedSlot is null)
        {
            return Conflict<PrepareRevealResponse>("Không còn slot hợp lệ để khui cho team hiện tại.");
        }

        var response = new PrepareRevealResponse(
            ToRevealedSlot(preparedSlot),
            new TeamSummary(activeTurn.Team.Id, activeTurn.Team.Name),
            new CaptainSummary(activeTurn.CaptainSessionPlayer.Id, activeTurn.CaptainSessionPlayer.DisplayName));

        return ServiceResult<PrepareRevealResponse>.Success(response);
    }

    private async Task<ServiceResult<CaptainsResponse>> ApplyCaptainsAsync(
        string adminUserId,
        string sessionId,
        IReadOnlyList<string> captainIds)
    {
        var session = await LoadSessionForAdmin(adminUserId, sessionId)
            .Include(item => item.Teams)
            .SingleOrDefaultAsync();

        if (session is null)
        {
            return NotFound<CaptainsResponse>("Không tìm thấy session.");
        }

        if (session.Status == SessionStatus.Drafting)
        {
            return BadRequest<CaptainsResponse>("Không thể đổi đại diện khi draft đang chạy.");
        }

        var ids = captainIds.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct().ToList();
        if (ids.Count != session.TeamCount || captainIds.Count != session.TeamCount)
        {
            return BadRequest<CaptainsResponse>("Cần chọn đúng 3 đại diện và không được trùng.");
        }

        var players = await db.SessionPlayers
            .Where(player => player.SessionId == sessionId && ids.Contains(player.Id))
            .ToListAsync();

        if (players.Count != session.TeamCount)
        {
            return BadRequest<CaptainsResponse>("Một hoặc nhiều đại diện không thuộc session này.");
        }

        if (players.Any(player => !IsValidCaptain(player)))
        {
            return BadRequest<CaptainsResponse>("Đại diện phải có mặt và hợp lệ.");
        }

        var orderedTeams = session.Teams.OrderBy(team => team.Name).ToList();
        if (orderedTeams.Count == 0)
        {
            foreach (var teamName in TeamNames)
            {
                var team = new Team { SessionId = sessionId, Name = teamName };
                session.Teams.Add(team);
                orderedTeams.Add(team);
            }
        }

        var teamIdByCaptainId = ids
            .Select((id, index) => new { CaptainId = id, TeamId = orderedTeams[index].Id })
            .ToDictionary(item => item.CaptainId, item => item.TeamId);
        var preferenceError = await ValidateCaptainPreferenceGroupsAsync(sessionId, teamIdByCaptainId);
        if (preferenceError is not null)
        {
            return BadRequest<CaptainsResponse>(preferenceError);
        }
        var sharedSlotError = await ValidateCaptainSharedSlotsAsync(sessionId, teamIdByCaptainId);
        if (sharedSlotError is not null)
        {
            return BadRequest<CaptainsResponse>(sharedSlotError);
        }
        var relationshipError = await ValidatePreDraftRelationshipGraphAsync(sessionId, teamIdByCaptainId);
        if (relationshipError is not null)
        {
            return BadRequest<CaptainsResponse>(relationshipError);
        }

        await ClearDraftRunArtifacts(sessionId);
        await RemoveCaptainSlots(sessionId);

        for (var index = 0; index < ids.Count; index += 1)
        {
            var team = orderedTeams[index];
            var captain = players.Single(player => player.Id == ids[index]);
            team.CaptainSessionPlayerId = captain.Id;
            var captainSlot = new DraftSlot
            {
                SessionId = sessionId,
                Type = DraftSlotType.Single,
                DisplayName = captain.DisplayName,
                Role = captain.Role,
                Gender = captain.Gender,
                AverageScore = captain.Score,
                AssignedTeamId = team.Id,
                IsCaptainSlot = true
            };
            captainSlot.Players.Add(new DraftSlotPlayer
            {
                DraftSlotId = captainSlot.Id,
                SessionPlayerId = captain.Id,
                RotationOrder = 1
            });
            db.DraftSlots.Add(captainSlot);
        }

        session.Status = SessionStatus.CaptainSelection;
        session.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();
        await RecalculateAllTeamScores(sessionId);

        var savedTeams = await db.Teams
            .Include(team => team.CaptainSessionPlayer)
            .Where(team => team.SessionId == sessionId)
            .OrderBy(team => team.Name)
            .ToListAsync();

        return ServiceResult<CaptainsResponse>.Success(ToCaptainsResponse(savedTeams));
    }

    private IReadOnlyList<TrackedEntrySnapshot> CaptureTrackedState()
    {
        db.ChangeTracker.DetectChanges();
        return db.ChangeTracker.Entries()
            .Select(entry => new TrackedEntrySnapshot(
                entry.Entity,
                entry.State,
                entry.Properties.ToDictionary(
                    property => property.Metadata.Name,
                    property => property.CurrentValue,
                    StringComparer.Ordinal),
                entry.Properties.ToDictionary(
                    property => property.Metadata.Name,
                    property => property.OriginalValue,
                    StringComparer.Ordinal),
                entry.Properties
                    .Where(property => property.IsModified)
                    .Select(property => property.Metadata.Name)
                    .ToHashSet(StringComparer.Ordinal)))
            .ToList();
    }

    private void SuspendCallerPendingState(IReadOnlyList<TrackedEntrySnapshot> snapshots)
    {
        foreach (var snapshot in snapshots.Where(snapshot =>
                     snapshot.State is EntityState.Added or EntityState.Modified or EntityState.Deleted))
        {
            db.Entry(snapshot.Entity).State = EntityState.Detached;
        }
    }

    private void RestoreCallerPendingState(IReadOnlyList<TrackedEntrySnapshot> snapshots)
    {
        foreach (var snapshot in snapshots.Where(snapshot =>
                     snapshot.State is EntityState.Added or EntityState.Modified or EntityState.Deleted))
        {
            var snapshotEntry = db.Entry(snapshot.Entity);
            var primaryKey = snapshotEntry.Metadata.FindPrimaryKey();
            Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry? conflict = null;
            if (primaryKey is not null)
            {
                conflict = db.ChangeTracker.Entries()
                    .FirstOrDefault(entry =>
                        !ReferenceEquals(entry.Entity, snapshot.Entity) &&
                        entry.Metadata.ClrType == snapshotEntry.Metadata.ClrType &&
                        primaryKey.Properties.All(property =>
                            snapshot.CurrentValues.TryGetValue(property.Name, out var expected) &&
                            Equals(entry.Property(property.Name).CurrentValue, expected)));
            }

            IReadOnlyDictionary<string, object?>? committedValues = null;
            if (conflict is not null)
            {
                committedValues = conflict.Properties.ToDictionary(
                    property => property.Metadata.Name,
                    property => property.CurrentValue,
                    StringComparer.Ordinal);
                conflict.State = EntityState.Detached;
            }

            RestoreTrackedEntry(snapshot, committedValues);
        }
    }

    private void RestoreTrackedState(IReadOnlyList<TrackedEntrySnapshot> snapshots)
    {
        db.ChangeTracker.Clear();
        foreach (var snapshot in snapshots)
        {
            RestoreTrackedEntry(snapshot);
        }
    }

    private void RestoreTrackedEntry(
        TrackedEntrySnapshot snapshot,
        IReadOnlyDictionary<string, object?>? committedValues = null)
    {
        var entry = db.Entry(snapshot.Entity);
        if (snapshot.State == EntityState.Added)
        {
            entry.State = EntityState.Added;
            foreach (var property in entry.Properties)
            {
                if (snapshot.CurrentValues.TryGetValue(property.Metadata.Name, out var currentValue))
                    property.CurrentValue = currentValue;
                if (snapshot.OriginalValues.TryGetValue(property.Metadata.Name, out var originalValue))
                    property.OriginalValue = originalValue;
            }
            return;
        }

        entry.State = EntityState.Unchanged;
        foreach (var property in entry.Properties)
        {
            var propertyName = property.Metadata.Name;
            var callerModified = snapshot.State == EntityState.Modified &&
                                 snapshot.ModifiedProperties.Contains(propertyName);
            if (!callerModified &&
                snapshot.State == EntityState.Modified &&
                committedValues is not null &&
                committedValues.TryGetValue(propertyName, out var committedValue))
            {
                property.CurrentValue = committedValue;
                property.OriginalValue = committedValue;
            }
            else
            {
                if (snapshot.OriginalValues.TryGetValue(propertyName, out var originalValue))
                    property.OriginalValue = originalValue;
                if (snapshot.CurrentValues.TryGetValue(propertyName, out var currentValue))
                    property.CurrentValue = currentValue;
            }
            property.IsModified = callerModified;
        }

        if (snapshot.State == EntityState.Deleted)
        {
            entry.State = EntityState.Deleted;
            return;
        }

        if (snapshot.State == EntityState.Modified && snapshot.ModifiedProperties.Count == 0)
            entry.State = EntityState.Modified;
    }

    private sealed record TrackedEntrySnapshot(
        object Entity,
        EntityState State,
        IReadOnlyDictionary<string, object?> CurrentValues,
        IReadOnlyDictionary<string, object?> OriginalValues,
        IReadOnlySet<string> ModifiedProperties);

    private IQueryable<MatchSession> LoadSessionForAdmin(string adminUserId, string sessionId)
    {
        return db.MatchSessions.Where(session => session.Id == sessionId && session.AdminUserId == adminUserId);
    }

    private async Task<ServiceResult<TeamPreferencePreview>> BuildTeamPreferencePreviewAsync(
        string adminUserId,
        string sessionId,
        IReadOnlyList<string> requestedPlayerIds,
        ZaloTeamRelationshipOperation operation = ZaloTeamRelationshipOperation.Set)
    {
        var session = await LoadSessionForAdmin(adminUserId, sessionId)
            .AsNoTracking()
            .SingleOrDefaultAsync();
        if (session is null)
            return NotFound<TeamPreferencePreview>("Không tìm thấy session.");
        if (session.Status is SessionStatus.Drafting or SessionStatus.Finished or SessionStatus.Cancelled)
            return BadRequest<TeamPreferencePreview>("Không thể thay đổi nhóm muốn chung team sau khi draft đã bắt đầu.");
        if (session.StartTime is not null && session.StartTime <= DateTimeOffset.UtcNow)
            return BadRequest<TeamPreferencePreview>("Trận đã bắt đầu hoặc đã qua giờ nên không thể thay đổi yêu cầu xếp team.");

        var requestedIds = requestedPlayerIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (requestedIds.Count < 2)
            return BadRequest<TeamPreferencePreview>("Cần chọn ít nhất 2 người muốn chung team.");

        var players = await db.SessionPlayers.AsNoTracking()
            .Where(player => player.SessionId == sessionId)
            .ToListAsync();
        var playerById = players.ToDictionary(player => player.Id, StringComparer.Ordinal);
        if (requestedIds.Any(id => !playerById.TryGetValue(id, out var player) || !player.IsPresent))
            return BadRequest<TeamPreferencePreview>("Một hoặc nhiều người không thuộc danh sách đang tham gia của buổi này.");

        var groups = (await db.TeamPreferenceGroups.AsNoTracking()
            .Include(group => group.Players)
            .Where(group => group.SessionId == sessionId)
            .ToListAsync())
            .OrderBy(group => group.CreatedAt)
            .ToList();
        var sharedSlots = await db.DraftSlots.AsNoTracking()
            .Include(slot => slot.Players)
            .Where(slot => slot.SessionId == sessionId && slot.Type == DraftSlotType.Shared)
            .ToListAsync();
        var separations = await db.TeamSeparationConstraints.AsNoTracking()
            .Where(item => item.SessionId == sessionId)
            .ToListAsync();

        var presentIds = players.Where(player => player.IsPresent).Select(player => player.Id).ToHashSet(StringComparer.Ordinal);
        var selectedIds = requestedIds.ToHashSet(StringComparer.Ordinal);
        var selectedGroupIds = new HashSet<string>(StringComparer.Ordinal);
        var changed = true;
        while (changed)
        {
            changed = false;
            foreach (var group in groups.Where(group => group.Players.Any(link => selectedIds.Contains(link.SessionPlayerId))))
            {
                if (selectedGroupIds.Add(group.Id)) changed = true;
                foreach (var link in group.Players.Where(link => presentIds.Contains(link.SessionPlayerId)))
                    if (selectedIds.Add(link.SessionPlayerId)) changed = true;
            }
            foreach (var slot in sharedSlots.Where(slot => slot.Players.Any(link => selectedIds.Contains(link.SessionPlayerId))))
            {
                foreach (var link in slot.Players.Where(link => presentIds.Contains(link.SessionPlayerId)))
                    if (selectedIds.Add(link.SessionPlayerId)) changed = true;
            }
        }

        var sharedMemberships = sharedSlots
            .SelectMany(slot => slot.Players
                .Where(link => presentIds.Contains(link.SessionPlayerId))
                .Select(link => new { Slot = slot, link.SessionPlayerId }))
            .ToList();
        var duplicateSharedPlayer = sharedMemberships
            .GroupBy(item => item.SessionPlayerId)
            .FirstOrDefault(items => items.Select(item => item.Slot.Id).Distinct(StringComparer.Ordinal).Count() > 1);
        if (duplicateSharedPlayer is not null)
        {
            return Conflict<TeamPreferencePreview>(
                $"Dữ liệu share slot của {playerById[duplicateSharedPlayer.Key].DisplayName} đang bị trùng. Hãy sửa share slot trước.");
        }

        var unitKeyByPlayerId = new Dictionary<string, string>(StringComparer.Ordinal);
        var unitScores = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var slot in sharedSlots)
        {
            var memberIds = slot.Players
                .Select(link => link.SessionPlayerId)
                .Where(presentIds.Contains)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (memberIds.Count == 0) continue;
            var unitKey = $"shared:{slot.Id}";
            foreach (var memberId in memberIds) unitKeyByPlayerId[memberId] = unitKey;
            unitScores[unitKey] = memberIds.Average(id => playerById[id].Score);
        }
        foreach (var player in players.Where(player => player.IsPresent && !unitKeyByPlayerId.ContainsKey(player.Id)))
        {
            var unitKey = $"player:{player.Id}";
            unitKeyByPlayerId[player.Id] = unitKey;
            unitScores[unitKey] = player.Score;
        }

        var selectedUnitKeys = selectedIds.Select(id => unitKeyByPlayerId[id]).ToHashSet(StringComparer.Ordinal);
        var effectiveSlots = selectedUnitKeys.Count;
        var teamSize = Math.Max(1, session.TeamSize);
        var groupScore = selectedUnitKeys.Sum(key => unitScores[key]);
        var groupAverage = effectiveSlots == 0 ? 0 : groupScore / effectiveSlots;
        var targetTeamScore = session.TeamCount <= 0 ? 0 : unitScores.Values.Sum() / session.TeamCount;
        var slotsNeeded = Math.Max(0, teamSize - effectiveSlots);
        var remainingScores = unitScores
            .Where(item => !selectedUnitKeys.Contains(item.Key))
            .Select(item => item.Value)
            .ToList();
        var bestProjectedScore = FindClosestCompletionScore(groupScore, slotsNeeded, remainingScores, targetTeamScore);
        var projectedDeviation = bestProjectedScore is null
            ? double.PositiveInfinity
            : Math.Abs(bestProjectedScore.Value - targetTeamScore);

        var captainIds = await db.Teams.AsNoTracking()
            .Where(team => team.SessionId == sessionId && team.CaptainSessionPlayerId != null)
            .Select(team => team.CaptainSessionPlayerId!)
            .ToListAsync();
        var selectedCaptainNames = selectedIds
            .Where(captainIds.Contains)
            .Select(id => playerById[id].DisplayName)
            .OrderBy(name => name)
            .ToList();

        var conflictingSeparations = separations
            .Where(item => selectedIds.Contains(item.FirstSessionPlayerId) &&
                           selectedIds.Contains(item.SecondSessionPlayerId))
            .ToList();
        (string First, string Second)? requestedPair = requestedIds.Count == 2
            ? OrderPlayerPair(requestedIds[0], requestedIds[1])
            : null;
        var changeOnlyTouchesRequestedPair = requestedPair is not null &&
            conflictingSeparations.All(item =>
                item.FirstSessionPlayerId == requestedPair.Value.First &&
                item.SecondSessionPlayerId == requestedPair.Value.Second);

        string? blockingReason = null;
        if (effectiveSlots > teamSize)
            blockingReason = $"Nhóm gộp chiếm {effectiveSlots} slot nhưng mỗi team chỉ có {teamSize} slot.";
        else if (selectedCaptainNames.Count > 1)
            blockingReason = $"Nhóm có nhiều đội trưởng ({string.Join(", ", selectedCaptainNames)}), nên không thể xếp chung một team.";
        else if (conflictingSeparations.Count > 0 &&
                 !(operation == ZaloTeamRelationshipOperation.Change && changeOnlyTouchesRequestedPair))
        {
            var conflictNames = conflictingSeparations[0];
            blockingReason = $"{playerById[conflictNames.FirstSessionPlayerId].DisplayName} và {playerById[conflictNames.SecondSessionPlayerId].DisplayName} đang có yêu cầu khác team. Hãy đổi hoặc bỏ yêu cầu đó trước.";
        }

        var warnings = new List<string>();
        if (selectedGroupIds.Count > 1)
            warnings.Add($"Yêu cầu này sẽ gộp {selectedGroupIds.Count} nhóm chung team đang có thành một nhóm.");
        if (effectiveSlots == teamSize)
            warnings.Add("Nhóm này chiếm trọn một team, bot không còn quyền chọn người bổ sung cho team đó.");
        if (effectiveSlots >= 3 && groupAverage >= 3.25)
            warnings.Add($"Nhóm có {effectiveSlots} slot mạnh, điểm trung bình {groupAverage:0.##}.");
        if (bestProjectedScore is not null && projectedDeviation >= .75)
            warnings.Add($"Ngay cả phương án bù tốt nhất vẫn lệch khoảng {projectedDeviation:0.##} điểm so với mục tiêu cân bằng.");
        if (bestProjectedScore is null && effectiveSlots <= teamSize)
            warnings.Add("Danh sách hiện chưa đủ người để dự báo điểm cuối của team; bot sẽ tính lại khi draft.");

        var selectedPlayers = selectedIds.Select(id => playerById[id]).ToList();
        if (effectiveSlots >= Math.Max(3, (int)Math.Ceiling(teamSize / 2d)) &&
            selectedPlayers.Select(player => player.Role).Distinct().Count() == 1)
        {
            warnings.Add($"Nhóm chiếm nhiều slot nhưng đều cùng vai trò {selectedPlayers[0].Role}; đội có thể thiếu vị trí.");
        }
        var knownGenders = selectedPlayers
            .Where(player => player.Gender != PlayerGender.Unknown)
            .Select(player => player.Gender)
            .Distinct()
            .ToList();
        if (effectiveSlots >= Math.Max(3, (int)Math.Ceiling(teamSize / 2d)) && knownGenders.Count == 1)
            warnings.Add("Nhóm cố định chiếm nhiều slot và chỉ có một giới tính đã xác nhận; cân bằng giới tính có thể khó hơn.");

        var orderedIds = requestedIds
            .Concat(selectedIds
                .Where(id => !requestedIds.Contains(id, StringComparer.Ordinal))
                .OrderBy(id => playerById[id].DisplayName, StringComparer.OrdinalIgnoreCase))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var alreadyGrouped = selectedGroupIds.Count == 1 && groups
            .Where(group => selectedGroupIds.Contains(group.Id))
            .Select(group => group.Players
                .Where(link => presentIds.Contains(link.SessionPlayerId))
                .Select(link => link.SessionPlayerId)
                .ToHashSet(StringComparer.Ordinal))
            .Single()
            .SetEquals(selectedIds);
        if (operation == ZaloTeamRelationshipOperation.Clear)
        {
            var exactRequestedGroup = groups.Any(group =>
            {
                var memberIds = group.Players
                    .Where(link => presentIds.Contains(link.SessionPlayerId))
                    .Select(link => link.SessionPlayerId)
                    .ToHashSet(StringComparer.Ordinal);
                return memberIds.SetEquals(requestedIds);
            });
            if (!exactRequestedGroup && selectedIds.Count > requestedIds.Count)
                blockingReason = "Hai người đang thuộc một nhóm chung team lớn hơn hoặc liên kết qua share slot. Bot không tự tách cả nhóm; hãy chỉnh nhóm/share slot rõ ràng trước.";
        }
        var stateToken = BuildTeamPreferenceStateToken(
            session,
            players,
            groups,
            sharedSlots,
            captainIds,
            separations);
        var requiresConfirmation = !alreadyGrouped && blockingReason is null &&
            (selectedGroupIds.Count > 1 ||
             effectiveSlots >= Math.Max(3, (int)Math.Ceiling(teamSize / 2d)) ||
             groupAverage >= 3.25 && effectiveSlots >= 3 ||
             projectedDeviation >= .75);

        return ServiceResult<TeamPreferencePreview>.Success(new TeamPreferencePreview(
            sessionId,
            orderedIds,
            orderedIds.Select(id => playerById[id].DisplayName).ToList(),
            selectedGroupIds.OrderBy(id => id).ToList(),
            effectiveSlots,
            teamSize,
            Math.Round(groupScore, 3),
            Math.Round(groupAverage, 3),
            Math.Round(targetTeamScore, 3),
            bestProjectedScore is null ? null : Math.Round(bestProjectedScore.Value, 3),
            double.IsPositiveInfinity(projectedDeviation) ? null : Math.Round(projectedDeviation, 3),
            alreadyGrouped,
            blockingReason is null,
            requiresConfirmation,
            warnings,
            blockingReason,
            stateToken,
            ZaloTeamRelationshipKind.Together,
            operation,
            [],
            operation switch
            {
                ZaloTeamRelationshipOperation.Clear => !selectedGroupIds.Any(),
                _ => alreadyGrouped && conflictingSeparations.Count == 0
            }));
    }

    private async Task<ServiceResult<TeamPreferencePreview>> BuildTeamSeparationPreviewAsync(
        string adminUserId,
        string sessionId,
        IReadOnlyList<string> requestedPlayerIds,
        ZaloTeamRelationshipOperation operation)
    {
        var session = await LoadSessionForAdmin(adminUserId, sessionId)
            .AsNoTracking()
            .SingleOrDefaultAsync();
        if (session is null)
            return NotFound<TeamPreferencePreview>("Không tìm thấy session.");
        if (session.Status is SessionStatus.Drafting or SessionStatus.Finished or SessionStatus.Cancelled)
            return BadRequest<TeamPreferencePreview>("Không thể thay đổi yêu cầu khác team sau khi draft đã bắt đầu.");
        if (session.StartTime is not null && session.StartTime <= DateTimeOffset.UtcNow)
            return BadRequest<TeamPreferencePreview>("Trận đã bắt đầu hoặc đã qua giờ nên không thể thay đổi yêu cầu xếp team.");

        var requestedIds = requestedPlayerIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (requestedIds.Count != 2)
            return BadRequest<TeamPreferencePreview>("Yêu cầu khác team phải có đúng hai người.");

        var players = await db.SessionPlayers.AsNoTracking()
            .Where(player => player.SessionId == sessionId)
            .ToListAsync();
        var playerById = players.ToDictionary(player => player.Id, StringComparer.Ordinal);
        if (requestedIds.Any(id => !playerById.TryGetValue(id, out var player) || !player.IsPresent))
            return BadRequest<TeamPreferencePreview>("Một hoặc nhiều người không thuộc danh sách đang tham gia của buổi này.");

        var groups = await db.TeamPreferenceGroups.AsNoTracking()
            .Include(group => group.Players)
            .Where(group => group.SessionId == sessionId)
            .ToListAsync();
        var sharedSlots = await db.DraftSlots.AsNoTracking()
            .Include(slot => slot.Players)
            .Where(slot => slot.SessionId == sessionId && slot.Type == DraftSlotType.Shared)
            .ToListAsync();
        var separations = await db.TeamSeparationConstraints.AsNoTracking()
            .Where(item => item.SessionId == sessionId)
            .ToListAsync();
        var captainIds = await db.Teams.AsNoTracking()
            .Where(team => team.SessionId == sessionId && team.CaptainSessionPlayerId != null)
            .Select(team => team.CaptainSessionPlayerId!)
            .ToListAsync();

        var presentIds = players.Where(player => player.IsPresent)
            .Select(player => player.Id)
            .ToHashSet(StringComparer.Ordinal);
        var togetherComponent = new HashSet<string>(StringComparer.Ordinal) { requestedIds[0] };
        var changed = true;
        while (changed)
        {
            changed = false;
            foreach (var group in groups.Where(group => group.Players.Any(link => togetherComponent.Contains(link.SessionPlayerId))))
            {
                foreach (var link in group.Players.Where(link => presentIds.Contains(link.SessionPlayerId)))
                    if (togetherComponent.Add(link.SessionPlayerId)) changed = true;
            }
            foreach (var slot in sharedSlots.Where(slot => slot.Players.Any(link => togetherComponent.Contains(link.SessionPlayerId))))
            {
                foreach (var link in slot.Players.Where(link => presentIds.Contains(link.SessionPlayerId)))
                    if (togetherComponent.Add(link.SessionPlayerId)) changed = true;
            }
        }

        var pair = OrderPlayerPair(requestedIds[0], requestedIds[1]);
        var existingSeparations = separations
            .Where(item => item.FirstSessionPlayerId == pair.First && item.SecondSessionPlayerId == pair.Second)
            .ToList();
        var exactTwoPersonGroup = groups.SingleOrDefault(group =>
            group.Players
                .Where(link => presentIds.Contains(link.SessionPlayerId))
                .Select(link => link.SessionPlayerId)
                .ToHashSet(StringComparer.Ordinal)
                .SetEquals(requestedIds));
        var sharedConnection = sharedSlots.Any(slot =>
            slot.Players.Any(link => link.SessionPlayerId == requestedIds[0]) &&
            slot.Players.Any(link => link.SessionPlayerId == requestedIds[1]));
        var forcedTogether = togetherComponent.Contains(requestedIds[1]);
        var safeExactChange = operation == ZaloTeamRelationshipOperation.Change &&
                              forcedTogether &&
                              exactTwoPersonGroup is not null &&
                              togetherComponent.Count == 2 &&
                              !sharedConnection;

        string? blockingReason = null;
        if (operation != ZaloTeamRelationshipOperation.Clear && forcedTogether && !safeExactChange)
        {
            blockingReason = $"{playerById[requestedIds[0]].DisplayName} và {playerById[requestedIds[1]].DisplayName} đang bị ràng buộc chung team qua nhóm hoặc share slot. Bot không tự phá liên kết đó; hãy gỡ quan hệ chung/share slot trước.";
        }

        var warnings = new List<string>();
        if (safeExactChange)
            warnings.Add("Yêu cầu đổi sẽ gỡ nhóm chung team hai người hiện tại rồi tạo ràng buộc khác team.");
        if (operation == ZaloTeamRelationshipOperation.Clear && existingSeparations.Count == 0)
            warnings.Add("Hai người hiện không có ràng buộc khác team để gỡ.");

        var stateToken = BuildTeamPreferenceStateToken(
            session,
            players,
            groups,
            sharedSlots,
            captainIds,
            separations);
        var desiredAlreadyApplied = operation switch
        {
            ZaloTeamRelationshipOperation.Clear => existingSeparations.Count == 0,
            _ => existingSeparations.Count > 0 && !forcedTogether
        };
        return ServiceResult<TeamPreferencePreview>.Success(new TeamPreferencePreview(
            sessionId,
            requestedIds,
            requestedIds.Select(id => playerById[id].DisplayName).ToList(),
            exactTwoPersonGroup is null ? [] : [exactTwoPersonGroup.Id],
            2,
            Math.Max(1, session.TeamSize),
            0,
            0,
            0,
            null,
            null,
            false,
            blockingReason is null,
            !desiredAlreadyApplied,
            warnings,
            blockingReason,
            stateToken,
            ZaloTeamRelationshipKind.Apart,
            operation,
            existingSeparations.Select(item => item.Id).ToList(),
            desiredAlreadyApplied));
    }

    private static (string First, string Second) OrderPlayerPair(string first, string second) =>
        string.CompareOrdinal(first, second) <= 0 ? (first, second) : (second, first);

    private async Task DetachPlayerFromTeamPreferenceGroupsAsync(string sessionId, string playerId)
    {
        var group = await db.TeamPreferenceGroups
            .Include(item => item.Players)
            .SingleOrDefaultAsync(item =>
                item.SessionId == sessionId &&
                item.Players.Any(link => link.SessionPlayerId == playerId));
        if (group is null) return;

        var removedLink = group.Players.Single(link => link.SessionPlayerId == playerId);
        if (group.Players.Count <= 2)
        {
            db.TeamPreferenceGroupPlayers.RemoveRange(group.Players);
            db.TeamPreferenceGroups.Remove(group);
            return;
        }

        db.TeamPreferenceGroupPlayers.Remove(removedLink);
        var remaining = group.Players
            .Where(link => link.SessionPlayerId != playerId)
            .OrderBy(link => link.RotationOrder)
            .ToList();
        for (var index = 0; index < remaining.Count; index += 1)
            remaining[index].RotationOrder = index + 1;
    }

    private static double? FindClosestCompletionScore(
        double fixedScore,
        int slotsNeeded,
        IReadOnlyList<double> remainingScores,
        double targetScore)
    {
        if (slotsNeeded == 0) return fixedScore;
        if (remainingScores.Count < slotsNeeded) return null;

        var totals = Enumerable.Range(0, slotsNeeded + 1)
            .Select(_ => new HashSet<double>())
            .ToArray();
        totals[0].Add(0);
        foreach (var score in remainingScores)
        {
            for (var count = slotsNeeded; count >= 1; count -= 1)
            {
                foreach (var previous in totals[count - 1].ToList())
                    totals[count].Add(Math.Round(previous + score, 3));
            }
        }
        return totals[slotsNeeded]
            .Select(total => fixedScore + total)
            .OrderBy(total => Math.Abs(total - targetScore))
            .FirstOrDefault();
    }

    private static string BuildTeamPreferenceStateToken(
        MatchSession session,
        IReadOnlyList<SessionPlayer> players,
        IReadOnlyList<TeamPreferenceGroup> groups,
        IReadOnlyList<DraftSlot> sharedSlots,
        IReadOnlyList<string> captainIds,
        IReadOnlyList<TeamSeparationConstraint>? separations = null)
    {
        var value = new StringBuilder()
            .Append(session.Id).Append('|').Append(session.Status).Append('|')
            .Append(session.TeamCount).Append('|').Append(session.TeamSize).Append(';');
        foreach (var player in players.OrderBy(player => player.Id))
            value.Append(player.Id).Append(':').Append(player.IsPresent).Append(':').Append(player.Score.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)).Append(';');
        foreach (var group in groups.OrderBy(group => group.Id))
            value.Append("g:").Append(group.Id).Append(':').AppendJoin(',', group.Players.OrderBy(link => link.RotationOrder).Select(link => link.SessionPlayerId)).Append(';');
        foreach (var slot in sharedSlots.OrderBy(slot => slot.Id))
            value.Append("s:").Append(slot.Id).Append(':').AppendJoin(',', slot.Players.OrderBy(link => link.RotationOrder).Select(link => link.SessionPlayerId)).Append(';');
        foreach (var separation in (separations ?? []).OrderBy(item => item.FirstSessionPlayerId).ThenBy(item => item.SecondSessionPlayerId))
            value.Append("a:").Append(separation.FirstSessionPlayerId).Append(':').Append(separation.SecondSessionPlayerId).Append(';');
        value.Append("c:").AppendJoin(',', captainIds.OrderBy(id => id));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value.ToString()))).ToLowerInvariant();
    }

    private async Task<string?> GetSessionAdminUserId(string sessionId)
    {
        return await db.MatchSessions
            .Where(session => session.Id == sessionId)
            .Select(session => session.AdminUserId)
            .SingleOrDefaultAsync();
    }

    private async Task<bool> IsSessionAdmin(string adminUserId, string sessionId)
    {
        return await db.MatchSessions.AnyAsync(session => session.Id == sessionId && session.AdminUserId == adminUserId);
    }

    private async Task<List<SessionPlayer>?> GetCaptainEligiblePlayers(string adminUserId, string sessionId)
    {
        if (!await IsSessionAdmin(adminUserId, sessionId))
        {
            return null;
        }

        return await db.SessionPlayers
            .Where(player =>
                player.SessionId == sessionId &&
                player.IsPresent &&
                (player.IsCaptainEligible || player.IsInsideSharedSlot))
            .ToListAsync();
    }

    private async Task<string?> ValidateCaptainPreferenceGroupsAsync(
        string sessionId,
        IReadOnlyDictionary<string, string> teamIdByCaptainId)
    {
        var groups = await db.TeamPreferenceGroups
            .Include(group => group.Players)
            .Where(group => group.SessionId == sessionId)
            .ToListAsync();

        foreach (var group in groups)
        {
            var captainTeamIds = group.Players
                .Select(groupPlayer => groupPlayer.SessionPlayerId)
                .Where(teamIdByCaptainId.ContainsKey)
                .Select(playerId => teamIdByCaptainId[playerId])
                .Distinct()
                .ToList();

            if (captainTeamIds.Count > 1)
            {
                return "Một nhóm muốn chung team đang có nhiều captain ở các team khác nhau. Hãy chỉ để tối đa một captain trong nhóm đó.";
            }
        }

        return null;
    }

    private async Task<string?> ValidateCaptainSharedSlotsAsync(
        string sessionId,
        IReadOnlyDictionary<string, string> teamIdByCaptainId)
    {
        var captainIds = teamIdByCaptainId.Keys.ToHashSet();
        var sharedSlots = await db.DraftSlots
            .Include(slot => slot.Players)
            .Where(slot =>
                slot.SessionId == sessionId &&
                slot.Type == DraftSlotType.Shared &&
                slot.Players.Any(slotPlayer => captainIds.Contains(slotPlayer.SessionPlayerId)))
            .ToListAsync();

        foreach (var slot in sharedSlots)
        {
            var captainTeamIds = slot.Players
                .Select(slotPlayer => slotPlayer.SessionPlayerId)
                .Where(teamIdByCaptainId.ContainsKey)
                .Select(playerId => teamIdByCaptainId[playerId])
                .Distinct()
                .ToList();

            if (captainTeamIds.Count > 1)
            {
                return "Một slot thay phiên đang có nhiều captain ở các team khác nhau. Hãy chỉ để tối đa một captain trong slot đó.";
            }
        }

        return null;
    }

    private async Task<IReadOnlyDictionary<string, string>> GetCurrentCaptainTeamMapAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        var captains = await db.Teams.AsNoTracking()
            .Where(team => team.SessionId == sessionId && team.CaptainSessionPlayerId != null)
            .Select(team => new
            {
                CaptainId = team.CaptainSessionPlayerId!,
                TeamId = team.Id
            })
            .ToListAsync(cancellationToken);
        return captains.ToDictionary(
            item => item.CaptainId,
            item => item.TeamId,
            StringComparer.Ordinal);
    }

    private async Task<string?> ValidatePreDraftRelationshipGraphAsync(
        string sessionId,
        IReadOnlyDictionary<string, string>? teamIdByCaptainId = null,
        IReadOnlyCollection<string>? extraTogetherPlayerIds = null,
        CancellationToken cancellationToken = default)
    {
        var players = await db.SessionPlayers.AsNoTracking()
            .Where(player => player.SessionId == sessionId)
            .Select(player => new { player.Id, player.DisplayName, player.IsPresent })
            .ToListAsync(cancellationToken);
        var relevantIds = players
            .Where(player => player.IsPresent)
            .Select(player => player.Id)
            .ToHashSet(StringComparer.Ordinal);
        if (extraTogetherPlayerIds is not null)
            relevantIds.UnionWith(extraTogetherPlayerIds.Where(id => !string.IsNullOrWhiteSpace(id)));
        if (relevantIds.Count == 0) return null;

        var parent = relevantIds.ToDictionary(id => id, id => id, StringComparer.Ordinal);

        string Find(string id)
        {
            var root = id;
            while (!string.Equals(parent[root], root, StringComparison.Ordinal))
                root = parent[root];
            while (!string.Equals(parent[id], id, StringComparison.Ordinal))
            {
                var next = parent[id];
                parent[id] = root;
                id = next;
            }
            return root;
        }

        void Union(string first, string second)
        {
            if (!parent.ContainsKey(first) || !parent.ContainsKey(second)) return;
            var firstRoot = Find(first);
            var secondRoot = Find(second);
            if (!string.Equals(firstRoot, secondRoot, StringComparison.Ordinal))
                parent[secondRoot] = firstRoot;
        }

        void UnionAll(IEnumerable<string> ids)
        {
            var members = ids
                .Where(relevantIds.Contains)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (members.Count < 2) return;
            for (var index = 1; index < members.Count; index += 1)
                Union(members[0], members[index]);
        }

        var preferenceGroups = await db.TeamPreferenceGroups.AsNoTracking()
            .Include(group => group.Players)
            .Where(group => group.SessionId == sessionId)
            .ToListAsync(cancellationToken);
        foreach (var group in preferenceGroups)
            UnionAll(group.Players.Select(link => link.SessionPlayerId));

        var sharedSlots = await db.DraftSlots.AsNoTracking()
            .Include(slot => slot.Players)
            .Where(slot => slot.SessionId == sessionId && slot.Type == DraftSlotType.Shared)
            .ToListAsync(cancellationToken);
        foreach (var slot in sharedSlots)
            UnionAll(slot.Players.Select(link => link.SessionPlayerId));
        if (extraTogetherPlayerIds is not null)
            UnionAll(extraTogetherPlayerIds);

        if (teamIdByCaptainId is not null)
        {
            var teamIdsByComponent = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            foreach (var (captainId, teamId) in teamIdByCaptainId)
            {
                if (!relevantIds.Contains(captainId)) continue;
                var root = Find(captainId);
                if (!teamIdsByComponent.TryGetValue(root, out var teamIds))
                {
                    teamIds = new HashSet<string>(StringComparer.Ordinal);
                    teamIdsByComponent[root] = teamIds;
                }
                teamIds.Add(teamId);
            }
            if (teamIdsByComponent.Values.Any(teamIds => teamIds.Count > 1))
                return "Một cụm chung team/share slot đang nối nhiều captain thuộc các team khác nhau. Hãy tách quan hệ đó trước khi chọn captain hoặc draft.";
        }

        var separations = await db.TeamSeparationConstraints.AsNoTracking()
            .Where(item => item.SessionId == sessionId)
            .ToListAsync(cancellationToken);
        var namesById = players.ToDictionary(player => player.Id, player => player.DisplayName, StringComparer.Ordinal);
        foreach (var separation in separations)
        {
            if (!relevantIds.Contains(separation.FirstSessionPlayerId) ||
                !relevantIds.Contains(separation.SecondSessionPlayerId))
                continue;
            if (!string.Equals(
                    Find(separation.FirstSessionPlayerId),
                    Find(separation.SecondSessionPlayerId),
                    StringComparison.Ordinal))
                continue;
            var firstName = namesById.GetValueOrDefault(separation.FirstSessionPlayerId, separation.FirstSessionPlayerId);
            var secondName = namesById.GetValueOrDefault(separation.SecondSessionPlayerId, separation.SecondSessionPlayerId);
            return $"{firstName} và {secondName} đang có yêu cầu khác team nhưng lại bị nối chung team qua nhóm hoặc share slot. Hãy gỡ một trong hai quan hệ trước.";
        }

        return null;
    }

    internal async Task<string?> ValidateAssignedTeamRelationshipsAsync(
        string sessionId,
        IReadOnlyCollection<DraftSlot> slots,
        IReadOnlyDictionary<string, string?>? playerTeamOverrides = null,
        IReadOnlySet<string>? inactivePlayerIds = null,
        CancellationToken cancellationToken = default)
    {
        var players = await db.SessionPlayers.AsNoTracking()
            .Where(player => player.SessionId == sessionId)
            .Select(player => new { player.Id, player.DisplayName, player.IsPresent })
            .ToListAsync(cancellationToken);
        var namesById = players.ToDictionary(player => player.Id, player => player.DisplayName, StringComparer.Ordinal);
        var activePlayerIds = players
            .Where(player => player.IsPresent)
            .Select(player => player.Id)
            .ToHashSet(StringComparer.Ordinal);
        if (inactivePlayerIds is not null)
            activePlayerIds.ExceptWith(inactivePlayerIds);
        if (playerTeamOverrides is not null)
        {
            foreach (var (playerId, teamId) in playerTeamOverrides)
            {
                if (teamId is null) activePlayerIds.Remove(playerId);
                else activePlayerIds.Add(playerId);
            }
        }

        var teamByPlayerId = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var slot in slots.Where(slot => slot.AssignedTeamId is not null))
        {
            foreach (var link in slot.Players.Where(link => activePlayerIds.Contains(link.SessionPlayerId)))
            {
                if (teamByPlayerId.TryGetValue(link.SessionPlayerId, out var existingTeamId) &&
                    !string.Equals(existingTeamId, slot.AssignedTeamId, StringComparison.Ordinal))
                {
                    var name = namesById.GetValueOrDefault(link.SessionPlayerId, link.SessionPlayerId);
                    return $"Dữ liệu đội hình không hợp lệ: {name} đang xuất hiện ở nhiều team.";
                }
                teamByPlayerId[link.SessionPlayerId] = slot.AssignedTeamId!;
            }
        }
        if (playerTeamOverrides is not null)
        {
            foreach (var (playerId, teamId) in playerTeamOverrides)
            {
                if (teamId is null) teamByPlayerId.Remove(playerId);
                else teamByPlayerId[playerId] = teamId;
            }
        }

        var groups = await db.TeamPreferenceGroups.AsNoTracking()
            .Include(group => group.Players)
            .Where(group => group.SessionId == sessionId)
            .ToListAsync(cancellationToken);
        foreach (var group in groups)
        {
            var members = group.Players
                .Select(link => link.SessionPlayerId)
                .Where(activePlayerIds.Contains)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            var assignedTeams = members
                .Where(teamByPlayerId.ContainsKey)
                .Select(playerId => teamByPlayerId[playerId])
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (assignedTeams.Count <= 1) continue;
            var memberNames = members
                .Select(playerId => namesById.GetValueOrDefault(playerId, playerId))
                .ToList();
            return $"Thao tác này sẽ tách nhóm muốn chung team ({string.Join(", ", memberNames)}). Hãy đổi hoặc bỏ quan hệ chung team trước.";
        }

        var separations = await db.TeamSeparationConstraints.AsNoTracking()
            .Where(item => item.SessionId == sessionId)
            .ToListAsync(cancellationToken);
        foreach (var separation in separations)
        {
            if (!activePlayerIds.Contains(separation.FirstSessionPlayerId) ||
                !activePlayerIds.Contains(separation.SecondSessionPlayerId) ||
                !teamByPlayerId.TryGetValue(separation.FirstSessionPlayerId, out var firstTeamId) ||
                !teamByPlayerId.TryGetValue(separation.SecondSessionPlayerId, out var secondTeamId) ||
                !string.Equals(firstTeamId, secondTeamId, StringComparison.Ordinal))
                continue;
            var firstName = namesById.GetValueOrDefault(separation.FirstSessionPlayerId, separation.FirstSessionPlayerId);
            var secondName = namesById.GetValueOrDefault(separation.SecondSessionPlayerId, separation.SecondSessionPlayerId);
            return $"Thao tác này sẽ xếp {firstName} và {secondName} vào cùng team, trái với yêu cầu khác team hiện tại.";
        }

        return null;
    }

    private async Task AttachCaptainSharedSlots(
        string sessionId,
        IReadOnlyDictionary<string, string> teamIdByCaptainId)
    {
        var captainIds = teamIdByCaptainId.Keys.ToHashSet();
        var sharedSlots = await db.DraftSlots
            .Include(slot => slot.Players)
            .Where(slot =>
                slot.SessionId == sessionId &&
                slot.Type == DraftSlotType.Shared &&
                !slot.IsCaptainSlot &&
                slot.Players.Any(slotPlayer => captainIds.Contains(slotPlayer.SessionPlayerId)))
            .ToListAsync();

        foreach (var slot in sharedSlots)
        {
            var captainId = slot.Players
                .Select(slotPlayer => slotPlayer.SessionPlayerId)
                .First(captainIds.Contains);
            slot.AssignedTeamId = teamIdByCaptainId[captainId];
            slot.IsCaptainSlot = true;

            await RemoveSingleCaptainSlotForPlayer(sessionId, captainId);
        }

        await db.SaveChangesAsync();
    }

    private async Task ClearDraftRunArtifacts(string sessionId)
    {
        var turns = db.DraftTurns.Where(turn => turn.SessionId == sessionId);
        var bags = db.BlindBags.Where(bag => bag.SessionId == sessionId);
        var rounds = db.DraftRounds.Where(round => round.SessionId == sessionId);
        var generatedSingleSlots = db.DraftSlots.Where(slot =>
            slot.SessionId == sessionId &&
            slot.Type == DraftSlotType.Single &&
            !slot.IsCaptainSlot);

        db.DraftTurns.RemoveRange(turns);
        db.BlindBags.RemoveRange(bags);
        db.DraftRounds.RemoveRange(rounds);
        db.DraftSlots.RemoveRange(generatedSingleSlots);
        await db.SaveChangesAsync();

        await db.DraftSlots
            .Where(slot =>
                slot.SessionId == sessionId &&
                slot.Type == DraftSlotType.Shared)
            .ExecuteUpdateAsync(updates => updates
                .SetProperty(slot => slot.AssignedTeamId, (string?)null)
                .SetProperty(slot => slot.IsCaptainSlot, false));
    }

    private async Task RemoveCaptainSlots(string sessionId)
    {
        await db.DraftSlots
            .Where(slot =>
                slot.SessionId == sessionId &&
                slot.Type == DraftSlotType.Shared &&
                slot.IsCaptainSlot)
            .ExecuteUpdateAsync(updates => updates
                .SetProperty(slot => slot.AssignedTeamId, (string?)null)
                .SetProperty(slot => slot.IsCaptainSlot, false));

        var captainSlots = db.DraftSlots.Where(slot =>
            slot.SessionId == sessionId &&
            slot.Type == DraftSlotType.Single &&
            slot.IsCaptainSlot);
        db.DraftSlots.RemoveRange(captainSlots);
        await db.SaveChangesAsync();
    }

    private async Task RemoveCaptainSlotForPlayer(string sessionId, string playerId)
    {
        var captainSlotIds = await db.DraftSlots
            .Where(slot =>
                slot.SessionId == sessionId &&
                slot.Type == DraftSlotType.Single &&
                slot.IsCaptainSlot &&
                slot.Players.Any(slotPlayer => slotPlayer.SessionPlayerId == playerId))
            .Select(slot => slot.Id)
            .ToListAsync();

        if (captainSlotIds.Count == 0)
        {
            return;
        }

        await db.DraftSlotPlayers
            .Where(slotPlayer => captainSlotIds.Contains(slotPlayer.DraftSlotId))
            .ExecuteDeleteAsync();
        await db.DraftSlots
            .Where(slot => captainSlotIds.Contains(slot.Id))
            .ExecuteDeleteAsync();
    }

    private async Task RemoveSingleCaptainSlotForPlayer(string sessionId, string playerId)
    {
        var captainSlotIds = await db.DraftSlots
            .Where(slot =>
                slot.SessionId == sessionId &&
                slot.Type == DraftSlotType.Single &&
                slot.IsCaptainSlot &&
                slot.Players.Any(slotPlayer => slotPlayer.SessionPlayerId == playerId))
            .Select(slot => slot.Id)
            .ToListAsync();

        if (captainSlotIds.Count == 0)
        {
            return;
        }

        await db.DraftSlotPlayers
            .Where(slotPlayer => captainSlotIds.Contains(slotPlayer.DraftSlotId))
            .ExecuteDeleteAsync();
        await db.DraftSlots
            .Where(slot => captainSlotIds.Contains(slot.Id))
            .ExecuteDeleteAsync();
    }

    private async Task EnsureCaptainSlots(MatchSession session)
    {
        var existingCaptainSlotCount = await db.DraftSlots.CountAsync(slot =>
            slot.SessionId == session.Id &&
            slot.IsCaptainSlot);

        if (existingCaptainSlotCount == session.TeamCount)
        {
            return;
        }

        await RemoveCaptainSlots(session.Id);
        foreach (var team in session.Teams)
        {
            var captain = team.CaptainSessionPlayer!;
            var slot = new DraftSlot
            {
                SessionId = session.Id,
                Type = DraftSlotType.Single,
                DisplayName = captain.DisplayName,
                Role = captain.Role,
                Gender = captain.Gender,
                AverageScore = captain.Score,
                AssignedTeamId = team.Id,
                IsCaptainSlot = true
            };
            slot.Players.Add(new DraftSlotPlayer
            {
                DraftSlotId = slot.Id,
                SessionPlayerId = captain.Id,
                RotationOrder = 1
            });
            db.DraftSlots.Add(slot);
        }

        await db.SaveChangesAsync();
    }

    private async Task RecalculateAllTeamScores(string sessionId)
    {
        var teamIds = await db.Teams
            .Where(team => team.SessionId == sessionId)
            .Select(team => team.Id)
            .ToListAsync();

        foreach (var teamId in teamIds)
        {
            await RecalculateTeamScore(teamId);
        }
    }

    private async Task RecalculateTeamScore(string teamId)
    {
        var total = await db.DraftSlots
            .Where(slot => slot.AssignedTeamId == teamId)
            .SumAsync(slot => slot.AverageScore);

        await db.Teams
            .Where(team => team.Id == teamId)
            .ExecuteUpdateAsync(updates => updates.SetProperty(team => team.TotalAverageScore, total));
    }

    private static DraftPlayerSlotResolution ResolveDraftPlayerSlot(
        IReadOnlyList<DraftSlot> slots,
        string playerReference)
    {
        var reference = ZaloBotIntelligence.Normalize(playerReference);
        var all = slots
            .SelectMany(slot => slot.Players.Select(link => new DraftPlayerSlotMatch(
                slot,
                link.SessionPlayer.Id,
                link.SessionPlayer.DisplayName,
                ZaloBotIntelligence.Normalize(link.SessionPlayer.DisplayName))))
            .ToList();
        var exact = all.Where(item => item.NormalizedPlayerName == reference).ToList();
        if (exact.Count == 1) return new(exact[0], null);
        var partial = all.Where(item =>
                reference.Contains(item.NormalizedPlayerName, StringComparison.Ordinal) ||
                item.NormalizedPlayerName.Contains(reference, StringComparison.Ordinal))
            .ToList();
        if (partial.Count == 1) return new(partial[0], null);
        var possible = (exact.Count > 1 ? exact : partial)
            .Select(item => item.PlayerName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(5)
            .ToList();
        return possible.Count > 0
            ? new(null, $"Tên '{playerReference}' chưa đủ rõ. Các tên phù hợp: {string.Join(", ", possible)}.")
            : new(null, $"Không tìm thấy '{playerReference}' trong đội hình đã draft.");
    }

    private static SessionPlayerResolution ResolveSessionPlayer(
        IReadOnlyList<SessionPlayer> players,
        string playerReference)
    {
        var reference = ZaloBotIntelligence.Normalize(playerReference);
        var exact = players.Where(player => ZaloBotIntelligence.Normalize(player.DisplayName) == reference).ToList();
        if (exact.Count == 1) return new(exact[0], null, false);
        var partial = players.Where(player =>
                reference.Contains(ZaloBotIntelligence.Normalize(player.DisplayName), StringComparison.Ordinal) ||
                ZaloBotIntelligence.Normalize(player.DisplayName).Contains(reference, StringComparison.Ordinal))
            .ToList();
        if (partial.Count == 1) return new(partial[0], null, false);
        var possible = (exact.Count > 1 ? exact : partial)
            .Select(player => player.DisplayName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(5)
            .ToList();
        return possible.Count > 0
            ? new(null, $"Tên '{playerReference}' chưa đủ rõ. Các tên phù hợp: {string.Join(", ", possible)}.", false)
            : new(null, $"Không tìm thấy '{playerReference}' trong danh sách.", true);
    }

    private static SessionPlayerResolution ResolveProfilePlayer(
        IReadOnlyList<SessionPlayer> players,
        string playerReference,
        string? zaloUserId,
        string? sessionPlayerId,
        bool allowCreateFromZaloMention = false)
    {
        if (!string.IsNullOrWhiteSpace(sessionPlayerId))
        {
            var byId = players.Where(player => player.Id == sessionPlayerId).ToList();
            return byId.Count == 1
                ? new(byId[0], null, false)
                : new(null, "Người được chọn không còn trong danh sách của trận này.", false);
        }

        if (!string.IsNullOrWhiteSpace(zaloUserId))
        {
            var normalizedZaloId = NormalizeZaloId(zaloUserId);
            var byZaloId = players.Where(player =>
                    NormalizeZaloId(player.PlayerProfile?.ZaloUserId) == normalizedZaloId)
                .ToList();
            if (byZaloId.Count == 1)
            {
                // UID is stronger than display text. Return the existing player and
                // keep its stored identity; stale mention text must not block or rename it.
                return new(byZaloId[0], null, false);
            }
            if (byZaloId.Count > 1)
                return new(null, "UID Zalo này đang gắn với nhiều người trong cùng trận. Admin cần kiểm tra dữ liệu trước khi cập nhật.", false);

            var requestedReference = NormalizePlayerLookup(playerReference);
            var sameNamePlayers = players.Where(player =>
                    NormalizePlayerLookup(player.DisplayName) == requestedReference)
                .ToList();
            if (sameNamePlayers.Count > 0)
            {
                return new(
                    null,
                    $"Xung đột định danh: '{playerReference}' đã có trong trận nhưng chưa được xác minh bằng UID mention này. Bot không tự gắn UID/profile vào player chỉ vì trùng tên.",
                    false);
            }

            return allowCreateFromZaloMention
                ? new(null, "Người được @mention chưa có trong danh sách trận này và sẽ được thêm sau khi xác nhận.", true)
                : new(null, "Người được @mention chưa có trong danh sách trận này.", false);
        }

        var reference = NormalizePlayerLookup(playerReference);
        // Không dùng tên để cập nhật một thành viên Zalo: tên hiển thị có thể
        // trùng hoặc gần giống khách +1. Thành viên trong group phải được
        // @mention để UID trở thành khóa xác thực; fuzzy chỉ dành cho khách.
        var exactMembers = players.Where(player =>
                !string.IsNullOrWhiteSpace(player.PlayerProfile?.ZaloUserId) &&
                NormalizePlayerLookup(player.DisplayName) == reference)
            .ToList();
        var externalPlayers = players.Where(player =>
                string.IsNullOrWhiteSpace(player.PlayerProfile?.ZaloUserId))
            .ToList();
        var exactExternal = externalPlayers
            .Where(player => NormalizePlayerLookup(player.DisplayName) == reference)
            .ToList();
        if (exactExternal.Count == 1 && exactMembers.Count == 0)
            return new(exactExternal[0], null, false);
        if (exactExternal.Count > 1 || exactMembers.Count > 0 && exactExternal.Count > 0)
            return AmbiguousProfileReference(playerReference, exactMembers.Concat(exactExternal).ToList());

        var fuzzyExternal = externalPlayers.Where(player =>
            {
                var candidate = NormalizePlayerLookup(player.DisplayName);
                return candidate.Contains(reference, StringComparison.Ordinal) ||
                       reference.Contains(candidate, StringComparison.Ordinal) ||
                       ZaloBotIntelligence.TokenSimilarity(candidate, reference) >= .72;
            })
            .ToList();
        if (fuzzyExternal.Count == 1 && exactMembers.Count == 0) return new(fuzzyExternal[0], null, false);
        if (exactMembers.Count > 0 && fuzzyExternal.Count > 0)
            return AmbiguousProfileReference(playerReference, exactMembers.Concat(fuzzyExternal).ToList());
        if (fuzzyExternal.Count > 1) return AmbiguousProfileReference(playerReference, fuzzyExternal);

        if (exactMembers.Count > 0)
        {
            return new(
                null,
                $"'{playerReference}' là thành viên Zalo trong danh sách. Hãy @mention đúng người để bot xác thực bằng UID trước khi cập nhật.",
                false);
        }

        var similarMembers = players.Where(player =>
                !string.IsNullOrWhiteSpace(player.PlayerProfile?.ZaloUserId) &&
                ZaloBotIntelligence.TokenSimilarity(
                    NormalizePlayerLookup(player.DisplayName),
                    reference) >= .72)
            .Take(5)
            .ToList();
        if (similarMembers.Count > 0)
        {
            return new(
                null,
                $"Tên '{playerReference}' gần với thành viên Zalo: {string.Join(", ", similarMembers.Select(player => player.DisplayName))}. Hãy @mention đúng người để bot dùng UID trước khi cập nhật.",
                false);
        }

        return new(null, $"Không tìm thấy khách ngoài nhóm có tên gần với '{playerReference}'. Hãy gửi lại tên đầy đủ.", false);
    }

    private static SessionPlayerResolution AmbiguousProfileReference(
        string playerReference,
        IReadOnlyList<SessionPlayer> players)
    {
        var choices = players
            .Select((player, index) => $"{index + 1}. {player.DisplayName}")
            .Take(5);
        return new(
            null,
            $"Tên '{playerReference}' chưa đủ rõ. Bạn muốn cập nhật ai? {string.Join("; ", choices)}. Hãy @mention thành viên Zalo hoặc gõ đúng tên khách ngoài nhóm.",
            false);
    }

    private static string NormalizePlayerLookup(string? value)
    {
        var normalized = ZaloBotIntelligence.Normalize(value ?? string.Empty);
        normalized = Regex.Replace(normalized, @"[^a-z0-9\s]", " ", RegexOptions.CultureInvariant);
        return Regex.Replace(normalized, @"\s+", " ", RegexOptions.CultureInvariant).Trim();
    }

    private static PlayerGender CombinedGender(IReadOnlyList<SessionPlayer> players) =>
        players.Any(player => player.Gender == PlayerGender.Female)
            ? PlayerGender.Female
            : players.Any(player => player.Gender == PlayerGender.Unknown)
                ? PlayerGender.Unknown
                : PlayerGender.Male;

    private async Task<DraftSlot?> PrepareSlotForBagAsync(
        MatchSession session,
        string teamId,
        BlindBag bag)
    {
        var slot = await PickPreparedSlotForTeamAsync(session, teamId);
        if (slot is null)
        {
            return null;
        }

        bag.PreparedDraftSlotId = slot.Id;
        bag.PreparedDraftSlot = slot;
        await db.SaveChangesAsync();
        return slot;
    }

    private async Task<DraftSlot?> PickPreparedSlotForTeamAsync(MatchSession session, string teamId)
    {
        var assignedSlotCount = await db.DraftSlots.CountAsync(slot => slot.AssignedTeamId == teamId);
        var remainingCapacity = session.TeamSize - assignedSlotCount;
        if (remainingCapacity <= 0)
        {
            return null;
        }

        var allSlots = await db.DraftSlots
            .Include(slot => slot.Players)
            .Where(slot => slot.SessionId == session.Id)
            .ToListAsync();
        var unassignedSlots = allSlots
            .Where(slot => !slot.IsCaptainSlot && slot.AssignedTeamId is null)
            .ToList();

        if (unassignedSlots.Count == 0)
        {
            return null;
        }

        var groupPlayers = await db.TeamPreferenceGroupPlayers
            .Join(
                db.TeamPreferenceGroups.Where(group => group.SessionId == session.Id),
                groupPlayer => groupPlayer.TeamPreferenceGroupId,
                group => group.Id,
                (groupPlayer, _) => new
                {
                    groupPlayer.TeamPreferenceGroupId,
                    groupPlayer.SessionPlayerId
            })
            .ToListAsync();
        var separations = await db.TeamSeparationConstraints.AsNoTracking()
            .Where(item => item.SessionId == session.Id)
            .ToListAsync();

        var groupIdByPlayerId = groupPlayers.ToDictionary(
            item => item.SessionPlayerId,
            item => item.TeamPreferenceGroupId);
        var playerIdsByGroupId = groupPlayers
            .GroupBy(item => item.TeamPreferenceGroupId)
            .ToDictionary(
                group => group.Key,
                group => group.Select(item => item.SessionPlayerId).ToHashSet());

        HashSet<string> GetGroupIdsForSlot(DraftSlot slot)
        {
            return slot.Players
                .Select(slotPlayer => slotPlayer.SessionPlayerId)
                .Where(groupIdByPlayerId.ContainsKey)
                .Select(playerId => groupIdByPlayerId[playerId])
                .ToHashSet();
        }

        List<DraftSlot> GetSlotsForGroup(string groupId)
        {
            var playerIds = playerIdsByGroupId[groupId];
            return allSlots
                .Where(slot => slot.Players.Any(slotPlayer => playerIds.Contains(slotPlayer.SessionPlayerId)))
                .ToList();
        }

        List<DraftSlot> GetTogetherUnitSlots(DraftSlot seed)
        {
            var unitIds = new HashSet<string>(StringComparer.Ordinal) { seed.Id };
            var changed = true;
            while (changed)
            {
                changed = false;
                var unitPlayerIds = allSlots
                    .Where(slot => unitIds.Contains(slot.Id))
                    .SelectMany(slot => slot.Players)
                    .Select(link => link.SessionPlayerId)
                    .ToHashSet(StringComparer.Ordinal);
                var unitGroupIds = unitPlayerIds
                    .Where(groupIdByPlayerId.ContainsKey)
                    .Select(playerId => groupIdByPlayerId[playerId])
                    .ToHashSet(StringComparer.Ordinal);
                if (unitGroupIds.Count == 0) continue;
                var groupedPlayerIds = unitGroupIds
                    .SelectMany(groupId => playerIdsByGroupId[groupId])
                    .ToHashSet(StringComparer.Ordinal);
                foreach (var slot in allSlots.Where(slot =>
                             slot.Players.Any(link => groupedPlayerIds.Contains(link.SessionPlayerId))))
                {
                    if (unitIds.Add(slot.Id)) changed = true;
                }
            }
            return allSlots.Where(slot => unitIds.Contains(slot.Id)).ToList();
        }

        var currentTeamPlayerIds = allSlots
            .Where(slot => slot.AssignedTeamId == teamId)
            .SelectMany(slot => slot.Players)
            .Select(link => link.SessionPlayerId)
            .ToHashSet(StringComparer.Ordinal);

        bool IsAllowedForCurrentTeam(DraftSlot seed)
        {
            var unitSlots = GetTogetherUnitSlots(seed);
            if (unitSlots.Any(slot => slot.AssignedTeamId is not null && slot.AssignedTeamId != teamId))
                return false;
            if (unitSlots.Count(slot => slot.AssignedTeamId is null) > remainingCapacity)
                return false;

            var combinedPlayerIds = new HashSet<string>(currentTeamPlayerIds, StringComparer.Ordinal);
            foreach (var playerId in unitSlots
                         .SelectMany(slot => slot.Players)
                         .Select(link => link.SessionPlayerId))
                combinedPlayerIds.Add(playerId);
            return !separations.Any(item =>
                combinedPlayerIds.Contains(item.FirstSessionPlayerId) &&
                combinedPlayerIds.Contains(item.SecondSessionPlayerId));
        }

        var groupTeamAssignments = playerIdsByGroupId.Keys.ToDictionary(
            groupId => groupId,
            groupId => GetSlotsForGroup(groupId)
                .Where(slot => slot.AssignedTeamId is not null)
                .Select(slot => slot.AssignedTeamId!)
                .Distinct()
                .ToList());

        var groupsReservedForCurrentTeam = groupTeamAssignments
            .Where(item => item.Value.Contains(teamId))
            .Select(item => item.Key)
            .ToHashSet();

        var requiredGroupSlots = unassignedSlots
            .Where(slot => GetGroupIdsForSlot(slot).Any(groupsReservedForCurrentTeam.Contains))
            .ToList();
        if (requiredGroupSlots.Count > 0)
        {
            var allowedRequiredSlots = requiredGroupSlots.Where(IsAllowedForCurrentTeam).ToList();
            return allowedRequiredSlots.Count == 0
                ? null
                : await PickBalancedSlotForTeamAsync(session, teamId, allowedRequiredSlots);
        }

        // A persisted same-team preference is a hard allocation constraint, not just a
        // scoring hint. If every team spends its early capacity on ordinary slots, a
        // multi-slot preference group can be stranded later when each team has fewer
        // free places than the group requires. Consume an unresolved group at the first
        // team that can still fit the whole group so random/balance selection cannot make
        // an otherwise valid draft impossible.
        var unresolvedPreferenceSlots = unassignedSlots
            .Where(slot =>
            {
                var slotGroupIds = GetGroupIdsForSlot(slot)
                    .Where(groupId => groupTeamAssignments[groupId].Count == 0)
                    .ToHashSet();
                if (slotGroupIds.Count == 0)
                {
                    return false;
                }

                var requiredSlotCount = unassignedSlots.Count(candidate =>
                    GetGroupIdsForSlot(candidate).Overlaps(slotGroupIds));
                return requiredSlotCount > 1 && requiredSlotCount <= remainingCapacity;
            })
            .ToList();
        if (unresolvedPreferenceSlots.Count > 0)
        {
            return await PickBalancedSlotForTeamAsync(session, teamId, unresolvedPreferenceSlots);
        }

        var validSlots = unassignedSlots
            .Where(slot =>
            {
                var slotGroupIds = GetGroupIdsForSlot(slot);
                if (slotGroupIds.Count == 0)
                {
                    return IsAllowedForCurrentTeam(slot);
                }

                foreach (var groupId in slotGroupIds)
                {
                    var assignedTeams = groupTeamAssignments[groupId];
                    if (assignedTeams.Any(assignedTeamId => assignedTeamId != teamId))
                    {
                        return false;
                    }

                    if (assignedTeams.Count == 0)
                    {
                        var unassignedGroupSlotCount = GetSlotsForGroup(groupId)
                            .Count(groupSlot => groupSlot.AssignedTeamId is null);
                        if (unassignedGroupSlotCount > remainingCapacity)
                        {
                            return false;
                        }
                    }
                }

                return IsAllowedForCurrentTeam(slot);
            })
            .ToList();

        return validSlots.Count == 0
            ? null
            : await PickBalancedSlotForTeamAsync(session, teamId, validSlots);
    }

    private async Task<TeamPreferenceAssignmentResult> ApplyTeamPreferenceGroupAsync(
        MatchSession session,
        string openedDraftSlotId,
        string teamId)
    {
        var openedPlayerIds = await db.DraftSlotPlayers
            .Where(slotPlayer => slotPlayer.DraftSlotId == openedDraftSlotId)
            .Select(slotPlayer => slotPlayer.SessionPlayerId)
            .ToListAsync();

        if (openedPlayerIds.Count == 0)
        {
            return TeamPreferenceAssignmentResult.Success([]);
        }

        var groupIds = await db.TeamPreferenceGroupPlayers
            .Where(groupPlayer => openedPlayerIds.Contains(groupPlayer.SessionPlayerId))
            .Select(groupPlayer => groupPlayer.TeamPreferenceGroupId)
            .Distinct()
            .ToListAsync();

        if (groupIds.Count == 0)
        {
            return TeamPreferenceAssignmentResult.Success([]);
        }

        var groupedPlayerIds = await db.TeamPreferenceGroupPlayers
            .Where(groupPlayer => groupIds.Contains(groupPlayer.TeamPreferenceGroupId))
            .Select(groupPlayer => groupPlayer.SessionPlayerId)
            .Distinct()
            .ToListAsync();

        var linkedSlots = await db.DraftSlots
            .Include(slot => slot.Players)
            .Where(slot =>
                slot.SessionId == session.Id &&
                slot.Id != openedDraftSlotId &&
                !slot.IsCaptainSlot &&
                slot.AssignedTeamId == null &&
                slot.Players.Any(slotPlayer => groupedPlayerIds.Contains(slotPlayer.SessionPlayerId)))
            .ToListAsync();

        if (linkedSlots.Count == 0)
        {
            return TeamPreferenceAssignmentResult.Success([]);
        }

        var assignedSlotCount = await db.DraftSlots.CountAsync(slot => slot.AssignedTeamId == teamId);
        var openCapacity = session.TeamSize - assignedSlotCount;
        if (linkedSlots.Count > openCapacity)
        {
            return TeamPreferenceAssignmentResult.Failure("Team này không còn đủ slot để kéo cả nhóm muốn chung team.");
        }

        foreach (var slot in linkedSlots)
        {
            slot.AssignedTeamId = teamId;
        }

        await db.SaveChangesAsync();
        return TeamPreferenceAssignmentResult.Success(linkedSlots);
    }

    private async Task<DraftTurn?> ActivateNextAvailableTurn(
        MatchSession session,
        string sessionId,
        DateTimeOffset now)
    {
        while (true)
        {
            var nextTurn = await db.DraftTurns
                .Include(turn => turn.Team)
                .Include(turn => turn.Round)
                .Include(turn => turn.CaptainSessionPlayer)
                .Where(turn => turn.SessionId == sessionId && turn.Status == DraftTurnStatus.Waiting)
                .OrderBy(turn => turn.TurnOrder)
                .FirstOrDefaultAsync();

            if (nextTurn is null)
            {
                await FinishDraft(session, sessionId);
                return null;
            }

            var teamSlotCount = await db.DraftSlots.CountAsync(slot => slot.AssignedTeamId == nextTurn.TeamId);
            var roundHasUnopenedBags = await db.BlindBags.AnyAsync(bag =>
                bag.RoundId == nextTurn.RoundId &&
                !bag.IsOpened);

            if (teamSlotCount >= session.TeamSize || !roundHasUnopenedBags)
            {
                await db.DraftTurns
                    .Where(turn => turn.Id == nextTurn.Id && turn.Status == DraftTurnStatus.Waiting)
                    .ExecuteUpdateAsync(updates => updates
                        .SetProperty(turn => turn.Status, DraftTurnStatus.Skipped)
                        .SetProperty(turn => turn.CompletedAt, now));
                continue;
            }

            await db.DraftTurns
                .Where(turn => turn.Id == nextTurn.Id && turn.Status == DraftTurnStatus.Waiting)
                .ExecuteUpdateAsync(updates => updates.SetProperty(turn => turn.Status, DraftTurnStatus.Active));
            await db.DraftRounds
                .Where(round => round.SessionId == sessionId && round.RoundNumber < nextTurn.Round.RoundNumber)
                .ExecuteUpdateAsync(updates => updates.SetProperty(round => round.Status, DraftRoundStatus.Completed));
            await db.DraftRounds
                .Where(round => round.Id == nextTurn.RoundId)
                .ExecuteUpdateAsync(updates => updates.SetProperty(round => round.Status, DraftRoundStatus.Active));

            session.CurrentRoundNumber = nextTurn.Round.RoundNumber;
            session.CurrentTurnTeamId = nextTurn.TeamId;
            session.CurrentTurnCaptainSessionPlayerId = nextTurn.CaptainSessionPlayerId;
            return nextTurn;
        }
    }

    private async Task FinishDraft(MatchSession session, string sessionId)
    {
        await db.DraftRounds
            .Where(round => round.SessionId == sessionId && round.Status != DraftRoundStatus.Completed)
            .ExecuteUpdateAsync(updates => updates.SetProperty(round => round.Status, DraftRoundStatus.Completed));
        session.Status = SessionStatus.Finished;
        session.CurrentRoundNumber = null;
        session.CurrentTurnTeamId = null;
        session.CurrentTurnCaptainSessionPlayerId = null;
    }

    private async Task<IReadOnlyList<TeamPreviewResponse>> BuildTeamPreview(string sessionId)
    {
        var teams = await db.Teams
            .Include(team => team.CaptainSessionPlayer)
            .Where(team => team.SessionId == sessionId)
            .OrderBy(team => team.Name)
            .ToListAsync();

        var teamIds = teams.Select(team => team.Id).ToList();
        var slots = await db.DraftSlots
            .Where(slot => slot.AssignedTeamId != null && teamIds.Contains(slot.AssignedTeamId))
            .OrderByDescending(slot => slot.IsCaptainSlot)
            .ThenBy(slot => slot.DisplayName)
            .ToListAsync();

        return teams
            .Select(team => new TeamPreviewResponse(
                team.Id,
                team.Name,
                team.CaptainSessionPlayer?.DisplayName,
                slots
                    .Where(slot => slot.AssignedTeamId == team.Id)
                    .Select(slot => new TeamSlotPreviewResponse(
                        slot.Id,
                        slot.DisplayName,
                        slot.Type,
                        slot.Gender,
                        slot.IsCaptainSlot,
                        slot.AverageScore))
                    .ToList()))
            .ToList();
    }

    private static CaptainsResponse ToCaptainsResponse(IEnumerable<Team> teams)
    {
        var captainTeams = teams
            .Where(team => team.CaptainSessionPlayer is not null)
            .OrderBy(team => team.Name)
            .Select(team => new CaptainTeamResponse(
                team.Id,
                team.Name,
                team.CaptainSessionPlayerId!,
                team.CaptainSessionPlayer!.DisplayName,
                team.CaptainSessionPlayer.Score))
            .ToList();

        return new CaptainsResponse(captainTeams, EvaluateCaptainBalance(captainTeams.Select(team => team.Score)));
    }

    private static CaptainBalanceResponse EvaluateCaptainBalance(IEnumerable<double> scores)
    {
        var scoreList = scores.ToList();
        if (scoreList.Count < 3)
        {
            return new CaptainBalanceResponse(0, "Missing", "Cần chọn đủ 3 đại diện.");
        }

        var difference = scoreList.Max() - scoreList.Min();
        return difference switch
        {
            <= 0.5 => new CaptainBalanceResponse(difference, "Balanced", null),
            <= 1 => new CaptainBalanceResponse(difference, "SlightlyUnbalanced", "Đại diện hơi lệch nhẹ nhưng vẫn có thể tiếp tục."),
            _ => new CaptainBalanceResponse(difference, "StronglyUnbalanced", "3 đại diện đang lệch trình. Admin nên chọn lại.")
        };
    }

    private static List<SessionPlayer> PickBalancedCaptains(IReadOnlyList<SessionPlayer> players)
    {
        var combos = players
            .SelectMany((first, firstIndex) => players
                .Skip(firstIndex + 1)
                .SelectMany((second, secondIndex) => players
                    .Skip(firstIndex + secondIndex + 2)
                    .Select(third => new[] { first, second, third }.ToList())))
            .ToList();

        var minSpread = combos.Min(GetScoreSpread);
        var acceptableSpread = minSpread switch
        {
            <= 0.5 => 0.5,
            <= 1 => 1,
            _ => minSpread
        };
        var eligibleFemaleCount = players.Count(player => player.Gender == PlayerGender.Female);
        var targetFemaleCaptains = Math.Min(3, eligibleFemaleCount);
        var candidates = combos
            .Where(group => GetScoreSpread(group) <= acceptableSpread)
            .OrderBy(group => Math.Abs(group.Count(player => player.Gender == PlayerGender.Female) - targetFemaleCaptains))
            .ThenBy(_ => Guid.NewGuid())
            .Take(Math.Min(12, combos.Count))
            .ToList();

        var best = candidates[Random.Shared.Next(candidates.Count)];

        return Shuffle(best).ToList();
    }

    private static IReadOnlyList<DraftSlot> BuildGenderBalancedRandomPool(
        IReadOnlyList<DraftSlot> draftPool,
        int teamCount)
    {
        var femaleSlots = Shuffle(draftPool.Where(slot => slot.Gender == PlayerGender.Female)).ToList();
        var otherSlots = Shuffle(draftPool.Where(slot => slot.Gender != PlayerGender.Female)).ToList();
        var result = new List<DraftSlot>(draftPool.Count);

        while (femaleSlots.Count >= teamCount)
        {
            result.AddRange(TakeSlots(femaleSlots, teamCount));
        }

        if (femaleSlots.Count > 0)
        {
            var mixedRound = TakeSlots(femaleSlots, femaleSlots.Count);
            mixedRound.AddRange(TakeSlots(otherSlots, teamCount - mixedRound.Count));
            result.AddRange(Shuffle(mixedRound));
        }

        while (otherSlots.Count > 0)
        {
            result.AddRange(Shuffle(TakeSlots(otherSlots, Math.Min(teamCount, otherSlots.Count))));
        }

        return result;
    }

    private static List<T> TakeSlots<T>(List<T> source, int count)
    {
        var taken = source.Take(count).ToList();
        source.RemoveRange(0, taken.Count);
        return taken;
    }

    private static IEnumerable<T> Shuffle<T>(IEnumerable<T> items)
    {
        return items.OrderBy(_ => Random.Shared.Next());
    }

    private static double GetScoreSpread(IEnumerable<SessionPlayer> players)
    {
        var scores = players.Select(player => player.Score).ToList();
        return scores.Max() - scores.Min();
    }

    private async Task<DraftSlot?> PickBalancedSlotForTeamAsync(
        MatchSession session,
        string teamId,
        IReadOnlyList<DraftSlot> candidates)
    {
        if (candidates.Count == 0)
        {
            return null;
        }

        var sessionSlots = await db.DraftSlots
            .AsNoTracking()
            .Where(slot => slot.SessionId == session.Id)
            .ToListAsync();
        var assignedSlots = sessionSlots
            .Where(slot => slot.AssignedTeamId is not null)
            .ToList();
        var currentTeamSlots = assignedSlots
            .Where(slot => slot.AssignedTeamId == teamId)
            .ToList();

        var targetTeamScore = sessionSlots.Count == 0
            ? 0
            : sessionSlots.Sum(slot => slot.AverageScore) / session.TeamCount;
        var targetFemaleSlots = sessionSlots.Count(slot => slot.Gender == PlayerGender.Female) / (double)session.TeamCount;
        var currentTeamScore = currentTeamSlots.Sum(slot => slot.AverageScore);
        var currentFemaleSlots = currentTeamSlots.Count(slot => slot.Gender == PlayerGender.Female);

        var scoredCandidates = candidates
            .Select(slot =>
            {
                var scoreDistance = Math.Abs(currentTeamScore + slot.AverageScore - targetTeamScore);
                var femaleDistance = Math.Abs(
                    currentFemaleSlots + (slot.Gender == PlayerGender.Female ? 1 : 0) - targetFemaleSlots);
                var randomNoise = Random.Shared.NextDouble() * 0.12;

                return new
                {
                    Slot = slot,
                    BalanceScore = scoreDistance + femaleDistance * 0.9 + randomNoise
                };
            })
            .OrderBy(candidate => candidate.BalanceScore)
            .ToList();

        var topCount = Math.Min(
            scoredCandidates.Count,
            Math.Max(1, Math.Min(5, (int)Math.Ceiling(scoredCandidates.Count / 3.0))));

        return Shuffle(scoredCandidates.Take(topCount))
            .Select(candidate => candidate.Slot)
            .First();
    }

    internal static bool IsValidCaptain(SessionPlayer player)
    {
        return player.IsPresent && (player.IsCaptainEligible || player.IsInsideSharedSlot);
    }

    private static bool IsValidRosterSize(int slotCount, int teamCount)
    {
        return teamCount > 0 && slotCount >= teamCount * 2 && slotCount % teamCount == 0;
    }

    private static string NormalizeZaloId(string? value)
    {
        var normalized = value?.Trim() ?? string.Empty;
        return normalized.EndsWith("_0", StringComparison.Ordinal) ? normalized[..^2] : normalized;
    }

    private static int GetNextValidRosterSize(int playerCount, int teamCount)
    {
        var minimum = teamCount * 2;
        var candidate = Math.Max(minimum, playerCount);
        var remainder = candidate % teamCount;
        return remainder == 0 ? candidate : candidate + teamCount - remainder;
    }

    private static double CalculateScore(PlayerRole role, PlayerLevel level)
    {
        var baseScore = level switch
        {
            PlayerLevel.Good => 3,
            PlayerLevel.Average => 2,
            PlayerLevel.New => 1,
            _ => 2
        };

        return role == PlayerRole.FullStack ? baseScore + 0.5 : baseScore;
    }

    private static SessionResponse ToSessionResponse(MatchSession session)
    {
        return new SessionResponse(
            session.Id,
            session.Name,
            session.Status,
            session.TeamCount,
            session.TeamSize,
            session.TotalSets,
            session.AdminUserId,
            session.ZaloConnectionId,
            session.ZaloGroupId,
            session.ZaloGroupName,
            session.ZaloGroupAvatarUrl,
            session.StartTime,
            session.Location,
            session.ParkingInstructions,
            session.LocationImageUrl,
            session.PaymentInstructions,
            session.PaymentQrImageUrl,
            session.BotEnabled,
            session.BotCustomInstructions,
            session.ReminderEnabled,
            session.ReminderLeadHours,
            session.ReminderIntervalHours,
            session.LastReminderAt,
            session.NextReminderAt,
            session.ReminderRepeats,
            session.Teams.OrderBy(team => team.Name).Select(team => new TeamSummary(team.Id, team.Name)).ToList());
    }

    private static AdminSessionSummaryResponse ToAdminSessionSummaryResponse(
        MatchSession session,
        int playerCount)
    {
        return new AdminSessionSummaryResponse(
            session.Id,
            session.Name,
            session.Status,
            session.TeamCount,
            session.TeamSize,
            session.TotalSets,
            playerCount,
            GetNextValidRosterSize(playerCount, session.TeamCount),
            session.CreatedAt,
            session.UpdatedAt);
    }

    private static PublicSessionSummaryResponse ToPublicSessionSummaryResponse(
        MatchSession session,
        int playerCount)
    {
        return new PublicSessionSummaryResponse(
            session.Id,
            session.Name,
            session.Status,
            session.TeamCount,
            session.TeamSize,
            session.TotalSets,
            playerCount,
            GetNextValidRosterSize(playerCount, session.TeamCount),
            session.CreatedAt,
            session.UpdatedAt);
    }

    private static SessionPlayerResponse ToPlayerResponse(SessionPlayer player)
    {
        return new SessionPlayerResponse(
            player.Id,
            player.DisplayName,
            player.UserId,
            player.PlayerProfileId,
            player.PlayerProfile?.ZaloUserId,
            player.AvatarUrl,
            player.Role,
            player.Level,
            player.Gender,
            player.Score,
            player.IsPresent,
            player.IsCaptainEligible,
            player.IsInsideSharedSlot);
    }

    private static SharedSlotResponse ToSharedSlotResponse(DraftSlot slot)
    {
        var orderedPlayers = slot.Players
            .OrderBy(player => player.RotationOrder)
            .Select(player => player.SessionPlayer)
            .ToList();

        return new SharedSlotResponse(
            slot.Id,
            slot.DisplayName,
            slot.Role,
            slot.Gender,
            slot.AverageScore,
            orderedPlayers.Select(player => player.Id).ToList(),
            orderedPlayers.Select(player => player.DisplayName).ToList());
    }

    private static TeamPreferenceGroupResponse ToTeamPreferenceGroupResponse(TeamPreferenceGroup group)
    {
        var orderedPlayers = group.Players
            .OrderBy(player => player.RotationOrder)
            .Select(player => player.SessionPlayer)
            .ToList();

        return new TeamPreferenceGroupResponse(
            group.Id,
            orderedPlayers.Select(player => player.Id).ToList(),
            orderedPlayers.Select(player => player.DisplayName).ToList(),
            orderedPlayers.Count == 0 ? 0 : orderedPlayers.Average(player => player.Score));
    }

    private static RevealedSlotResponse ToRevealedSlot(DraftSlot slot)
    {
        return new RevealedSlotResponse(
            slot.Id,
            slot.DisplayName,
            slot.Type,
            slot.Role,
            slot.Gender,
            slot.AverageScore);
    }

    private static string GetCaptainNameForTeam(
        IReadOnlyList<TeamPreviewResponse> teams,
        string? teamId)
    {
        return teams.FirstOrDefault(team => team.TeamId == teamId)?.CaptainName ?? "Đại diện";
    }

    private sealed record TeamPreferenceAssignmentResult(
        bool IsSuccess,
        string? ErrorMessage,
        IReadOnlyList<DraftSlot> AssignedSlots)
    {
        public static TeamPreferenceAssignmentResult Success(IReadOnlyList<DraftSlot> assignedSlots)
        {
            return new TeamPreferenceAssignmentResult(true, null, assignedSlots);
        }

        public static TeamPreferenceAssignmentResult Failure(string message)
        {
            return new TeamPreferenceAssignmentResult(false, message, []);
        }
    }

    private sealed record DraftPlayerSlotMatch(
        DraftSlot Slot,
        string PlayerId,
        string PlayerName,
        string NormalizedPlayerName);

    private sealed record DraftPlayerSlotResolution(
        DraftPlayerSlotMatch? Match,
        string? Error);

    private sealed record SessionPlayerResolution(
        SessionPlayer? Player,
        string? Error,
        bool CanCreateNew);

    private sealed record TeamRebalanceUnit(
        string Key,
        IReadOnlyList<DraftSlot> Slots,
        int SlotCount,
        double TotalScore);

    private static ServiceResult<T> BadRequest<T>(string message)
    {
        return ServiceResult<T>.Failure(StatusCodes.Status400BadRequest, message);
    }

    private static ServiceResult<T> NotFound<T>(string message)
    {
        return ServiceResult<T>.Failure(StatusCodes.Status404NotFound, message);
    }

    private static ServiceResult<T> Conflict<T>(string message)
    {
        return ServiceResult<T>.Failure(StatusCodes.Status409Conflict, message);
    }
}

public sealed record SwapDraftPlayersResult(
    string FirstPlayerName,
    string FirstPreviousTeamName,
    string SecondPlayerName,
    string SecondPreviousTeamName,
    DraftStateResponse State);

public sealed record TeamRebalanceExpectation(
    string SlotId,
    string TeamId,
    string SlotDisplayName,
    double AverageScore,
    bool IsCaptainSlot);

public sealed record TeamRebalanceMove(
    string SlotId,
    string SlotDisplayName,
    string FromTeamId,
    string FromTeamName,
    string ToTeamId,
    string ToTeamName,
    double AverageScore);

public sealed record TeamRebalancePlan(
    string SessionId,
    int FirstTeamOrdinal,
    string FirstTeamId,
    string FirstTeamName,
    double FirstBeforeScore,
    double FirstAfterScore,
    int SecondTeamOrdinal,
    string SecondTeamId,
    string SecondTeamName,
    double SecondBeforeScore,
    double SecondAfterScore,
    IReadOnlyList<TeamRebalanceMove> Moves,
    IReadOnlyList<TeamRebalanceExpectation> ExpectedAssignments);

public sealed record TeamRebalanceResult(
    TeamRebalancePlan Plan,
    DraftStateResponse State);

public sealed record IncompletePlayerProfile(
    string SessionPlayerId,
    string DisplayName,
    PlayerGender Gender,
    PlayerRole Role,
    PlayerLevel Level,
    bool MissingGender,
    bool MissingRole,
    bool MissingLevel);

public sealed record GuestPlayerAddResult(
    SessionPlayerResponse Player,
    int PresentPlayerCount,
    int TeamCount);

public sealed record ShareSlotParticipantInput(
    string DisplayName,
    string? ZaloUserId = null,
    string? AvatarUrl = null);

public sealed record ShareSlotPreview(
    string SessionId,
    string AnchorPlayerName,
    IReadOnlyList<ShareSlotParticipantInput> PartnerInputs,
    IReadOnlyList<string> PartnerPlayerNames,
    string ProposedSlotDisplayName,
    bool IsPostDraft,
    string? TeamName,
    bool AnchorIsPrimary,
    double ProposedSlotAverageScore,
    double? CurrentTeamScore,
    double? ProjectedTeamScore,
    int PresentPlayerCount,
    int EffectiveSlotCount,
    bool MovesExistingDraftSlot,
    bool AlreadyApplied,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<string> NeedsProfileUpdateNames);

public sealed record TeamPreferencePreview(
    string SessionId,
    IReadOnlyList<string> SessionPlayerIds,
    IReadOnlyList<string> PlayerNames,
    IReadOnlyList<string> ExistingGroupIds,
    int EffectiveSlotCount,
    int TeamSize,
    double GroupScore,
    double GroupAverageScore,
    double TargetTeamScore,
    double? BestProjectedTeamScore,
    double? ProjectedDeviation,
    bool AlreadyGrouped,
    bool IsFeasible,
    bool RequiresConfirmation,
    IReadOnlyList<string> Warnings,
    string? BlockingReason,
    string StateToken,
    ZaloTeamRelationshipKind Relation = ZaloTeamRelationshipKind.Together,
    ZaloTeamRelationshipOperation Operation = ZaloTeamRelationshipOperation.Set,
    IReadOnlyList<string>? ExistingSeparationConstraintIds = null,
    bool AlreadyApplied = false);

public sealed record TeamRelationshipApplyResult(
    ZaloTeamRelationshipKind Relation,
    ZaloTeamRelationshipOperation Operation,
    IReadOnlyList<string> PlayerNames,
    bool Changed);

public sealed record PreDraftSharedSlotResult(
    string AnchorPlayerName,
    IReadOnlyList<string> PartnerPlayerNames,
    IReadOnlyList<string> NewlyAddedPlayerNames,
    string SlotDisplayName,
    int PresentPlayerCount,
    int EffectiveSlotCount,
    IReadOnlyList<string> NeedsProfileUpdateNames);

public sealed record PostDraftSharedSlotResult(
    string AnchorPlayerName,
    string PartnerPlayerName,
    string TeamName,
    bool PartnerWasAdded,
    bool NeedsProfileUpdate);

public sealed record PostDraftSlotTransferResult(
    string FromPlayerName,
    string ToPlayerName,
    string TeamName,
    bool ToPlayerWasAdded,
    bool NeedsProfileUpdate,
    bool CaptainTransferred);

public sealed record PostDraftSlotTransferPreview(
    string FromPlayerName,
    string ToPlayerName,
    string TeamName,
    bool CaptainTransferred);

public sealed record PostDraftShareRepairResult(
    string PartnerPlayerName,
    string FromAnchorPlayerName,
    string FromTeamName,
    string ToAnchorPlayerName,
    string ToTeamName,
    string NewSlotDisplayName);
