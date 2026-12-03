namespace VolleyDraft.Api.Models;

public sealed class NpcDotJob
{
    public string Id { get; set; } = "";
    public string Scope { get; set; } = "";
    public string AccountId { get; set; } = "";
    public string ThreadId { get; set; } = "";
    public string SenderId { get; set; } = "";
    public string MessageId { get; set; } = "";
    public string RouteFingerprint { get; set; } = "";
    public string TextFingerprint { get; set; } = "";
    public string? TextCipher { get; set; }
    public string? ReplyCipher { get; set; }
    public string? RequestId { get; set; }
    public string Status { get; set; } = "queued";
    public long CreatedAt { get; set; }
    public long ExpiresAt { get; set; }
    public long NextAt { get; set; }
    public long LeaseUntil { get; set; }
    public string? LeaseToken { get; set; }
    public int Attempts { get; set; }
    public int ReplyPart { get; set; }
    public string? LastError { get; set; }
}
