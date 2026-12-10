"use client";
import {
  createContext,
  useContext,
  useEffect,
  useState,
  type ReactNode,
} from "react";
type Preferences = {
  aiEnabled: boolean;
  fontSize: number;
  lineNumbers: boolean;
  wrap: boolean;
  mode: "write" | "preview" | "split";
  width: number;
  readerSize: number;
};
/** Reader text sizes in px, and line lengths in px of the reading column. */
export const readerSizes = [
  [17, "Small"],
  [20, "Default"],
  [22, "Large"],
  [24, "Extra large"],
] as const;
export const readerWidths = [
  [640, "Narrow"],
  [720, "Default"],
  [860, "Wide"],
] as const;
const defaults: Preferences = {
  aiEnabled: false,
  fontSize: 15,
  lineNumbers: true,
  wrap: true,
  mode: "preview",
  width: 720,
  readerSize: 20,
};
/** Older builds stored free widths (680, 780, 1000); keep the reader close to what was chosen. */
function nearestWidth(width: number) {
  return readerWidths.reduce((best, [option]) => (Math.abs(option - width) < Math.abs(best - width) ? option : best), readerWidths[1][0] as number);
}
const Context = createContext<{
  prefs: Preferences;
  set: (patch: Partial<Preferences>) => void;
}>({ prefs: defaults, set: () => {} });
export function PreferencesProvider({ children }: { children: ReactNode }) {
  const [prefs, setPrefs] = useState(defaults);
  useEffect(() => {
    try {
      const p = JSON.parse(localStorage.getItem("slate.preferences") ?? "{}");
      setPrefs({
        // AI tools are opt-in. Stored as aiOptIn so browsers that only ever saw the old
        // on-by-default aiEnabled start with AI off.
        aiEnabled: p.aiOptIn === true,
        fontSize: Math.min(22, Math.max(12, Number(p.fontSize) || 15)),
        lineNumbers: p.lineNumbers !== false,
        wrap: p.wrap !== false,
        mode: ["write", "split"].includes(p.mode) ? p.mode : "preview",
        width: nearestWidth(Number(p.width) || 720),
        readerSize: Math.min(26, Math.max(14, Number(p.readerSize) || 20)),
      });
    } catch {}
  }, []);
  return (
    <Context.Provider
      value={{
        prefs,
        set(patch) {
          setPrefs((p) => {
            const next = { ...p, ...patch };
            try {
              // aiEnabled is mirrored so an older build reading this record keeps the same choice.
              localStorage.setItem("slate.preferences", JSON.stringify({ ...next, aiOptIn: next.aiEnabled }));
            } catch {}
            return next;
          });
        },
      }}
    >
      <div
        style={
          {
            display: "contents",
            "--reader-width": prefs.width + "px",
            "--reader-size": prefs.readerSize + "px",
          } as React.CSSProperties
        }
      >
        {children}
      </div>
    </Context.Provider>
  );
}
export const usePreferences = () => useContext(Context);
