import { useEffect } from "react";
import { ArrowRight, Bot, Check, Gift, UsersRound, Volleyball } from "lucide-react";
import { useNavigate } from "react-router-dom";
import { AppearanceSelector } from "../components/Appearance";

export function SplashScreen() {
  const navigate = useNavigate();

  useEffect(() => {
    const timer = window.setTimeout(() => {
      navigate("/app", { replace: true });
    }, 10000);

    return () => window.clearTimeout(timer);
  }, [navigate]);

  return (
    <main className="splash-page">
      <nav className="splash-nav" aria-label="Điều hướng chính">
        <a className="splash-brand" href="/" aria-label="ZYRO Draft">
          <span className="splash-brand-mark"><Volleyball size={20} aria-hidden="true" /></span>
          <span>ZYRO <b>Draft</b></span>
        </a>
        <div className="splash-nav-controls">
          <AppearanceSelector />
          <button className="splash-nav-action" type="button" onClick={() => navigate("/app")}>
            Mở bảng điều phối <ArrowRight size={16} aria-hidden="true" />
          </button>
        </div>
      </nav>

      <section className="splash-hero" data-enter>
        <div className="splash-copy">
          <p className="splash-kicker">Điều phối bóng chuyền</p>
          <h1>Chia đội bóng chuyền cho ZYRO</h1>
          <p className="splash-lead">
            Chọn buổi chơi, kiểm tra danh sách, chọn captain và hoàn tất draft trong cùng một luồng.
            Zalo tiếp tục theo dõi những việc cần người xử lý.
          </p>
          <div className="splash-fact" aria-label="Ba bước chính">
            <span>03 bước</span>
            <span>Buổi chơi</span>
            <span>Captain</span>
            <span>Draft</span>
          </div>
          <div className="splash-actions">
            <button className="button-primary splash-primary" type="button" onClick={() => navigate("/app")}>
              Mở bảng điều phối <ArrowRight size={17} aria-hidden="true" />
            </button>
            <span>Tự mở sau 10 giây</span>
          </div>
        </div>

        <div className="splash-ui-stage" aria-label="Xem trước luồng ZYRO Draft">
          <div className="splash-window">
            <div className="splash-window-bar">
              <div>
                <span className="splash-dot" />
                <strong>ZYRO Draft</strong>
              </div>
              <span className="splash-live">Xem trước</span>
            </div>
            <div className="splash-window-body">
              <div className="splash-ui-heading">
                <div>
                  <small>Buổi thi đấu</small>
                  <strong>Luồng chia đội</strong>
                </div>
                <Gift size={22} aria-hidden="true" />
              </div>
              <div className="splash-flow-list">
                <div className="splash-flow-row active">
                  <span><Check size={15} aria-hidden="true" /></span>
                  <div><strong>Danh sách tham gia</strong><small>Kiểm tra roster và slot</small></div>
                </div>
                <div className="splash-flow-row">
                  <span><UsersRound size={15} aria-hidden="true" /></span>
                  <div><strong>Chọn captain</strong><small>Chọn đại diện trước khi draft</small></div>
                </div>
                <div className="splash-flow-row">
                  <span><Gift size={15} aria-hidden="true" /></span>
                  <div><strong>Bốc túi & chốt team</strong><small>Kết quả sẵn sàng để chia sẻ</small></div>
                </div>
              </div>
            </div>
          </div>

          <div className="splash-mini-card">
            <span><Bot size={18} aria-hidden="true" /></span>
            <div>
              <small>Zalo bot</small>
              <strong>Theo dõi lifecycle</strong>
            </div>
          </div>
        </div>
      </section>
    </main>
  );
}
