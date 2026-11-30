import { useEffect, useMemo, useState } from "react";
import { Bot, CheckCircle2, Copy, RefreshCw, TriangleAlert } from "lucide-react";
import {
  ApiRequestError,
  apiFetch,
  type AdminSessionSummaryResponse,
  type PagedResponse,
  type SessionPlayerResponse,
  type SessionResponse,
} from "../api/dbClient";

type LifecycleStage =
  | "NeedsSetup"
  | "AwaitingLeaderDecision"
  | "Recruiting"
  | "ResolvingOverbook"
  | "ResolvingPassSlots"
  | "AwaitingProfiles"
  | "ReadyForDraft"
  | "Drafting"
  | "Drafted"
  | "Stopped"
  | "Cancelled"
  | "NeedsAttention";

type BackendLifecycle = {
  sessionId: string;
  sessionName: string;
  stage: LifecycleStage;
  stageLabel: string;
  headline: string;
  nextStep: string;
  owner: "System" | "ZaloBot" | "Leader" | "AdminWebsite" | "None";
  needsWebsite: boolean;
  webTarget: string | null;
  suggestedZaloCommand: string | null;
  startTime: string | null;
  presentPlayerCount: number;
  effectiveSlotCount: number;
  capacity: number;
  missingProfileCount: number;
  missingProfileNames: string[];
  activeSlotRiskCount: number;
  leaderDecision: string | null;
  reasonCode: string;
  evaluatedAt: string;
};

type OverbookStatusLite = {
  enabled: boolean;
  capacity: number;
  effectiveSlotCount: number;
  excessSlotCount: number;
  needsConfirmation: boolean;
  lastError: string | null;
  lifecycle?: BackendLifecycle | null;
};

type WebTarget = "draft-workspace" | "auto-session-control" | "bot-overbook-control" | null;

type LifecycleCard = {
  id: string;
  name: string;
  stage: LifecycleStage;
  stageLabel: string;
  statusText: string;
  nextStep: string;
  startTime: string | null;
  effectiveSlots: number;
  capacity: number;
  missingProfiles: string[];
  needsWebsite: boolean;
  webTarget: WebTarget;
  command: string | null;
  authoritative: boolean;
  reasonCode: string;
};

const stageRank: Record<LifecycleStage, number> = {
  NeedsSetup: 0,
  NeedsAttention: 1,
  ResolvingOverbook: 2,
  ResolvingPassSlots: 3,
  AwaitingProfiles: 4,
  AwaitingLeaderDecision: 5,
  Recruiting: 6,
  ReadyForDraft: 7,
  Drafting: 8,
  Drafted: 9,
  Stopped: 10,
  Cancelled: 11,
};

function formatStart(value: string | null) {
  if (!value) return "Chưa có giờ đấu";
  return new Intl.DateTimeFormat("vi-VN", {
    weekday: "short",
    day: "2-digit",
    month: "2-digit",
    hour: "2-digit",
    minute: "2-digit",
  }).format(new Date(value));
}

function normalizeWebTarget(value: string | null): WebTarget {
  return value === "draft-workspace" || value === "auto-session-control" || value === "bot-overbook-control"
    ? value
    : null;
}

function fromBackend(lifecycle: BackendLifecycle): LifecycleCard {
  return {
    id: lifecycle.sessionId,
    name: lifecycle.sessionName,
    stage: lifecycle.stage,
    stageLabel: lifecycle.stageLabel,
    statusText: lifecycle.headline,
    nextStep: lifecycle.nextStep,
    startTime: lifecycle.startTime,
    effectiveSlots: lifecycle.effectiveSlotCount,
    capacity: lifecycle.capacity,
    missingProfiles: lifecycle.missingProfileNames,
    needsWebsite: lifecycle.needsWebsite,
    webTarget: normalizeWebTarget(lifecycle.webTarget),
    command: lifecycle.suggestedZaloCommand,
    authoritative: true,
    reasonCode: lifecycle.reasonCode,
  };
}

