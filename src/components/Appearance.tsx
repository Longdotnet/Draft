import { createContext, useContext, useLayoutEffect, useState, type ReactNode } from "react";
import { Palette } from "lucide-react";

const themes = [
  { id: "arena", label: "Arena · Tối", color: "#0f0f0f" },
  { id: "court", label: "Court · Xanh", color: "#ffffff" },
  { id: "mint", label: "Mint · Sáng", color: "#ffffff" },
] as const;
type Theme = (typeof themes)[number]["id"];
const key = "zyro-draft-appearance";
const AppearanceContext = createContext<{ theme: Theme; setTheme: (theme: Theme) => void }>({
  theme: "arena", setTheme: () => undefined,
});

function initialTheme(): Theme {
  try {
    const saved = localStorage.getItem(key);
    if (themes.some((item) => item.id === saved)) return saved as Theme;
  } catch { /* Storage may be disabled. */ }
  return "arena";
}

export function AppearanceProvider({ children }: { children: ReactNode }) {
  const [theme, setTheme] = useState<Theme>(initialTheme);
  useLayoutEffect(() => {
    document.documentElement.dataset.appearance = theme;
    document.querySelector('meta[name="theme-color"]')?.setAttribute("content", themes.find((item) => item.id === theme)!.color);
    try { localStorage.setItem(key, theme); } catch { /* Keep the in-memory choice. */ }
  }, [theme]);
  return <AppearanceContext.Provider value={{ theme, setTheme }}>{children}</AppearanceContext.Provider>;
}

export function AppearanceSelector() {
  const { theme, setTheme } = useContext(AppearanceContext);
  return (
    <label className="appearance-control">
      <Palette size={17} aria-hidden="true" />
      <select aria-label="Chọn giao diện" value={theme} onChange={(event) => setTheme(event.target.value as Theme)}>
        {themes.map((item) => <option key={item.id} value={item.id}>{item.label}</option>)}
      </select>
    </label>
  );
}
