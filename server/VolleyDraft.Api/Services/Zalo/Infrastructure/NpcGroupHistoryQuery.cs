using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using VolleyDraft.Api.Data;
using VolleyDraft.Api.Models;

namespace VolleyDraft.Api.Services;

// Read-only evidence retrieval over the existing Draft archive. No AI calls,
// no ambient capture, no provider history requests or message writes.
public sealed class NpcGroupHistoryQuery(VolleyDraftDbContext db, NpcDotJob job, string secret,bool allowPreJoin=false)
{
    private const int ScanBudget = 2000;
    private const int MaxDays = 30;
    private static readonly Regex Links = new(@"https?://\S+", RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100));
    private static readonly Regex Offset = new(@"(?:Z|[+-]\d{2}:\d{2})$", RegexOptions.CultureInvariant);
    private readonly byte[] signingKey=HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret),
        Encoding.UTF8.GetBytes(NpcDotRouting.Hash("npc-history-v1",job.Id,job.RouteFingerprint,job.AccountId,job.ThreadId,job.SenderId)));
    private sealed record Token(string Kind, string Filter, string Row, DateTimeOffset At);
    private sealed record HistoryRow(string Id,DateTimeOffset SentAt,string SenderName,string Content,
        string MessageType,bool IsFromBot,string ObservationSource);
    private sealed record Window(DateTimeOffset Start, DateTimeOffset End, int Limit, string? Sender, string? Text,
        bool IncludeBot, string Kind, string? Cursor);
    private DateTimeOffset Snapshot => DateTimeOffset.FromUnixTimeSeconds(job.CreatedAt).AddSeconds(1);
    private static NpcGroupActionResult Invalid(string reason="invalid_history_args") => new("invalid", Reason:reason);
    private static NpcGroupActionResult Ok(object data) => new("ok", Data:JsonSerializer.SerializeToElement(data));
    private static string Clip(string value,int size)=>value.Length<=size?value:value[..size];
    private static string Redact(string value)=>NpcDraftIngress.RedactVerificationCode(
        value.Contains("http",StringComparison.OrdinalIgnoreCase)?Links.Replace(value,"[link]"):value);
    private static string SafeName(string? value)=>
        string.IsNullOrWhiteSpace(value)||value.All(char.IsAsciiDigit)||Regex.IsMatch(value,@"^Zalo \d+$",RegexOptions.IgnoreCase)
            ?"Member":Clip(Redact(value),100);
    private static string Fold(string value)
    {
        var sb=new StringBuilder(value.Length);
        var pendingSpace=false;
        foreach(var c in value.ToLowerInvariant().Normalize(NormalizationForm.FormD))
        {
            if(CharUnicodeInfo.GetUnicodeCategory(c)==UnicodeCategory.NonSpacingMark)continue;
            if(char.IsWhiteSpace(c)){pendingSpace=sb.Length>0;continue;}
            if(pendingSpace){sb.Append(' ');pendingSpace=false;}
            sb.Append(c=='đ'?'d':c);
        }
        return sb.ToString();
    }
    private byte[] Signature(string encoded)=>HMACSHA256.HashData(signingKey,Encoding.UTF8.GetBytes(encoded));
    private string Seal(Token token)
    {
        var encoded=Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(token));
        return encoded+"."+Convert.ToHexString(Signature(encoded));
    }
    private Token? Open(string encoded,string kind)
    {
        if(encoded.Length>1024)return null;
        try
        {
            var parts=encoded.Split('.');
            if(parts.Length!=2||!CryptographicOperations.FixedTimeEquals(Signature(parts[0]),Convert.FromHexString(parts[1])))return null;
            var token=JsonSerializer.Deserialize<Token>(Convert.FromBase64String(parts[0]));
            return token?.Kind==kind?token:null;
        }
        catch(Exception ex) when(ex is FormatException or JsonException or ArgumentException){return null;}
    }
    private static bool Date(string? value,out DateTimeOffset date)
    {
        date=default;
        return value is not null && value.Length<=35 && Offset.IsMatch(value) &&
            DateTimeOffset.TryParse(value,CultureInfo.InvariantCulture,DateTimeStyles.None,out date);
    }
    private Window? Parse(JsonElement args)
    {
        if(args.ValueKind!=JsonValueKind.Object)return null;
        var names=new HashSet<string>(StringComparer.Ordinal);
        string? start=null,end=null,sender=null,text=null,cursor=null;
        var hours=24;var limit=30;var includeBot=false;var kind="text";
        foreach(var p in args.EnumerateObject())
        {
            if(!names.Add(p.Name))return null;
            switch(p.Name)
            {
                case "hours": if(p.Value.ValueKind!=JsonValueKind.Number||!p.Value.TryGetInt32(out hours)||hours is <1 or >720)return null;break;
                case "limit": if(p.Value.ValueKind!=JsonValueKind.Number||!p.Value.TryGetInt32(out limit)||limit is <1 or >50)return null;break;
                case "include_bot": if(p.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))return null;includeBot=p.Value.GetBoolean();break;
                case "start": case "end": case "sender": case "query": case "cursor": case "kind":
                    if(p.Value.ValueKind!=JsonValueKind.String)return null;
                    var s=p.Value.GetString()!;
                    if(string.IsNullOrWhiteSpace(s)||s.Any(char.IsControl)||s.Length>(p.Name=="cursor"?1024:200))return null;
                    switch(p.Name){case "start":start=s;break;case "end":end=s;break;case "sender":sender=s.Trim();break;
                        case "query":text=Fold(s);break;case "cursor":cursor=s;break;case "kind":kind=s;break;}
                    break;
                default:return null;
            }
        }
        if(kind is not ("text" or "media" or "all")||sender?.Length>100||text?.Length>200||
            text==""||(kind=="media"&&text is not null))return null;
        var until=Snapshot;var since=until.AddHours(-hours);
        if(start is not null||end is not null)
        {
            if(names.Contains("hours")||!Date(start,out since)||!Date(end,out until))return null;
            since=since.ToUniversalTime();until=until.ToUniversalTime();
        }
        if(since>=until||until>Snapshot||since<Snapshot.AddDays(-MaxDays))return null;
        return new(since,until,limit,sender,text,includeBot,kind,cursor);
    }
    private static bool IsText(string type)=>type is "chat" or "chat.text" or "webchat";
    private static IQueryable<ZaloGroupMessage> Visible(IQueryable<ZaloGroupMessage> q) =>
        q.Where(x=>x.MessageType=="chat"||x.MessageType=="chat.text"||x.MessageType=="webchat"||
            x.MessageType=="chat.photo"||x.MessageType=="chat.video.msg"||x.MessageType=="chat.voice"||
            x.MessageType=="share.file"||x.MessageType=="chat.sticker"||x.MessageType=="chat.gif");
    private static HistoryRow Project(ZaloGroupMessage m)=>new(m.Id,m.SentAt,m.SenderName,m.Content,m.MessageType,m.IsFromBot,m.ObservationSource);
    private object Evidence(HistoryRow m,string? query=null)
    {
        var body=IsText(m.MessageType)?Redact(m.Content??""):null;
        var excerpt=body is null?null:Clip(body,1200);
        // Long source text should show the matching passage, not an unrelated prefix.
        if(body is {Length:>1200}&&query is not null&&!Fold(excerpt!).Contains(query,StringComparison.Ordinal))
            for(var start=800;start<body.Length;start+=800)
            {
                var candidate=Clip(body[start..],1200);
                if(Fold(candidate).Contains(query,StringComparison.Ordinal)){excerpt=candidate;break;}
            }
        return new {
            reference=Seal(new("message","",m.Id,m.SentAt)), sender=SafeName(m.SenderName),
            sent_at=m.SentAt, type=m.MessageType, is_bot=m.IsFromBot,
            text=excerpt, excerpt_truncated=body is {Length:>1200},
            match_in_excerpt=query is null?(bool?)null:excerpt is not null&&Fold(excerpt).Contains(query,StringComparison.Ordinal),
            source=m.ObservationSource };
    }
    private async Task<(IQueryable<ZaloGroupMessage>? Query,string? Error,DateTimeOffset? VisibleFrom)> ScopeAsync(CancellationToken ct)
    {
        // Ambiguous account connections must not silently merge separate stores.
        var ids=await db.ZaloConnections.AsNoTracking().Where(x=>x.AccountZaloId==job.AccountId &&
            x.Status==ZaloConnectionStatus.Connected).Select(x=>x.Id).Take(2).ToListAsync(ct);
        if(ids.Count!=1)return (null,"history_connection_ambiguous",null);
        var connection=ids[0];
        var from=Snapshot.AddDays(-MaxDays);
        if(!allowPreJoin)
        {
            var periods=await db.ZaloGroupMembershipPeriods.AsNoTracking()
                .Where(x=>x.ZaloConnectionId==connection&&x.GroupId==job.ThreadId&&x.ZaloUserId==job.SenderId&&
                    x.IsCurrentPeriod&&x.LeftAt==null&&x.JoinedAt!=null&&x.EvidenceKind!=ZaloMembershipEvidenceKind.ObservedOnly)
                .Select(x=>x.JoinedAt).Take(2).ToListAsync(ct);
            if(periods.Count!=1||periods[0] is not {} joined||joined>=Snapshot)
                return (null,"history_membership_window_unverified",null);
            if(joined>from)from=joined;
        }
        return (Visible(db.ZaloGroupMessages.AsNoTracking().Where(x=>x.ZaloConnectionId==connection &&
            x.GroupId==job.ThreadId&&x.MessageId!=job.MessageId&&x.SentAt>=from&&
            x.SentAt<Snapshot&&x.FirstObservedAt<Snapshot)),null,from);
    }
    private static IQueryable<ZaloGroupMessage> Before(IQueryable<ZaloGroupMessage> q,DateTimeOffset at,string id)=>
        q.Where(x=>x.SentAt<at||x.SentAt==at&&string.Compare(x.Id,id)<0);
    private static IOrderedQueryable<ZaloGroupMessage> Ordered(IQueryable<ZaloGroupMessage> q)=>
        q.OrderByDescending(x=>x.SentAt).ThenByDescending(x=>x.Id);
    public async Task<NpcGroupActionResult> ExecuteAsync(string action,JsonElement args,CancellationToken ct)
    {
        if(job.Scope!="group"||args.ValueKind!=JsonValueKind.Object)return Invalid();
        if(secret.Length<32)return new("unavailable",Reason:"history_key_unavailable");
        var (scope,error,visibleFrom)=await ScopeAsync(ct);
        if(scope is null)return new("unavailable",Reason:error);
        if(action=="group_history_coverage")
        {
            if(args.EnumerateObject().Any())return Invalid();
            var first=await scope.OrderBy(x=>x.SentAt).Select(x=>(DateTimeOffset?)x.SentAt).FirstOrDefaultAsync(ct);
            var last=await Ordered(scope).Select(x=>(DateTimeOffset?)x.SentAt).FirstOrDefaultAsync(ct);
            return Ok(new{source="draft_observed_archive",complete=false,earliest_observed=first,latest_observed=last,
                max_query_days=MaxDays,coverage="unknown_gaps",retention="existing_archive_only",recall_sync_verified=false,
                visible_from=visibleFrom,visibility=allowPreJoin?"approved_group_archive":"verified_current_membership"});
        }
        if(action=="group_history_thread")return await ThreadAsync(scope,args,ct);
        if(action!="group_history_search")return Invalid();
        var w=Parse(args);if(w is null)return Invalid();
        var filter=NpcDotRouting.Hash(w.Start.ToString("O"),w.End.ToString("O"),w.Sender??"",w.Text??"",w.Kind,w.IncludeBot.ToString());
        var cursor=w.Cursor is null?null:Open(w.Cursor,"cursor");
        if(w.Cursor is not null&&(cursor is null||cursor.Filter!=filter))return Invalid("invalid_history_cursor");
        var q=scope.Where(x=>x.SentAt>=w.Start&&x.SentAt<w.End);
        if(!w.IncludeBot)q=q.Where(x=>!x.IsFromBot);
        if(w.Kind=="text")q=q.Where(x=>x.MessageType=="chat"||x.MessageType=="chat.text"||x.MessageType=="webchat");
        if(w.Kind=="media")q=q.Where(x=>x.MessageType!="chat"&&x.MessageType!="chat.text"&&x.MessageType!="webchat");
        if(w.Sender is not null)
        {
            string target;
            if(w.Sender=="@self")target=job.SenderId;
            else
            {
                // Historical provider identities, not a guessed UID or fuzzy match.
                var directory=await scope.Where(x=>!x.IsFromBot).Select(x=>new{x.SenderId,x.SenderName})
                    .Distinct().Take(1001).ToListAsync(ct);
                if(directory.Count>1000)return new("unavailable",Reason:"history_sender_directory_incomplete");
                var folded=Fold(w.Sender.TrimStart('@'));
                if(folded.Length<1||folded.All(char.IsAsciiDigit)||Regex.IsMatch(folded,@"^zalo \d+$"))
                    return Invalid("history_sender_invalid");
                var ids=directory.Where(x=>Fold(x.SenderName??"")==folded).Select(x=>x.SenderId).Distinct().ToList();
                if(ids.Count!=1||string.IsNullOrWhiteSpace(ids[0]))return new("rejected",Reason:ids.Count>1?"history_sender_ambiguous":"history_sender_not_found");
                target=ids[0];
            }
            q=q.Where(x=>x.SenderId==target);
        }
        if(cursor is not null)q=Before(q,cursor.At,cursor.Row);
        var matches=new List<HistoryRow>();HistoryRow? lastScanned=null;var scanned=0;var more=false;
        while(scanned<ScanBudget)
        {
            // An unfiltered timeline needs only the requested rows plus lookahead.
            // Keyword pages use larger bounded batches to reduce round trips.
            var size=Math.Min(w.Text is null?w.Limit-matches.Count:512,ScanBudget-scanned);
            var batch=await Ordered(q).Take(size+1)
                .Select(x=>new HistoryRow(x.Id,x.SentAt,x.SenderName,x.Content,x.MessageType,x.IsFromBot,x.ObservationSource))
                .ToListAsync(ct);
            if(batch.Count==0)break;
            more=batch.Count>size;
            for(var i=0;i<Math.Min(size,batch.Count);i++)
            {
                var row=batch[i];lastScanned=row;scanned++;
                if(w.Text is null||IsText(row.MessageType)&&Fold(Redact(row.Content??"")).Contains(w.Text,StringComparison.Ordinal))
                    matches.Add(row);
                if(matches.Count==w.Limit){more=i+1<batch.Count;break;}
            }
            if(matches.Count==w.Limit||!more)break;
            q=Before(q,lastScanned!.SentAt,lastScanned.Id);
        }
        return Ok(new{source="draft_observed_archive",complete=false,coverage="unknown_gaps",recall_sync_verified=false,
            start=w.Start,end=w.End,order="newest_first",scanned,matched=matches.Count,has_more=more,
            visible_from=visibleFrom,visibility=allowPreJoin?"approved_group_archive":"verified_current_membership",
            next_cursor=more&&lastScanned is not null?Seal(new("cursor",filter,lastScanned.Id,lastScanned.SentAt)):null,
            messages=matches.Select(x=>Evidence(x,w.Text)).ToArray()});
    }
    private async Task<NpcGroupActionResult> ThreadAsync(IQueryable<ZaloGroupMessage> scope,JsonElement args,CancellationToken ct)
    {
        if(args.EnumerateObject().Count()!=1||!args.TryGetProperty("reference",out var value)||value.ValueKind!=JsonValueKind.String)
            return Invalid();
        var token=Open(value.GetString()!,"message");if(token is null)return Invalid("invalid_history_reference");
        var row=await scope.SingleOrDefaultAsync(x=>x.Id==token.Row&&x.SentAt==token.At,ct);
        if(row is null)return new("unavailable",Reason:"history_reference_unavailable");
        var chain=new List<ZaloGroupMessage>{row};var seen=new HashSet<string>{row.MessageId};
        var store=new ZaloMessageGraphStore(db);var missing=false;
        while(chain.Count<12)
        {
            var edge=await store.LoadRelationAsync(row.ZaloConnectionId,row.GroupId,row.MessageId,ct);
            if(edge?.ToMessageId is not {Length:>0} parent)break;
            if(!seen.Add(parent)){missing=true;break;}
            var next=await scope.SingleOrDefaultAsync(x=>x.ZaloConnectionId==row.ZaloConnectionId&&x.MessageId==parent,ct);
            if(next is null){missing=true;break;}
            chain.Add(next);row=next;
        }
        chain.Reverse();
        return Ok(new{source="draft_reply_graph",complete=false,kind="ancestor_chain",missing_parent=missing,
            truncated=chain.Count==12,messages=chain.Select(x=>Evidence(Project(x))).ToArray()});
    }
}
