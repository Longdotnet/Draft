import { useEffect, useState } from "react";
import { Bot, Gift, Radio, Volleyball } from "lucide-react";
import { AdminExceptionFocus } from "../components/AdminExceptionFocus";
import { DbDraftFlow } from "../components/DbDraftFlow";
import { MatchAutopilotCenter } from "../components/MatchAutopilotCenter";
import { MobilePublicDraftFlow } from "../components/MobilePublicDraftFlow";
import { ZaloAutoSessionAdminPanel } from "../components/ZaloAutoSessionAdminPanel";
import { ZaloAutoSessionAuditPanel } from "../components/ZaloAutoSessionAuditPanel";
import { ZaloAutoSessionOperationsPanel } from "../components/ZaloAutoSessionOperationsPanel";
import { ZaloCommunityTipSettingsPanel } from "../components/ZaloCommunityTipSettingsPanel";
import { ZaloGreetingTestPanel } from "../components/ZaloGreetingTestPanel";
import { ZaloOverbookAdminPanel } from "../components/ZaloOverbookAdminPanel";
import { AppearanceSelector } from "../components/Appearance";

type ExceptionFocus = "bot-overbook-control" | "auto-session-control" | "draft-workspace" | "match-settlement";

const exceptionFocusValues = new Set<ExceptionFocus>([
  "bot-overbook-control",
  "auto-session-control",
  "draft-workspace",
  "match-settlement",
]);

function getIsMobileViewport() {
  return typeof window !== "undefined" && window.matchMedia("(max-width: 640px)").matches;
}

function getExceptionTarget() {
  if (typeof window === "undefined") return null;
  const params = new URLSearchParams(window.location.search);
  const focus = params.get("focus") as ExceptionFocus | null;
  const sessionId = params.get("sessionId")?.trim() ?? "";
  if (!focus || !exceptionFocusValues.has(focus) || !sessionId) return null;
  return { focus, sessionId };
}

export function AppHome() {
  const [isMobileViewport, setIsMobileViewport] = useState(getIsMobileViewport);
  const [exceptionTarget] = useState(getExceptionTarget);

  useEffect(() => {
    const mediaQuery = window.matchMedia("(max-width: 640px)");
    const handleChange = () => setIsMobileViewport(mediaQuery.matches);

    handleChange();
    mediaQuery.addEventListener("change", handleChange);
    return () => mediaQuery.removeEventListener("change", handleChange);
  }, []);

  return (
    <main className={`app-shell${exceptionTarget ? " app-exception" : ""}`}>
      <a className="skip-link" href="#main-workspace">Bỏ qua điều hướng</a>
      {exceptionTarget?.focus !== "match-settlement" ? (
        <header className="app-header">
          <a className="brand-lockup" href="/" aria-label="ZYRO Draft">
            <div className="brand-mark">
              <Volleyball size={21} aria-hidden="true" />
            </div>
            <div>
              <p>ZYRO / Draft</p>
              <h1>Điều phối bóng chuyền</h1>
            </div>
          </a>

          {!exceptionTarget ? (
            <nav className="app-nav" aria-label="Khu vực điều phối">
              {isMobileViewport ? (
                <a href="#club-draft"><Gift size={15} aria-hidden="true" /> Chia đội</a>
              ) : (
                <>
                  <a href="#autopilot-center"><Radio size={15} aria-hidden="true" /> Tổng quan</a>
                  <a href="#draft-workspace"><Gift size={15} aria-hidden="true" /> Chia đội</a>
                  <a href="#auto-session-control"><Bot size={15} aria-hidden="true" /> Auto Session</a>
                </>
              )}
            </nav>
          ) : null}

          <div className="app-header-controls">
            <AppearanceSelector />
            <div className="header-meta">
              <span className="status-dot" aria-hidden="true" />
              <span>{exceptionTarget ? "Exception từ Zalo" : "Zalo + Web"}</span>
            </div>
          </div>
        </header>
      ) : null}

      <div id="main-workspace" className="app-workspace">
        {exceptionTarget ? (
          <AdminExceptionFocus focus={exceptionTarget.focus} sessionId={exceptionTarget.sessionId} />
        ) : isMobileViewport ? (
          <>
            <div id="club-draft">
              <MobilePublicDraftFlow />
            </div>
            <ZaloCommunityTipSettingsPanel />
          </>
        ) : (
          <>
            <MatchAutopilotCenter />
            <div id="draft-workspace">
              <DbDraftFlow />
            </div>
            <ZaloGreetingTestPanel />
            <div id="auto-session-control">
              <ZaloAutoSessionAdminPanel />
            </div>
            <ZaloCommunityTipSettingsPanel />
            <ZaloAutoSessionOperationsPanel />
            <ZaloAutoSessionAuditPanel />
            <div id="bot-overbook-control">
              <ZaloOverbookAdminPanel />
            </div>
          </>
        )}
      </div>
    </main>
  );
}
