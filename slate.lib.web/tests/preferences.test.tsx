import { useEffect } from "react";
import { act, render, screen, waitFor } from "@testing-library/react";
import { beforeEach, describe, expect, it } from "vitest";
import { PreferencesProvider, usePreferences } from "@/lib/storage/preferences";

const holder: { current?: ReturnType<typeof usePreferences> } = {};
function Probe() {
  const preferences = usePreferences();
  useEffect(() => {
    holder.current = preferences;
  });
  return <span data-testid="ai">{String(preferences.prefs.aiEnabled)}</span>;
}
const api = () => holder.current!;
const stored = () => JSON.parse(localStorage.getItem("slate.preferences") ?? "{}");

describe("AI preference", () => {
  beforeEach(() => localStorage.clear());

  it("starts off, including for browsers that only saved the old on-by-default setting", async () => {
    localStorage.setItem("slate.preferences", JSON.stringify({ aiEnabled: true, readerSize: 22 }));
    render(<PreferencesProvider><Probe /></PreferencesProvider>);
    await waitFor(() => expect(api().prefs.readerSize).toBe(22));
    expect(screen.getByTestId("ai").textContent).toBe("false");
  });

  it("keeps an opt-in, and saves the choice under both the new and the old field", async () => {
    localStorage.setItem("slate.preferences", JSON.stringify({ aiOptIn: true }));
    render(<PreferencesProvider><Probe /></PreferencesProvider>);
    await waitFor(() => expect(screen.getByTestId("ai").textContent).toBe("true"));
    act(() => api().set({ aiEnabled: false }));
    expect(stored()).toMatchObject({ aiOptIn: false, aiEnabled: false });
    act(() => api().set({ readerSize: 24 }));
    expect(stored()).toMatchObject({ aiOptIn: false, aiEnabled: false, readerSize: 24 });
  });
});