function classifyFallback(
  summary: AdminSessionSummaryResponse,
  session: SessionResponse,
  players: SessionPlayerResponse[],
  overbook: OverbookStatusLite | null,
): LifecycleCard {
  if (overbook?.lifecycle) return fromBackend(overbook.lifecycle);

  const presentPlayers = players.filter((player) => player.isPresent);
  const capacity = overbook?.capacity ?? Math.max(1, session.teamCount * session.teamSize);
  const effectiveSlots = overbook?.effectiveSlotCount ?? summary.playerCount;
  const missingProfiles = presentPlayers
    .filter((player) => player.gender === "Unknown")
    .map((player) => player.displayName)
    .filter(Boolean);

  const base = {
    id: session.id,
    name: session.name,
    startTime: session.startTime,
    effectiveSlots,
    capacity,
    missingProfiles,
    authoritative: false,
  };

  if (session.status === "Cancelled") {
    return {
      ...base,
      stage: "Cancelled",
      stageLabel: "Đã hủy",
      statusText: "Kèo đã hủy, autopilot không còn việc phải làm.",
      nextStep: "Không cần thao tác.",
      needsWebsite: false,
      webTarget: null,
      command: null,
      reasonCode: "fallback_session_cancelled",
    };
  }

  if (session.status === "Finished") {
    return {
      ...base,
      stage: "Drafted",
      stageLabel: "Đã có team",
      statusText: "Draft đã hoàn tất. Bot có thể tiếp tục xử lý các thay đổi hậu draft trên Zalo.",
      nextStep: "Chỉ cần can thiệp nếu bot báo conflict hoặc cần rollback.",
      needsWebsite: false,
      webTarget: null,
      command: null,
      reasonCode: "fallback_draft_completed",
    };
  }

  if (session.status === "Drafting") {
    return {
      ...base,
      stage: "Drafting",
      stageLabel: "Đang draft",
      statusText: "Draft đang chạy; không nên sửa roster/cấu hình giữa chừng.",
      nextStep: "Tiếp tục draft trên điện thoại hoặc Zalo theo flow hiện tại.",
      needsWebsite: false,
      webTarget: null,
      command: null,
      reasonCode: "fallback_draft_in_progress",
    };
  }

  if (!session.zaloConnectionId || !session.zaloGroupId) {
    return {
      ...base,
      stage: "NeedsSetup",
      stageLabel: "Cần cấu hình một lần",
      statusText: "Trận chưa gắn Zalo connection/group nên bot chưa thể tự theo dõi poll và hội thoại.",
      nextStep: "Mở khu vực Auto Session/Zalo để liên kết group. Sau đó các trận sau có thể tự tạo từ poll.",
      needsWebsite: true,
      webTarget: "auto-session-control",
      command: null,
      reasonCode: "fallback_zalo_group_not_linked",
    };
  }

  if (!session.startTime) {
    return {
      ...base,
      stage: "NeedsSetup",
      stageLabel: "Thiếu giờ đấu",
      statusText: "Bot không thể tính cửa sổ reminder, guest và draft escalation khi chưa biết giờ bắt đầu.",
      nextStep: "Bổ sung giờ đấu một lần trên web hoặc để Auto Session đọc giờ từ poll.",
      needsWebsite: true,
      webTarget: "draft-workspace",
      command: null,
      reasonCode: "fallback_start_time_missing",
    };
  }

  if (!session.botEnabled) {
    return {
      ...base,
      stage: "NeedsSetup",
      stageLabel: "Bot đang tắt",
      statusText: "Session đã gắn Zalo nhưng bot đang tắt nên lifecycle không thể chạy tự động.",
      nextStep: "Bật bot cho session này nếu muốn dùng zero-web flow.",
      needsWebsite: true,
      webTarget: "bot-overbook-control",
      command: null,
      reasonCode: "fallback_bot_disabled",
    };
  }

  if (overbook?.needsConfirmation) {
    return {
      ...base,
      stage: "ResolvingOverbook",
      stageLabel: "Cần xác nhận dư slot",
      statusText: `Roster đang ${effectiveSlots}/${capacity}; hệ thống không đủ bằng chứng để tự chọn người vượt slot.`,
      nextStep: "Đây là exception thật: admin xác nhận target dư slot trên web rồi bot mới tiếp tục.",
      needsWebsite: true,
      webTarget: "bot-overbook-control",
      command: null,
      reasonCode: "fallback_overbook_confirmation_required",
    };
  }

  if (effectiveSlots > capacity) {
    const automatic = overbook?.enabled === true;
    return {
      ...base,
      stage: "ResolvingOverbook",
      stageLabel: automatic ? "Bot đang xử lý dư slot" : "Dư slot",
      statusText: `Hiện ${effectiveSlots}/${capacity}, dư ${effectiveSlots - capacity} slot.`,
      nextStep: automatic
        ? "Overbook reminder đang có thể tự xử lý theo state hiện tại; chưa cần mở web trừ khi bot báo cần confirmation."
        : "Overbook automation đang tắt; bật automation hoặc xử lý roster trên web.",
      needsWebsite: !automatic,
      webTarget: automatic ? null : "bot-overbook-control",
      command: null,
      reasonCode: automatic ? "fallback_overbook_automatic" : "fallback_overbook_manual",
    };
  }

  if (effectiveSlots < capacity) {
    const missing = capacity - effectiveSlots;
    return {
      ...base,
      stage: "AwaitingLeaderDecision",
      stageLabel: `Roster dưới mốc · còn ${missing}`,
      statusText: `Theo capacity chuẩn hiện có ${effectiveSlots}/${capacity} effective slot. Client fallback không tự suy ra phải tuyển thêm hay dừng kèo.`,
      nextStep: "Dùng quyết định trên Zalo (`kiếm thêm` hoặc chốt roster hiện tại). Khi backend lifecycle đọc được, card này sẽ tự chuyển sang state authoritative.",
      needsWebsite: false,
      webTarget: null,
      command: null,
      reasonCode: "fallback_partial_roster",
    };
  }

  if (missingProfiles.length > 0) {
    return {
      ...base,
      stage: "AwaitingProfiles",
      stageLabel: `Thiếu hồ sơ · ${missingProfiles.length}`,
      statusText: `Đủ ${effectiveSlots}/${capacity} slot nhưng client còn thấy giới tính Unknown: ${missingProfiles.slice(0, 5).join(", ")}${missingProfiles.length > 5 ? "…" : ""}.`,
      nextStep: "Hỏi/cập nhật trên Zalo. Backend readiness vẫn là cổng cuối vì có thể còn role/level/profile blocker mà client không nhìn đủ.",
      needsWebsite: false,
      webTarget: null,
      command: `ai chưa cập nhật hồ sơ ${session.name}`,
      reasonCode: "fallback_profiles_incomplete",
    };
  }

  return {
    ...base,
    stage: "ReadyForDraft",
    stageLabel: "Có thể yêu cầu draft",
    statusText: `Roster đang ${effectiveSlots}/${capacity}; client fallback không thấy giới tính Unknown.`,
    nextStep: "Có thể nói `draft đi`; backend DraftAutopilot vẫn re-sync và kiểm tra authoritative readiness trước mutation.",
    needsWebsite: false,
    webTarget: null,
    command: "draft đi",
    reasonCode: "fallback_draft_candidate",
  };
}

function scrollToTarget(target: WebTarget) {
  if (!target) return;
  document.getElementById(target)?.scrollIntoView({ behavior: "smooth", block: "start" });
}

export function MatchAutopilotCenter() {
  const [token, setToken] = useState(() => localStorage.getItem("volleyDraftToken"));
  const [cards, setCards] = useState<LifecycleCard[]>([]);
  const [loading, setLoading] = useState(false);
  const [message, setMessage] = useState<string | null>(null);
  const [copied, setCopied] = useState<string | null>(null);

  useEffect(() => {
    const timer = window.setInterval(() => {
      setToken((current) => {
        const next = localStorage.getItem("volleyDraftToken");
        return current === next ? current : next;
      });
    }, 800);
    return () => window.clearInterval(timer);
  }, []);

  useEffect(() => {
    if (!token) {
      setCards([]);
      return;
    }

    void load(token);
    const timer = window.setInterval(() => void load(token, true), 30_000);
    return () => window.clearInterval(timer);
  }, [token]);

  const stats = useMemo(() => {
    const needsWebsite = cards.filter((card) => card.needsWebsite).length;
    const done = cards.filter((card) => card.stage === "Drafted" || card.stage === "Cancelled" || card.stage === "Stopped").length;
    return {
      needsWebsite,
      noWebsite: Math.max(0, cards.length - needsWebsite - done),
      done,
      authoritative: cards.filter((card) => card.authoritative).length,
    };
  }, [cards]);

  if (!token) return null;

  async function load(authToken = token, silent = false) {
    if (!authToken) return;
    if (!silent) setLoading(true);
    try {
      const page = await apiFetch<PagedResponse<AdminSessionSummaryResponse>>(
        "/sessions?page=1&pageSize=10",
        { token: authToken },
      );
      const active = page.items.filter((item) => item.status !== "Cancelled" || item.playerCount > 0);
      const nextCards = await Promise.all(
        active.map(async (summary) => {
          const [session, players] = await Promise.all([
            apiFetch<SessionResponse>(`/sessions/${summary.id}`, { token: authToken }),
            apiFetch<SessionPlayerResponse[]>(`/sessions/${summary.id}/players`, { token: authToken }),
          ]);

          let overbook: OverbookStatusLite | null = null;
          if (session.zaloConnectionId && session.zaloGroupId) {
            try {
              overbook = await apiFetch<OverbookStatusLite>(`/sessions/${summary.id}/zalo-overbook`, {
                token: authToken,
              });
            } catch {
              // A missing/temporarily unreadable poll must not make the whole control center unusable.
              // Session + roster data remains a deliberately conservative fallback.
            }
          }
          return classifyFallback(summary, session, players, overbook);
        }),
      );

      nextCards.sort((left, right) => {
        if (left.needsWebsite !== right.needsWebsite) return left.needsWebsite ? -1 : 1;
        const leftTime = left.startTime ? new Date(left.startTime).getTime() : Number.MAX_SAFE_INTEGER;
        const rightTime = right.startTime ? new Date(right.startTime).getTime() : Number.MAX_SAFE_INTEGER;
        if (leftTime !== rightTime) return leftTime - rightTime;
        return stageRank[left.stage] - stageRank[right.stage];
      });
      setCards(nextCards);
      setMessage(null);
    } catch (error) {
      if (!silent) {
        setMessage(error instanceof ApiRequestError ? error.message : "Không tải được Match Autopilot Center.");
      }
    } finally {
      if (!silent) setLoading(false);
    }
  }

  async function copyCommand(card: LifecycleCard) {
    if (!card.command) return;
    await navigator.clipboard.writeText(card.command);
    setCopied(card.id);
    window.setTimeout(() => setCopied((current) => current === card.id ? null : current), 1600);
  }

  return (
    <section id="autopilot-center" className="autopilot-panel">
      <div className="autopilot-header">
        <div className="autopilot-intro">
          <div className="autopilot-title">
            <Bot size={23} />
            <h2>Match Autopilot Center</h2>
          </div>
          <p>
            Client làm việc trên Zalo trước. Website chỉ sáng cảnh báo khi có exception mà bot không nên tự quyết.
            Trạng thái tự làm mới mỗi 30 giây; session đã link Zalo ưu tiên lifecycle authoritative từ backend.
          </p>
        </div>
        <button
          className="button-secondary autopilot-refresh"
          type="button"
          disabled={loading}
          onClick={() => void load()}
        >
          <RefreshCw size={16} /> {loading ? "Đang kiểm tra…" : "Kiểm tra ngay"}
        </button>
      </div>

      <div className="autopilot-stats">
        <Stat label="Bot/Zalo xử lý tiếp" value={stats.noWebsite} helper="Không cần mở thêm màn web" />
        <Stat label="Cần admin trên web" value={stats.needsWebsite} helper="Exception thật sự cần người quyết" attention={stats.needsWebsite > 0} />
        <Stat label="Đã xong / đã dừng" value={stats.done} helper="Không còn việc chuẩn bị tự động" />
        <Stat label="Backend authoritative" value={stats.authoritative} helper="Card lấy lifecycle từ backend" />
      </div>

      {cards.length === 0 && !loading ? (
        <div className="autopilot-empty">
          Chưa có session để theo dõi.
        </div>
      ) : null}

      <div className="autopilot-list">
        {cards.map((card) => (
          <article
            key={card.id}
            className={`autopilot-card${card.needsWebsite ? " attention" : ""}`}
          >
            <div className="autopilot-card-head">
              <div>
                <div className="autopilot-card-title">
                  {card.needsWebsite ? <TriangleAlert size={18} /> : <CheckCircle2 size={18} />}
                  <strong>{card.name}</strong>
                  <span className="autopilot-stage">
                    {card.stageLabel}
                  </span>
                  <span className={`autopilot-source${card.authoritative ? " authoritative" : ""}`}>
                    {card.authoritative ? "BACKEND" : "FALLBACK"}
                  </span>
                </div>
                <div className="autopilot-meta">
                  {formatStart(card.startTime)} · {card.effectiveSlots}/{card.capacity} effective slot
                </div>
              </div>
              <strong className={`autopilot-decision${card.needsWebsite ? " attention" : ""}`}>
                {card.needsWebsite ? "Cần website" : "Zalo xử lý tiếp"}
              </strong>
            </div>

            <p className="autopilot-status">{card.statusText}</p>
            <p className="autopilot-next">
              <strong>Bước tiếp:</strong> {card.nextStep}
            </p>

            <div className="autopilot-actions">
              {card.command ? (
                <button
                  className="button-ghost"
                  type="button"
                  onClick={() => void copyCommand(card)}
                >
                  <Copy size={15} /> {copied === card.id ? "Đã copy" : `Copy: ${card.command}`}
                </button>
              ) : null}
              {card.needsWebsite && card.webTarget ? (
                <button
                  className="button-primary"
                  type="button"
                  onClick={() => scrollToTarget(card.webTarget)}
                >
                  Mở chỗ xử lý
                </button>
              ) : null}
            </div>

            <div className="autopilot-reason">
              reason: {card.reasonCode}
            </div>
          </article>
        ))}
      </div>

      {message ? (
        <div className="notice notice-danger autopilot-message">
          {message}
        </div>
      ) : null}
    </section>
  );
}

function Stat({ label, value, helper, attention = false }: { label: string; value: number; helper: string; attention?: boolean }) {
  return (
    <div className={`autopilot-stat${attention ? " attention" : ""}`}>
      <div className="autopilot-stat-value">{value}</div>
      <div className="autopilot-stat-label">{label}</div>
      <div className="autopilot-stat-helper">{helper}</div>
    </div>
  );
}
