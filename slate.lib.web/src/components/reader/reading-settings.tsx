"use client";
import * as Menu from "@radix-ui/react-dropdown-menu";
import { useTheme } from "next-themes";
import { Moon, Sun } from "lucide-react";
import { usePreferences, readerSizes, readerWidths } from "@/lib/storage/preferences";
import { IconButton } from "@/components/common/primitives";

/** Reading comfort for the note reader: text size, column width and the colour theme, kept per browser. */
export function ReadingSettings() {
  const { prefs, set } = usePreferences();
  return (
    <Menu.Root>
      <Menu.Trigger asChild>
        <button type="button" className="reading-settings-trigger" aria-label="Reading settings" title="Reading settings">
          Aa
        </button>
      </Menu.Trigger>
      <Menu.Portal>
        <Menu.Content className="item-menu reading-settings" align="end" sideOffset={6} collisionPadding={10}>
          <Menu.Label className="menu-label">Text size</Menu.Label>
          <Menu.RadioGroup value={String(prefs.readerSize)} onValueChange={(v) => set({ readerSize: Number(v) })}>
            {readerSizes.map(([size, label]) => (
              <Menu.RadioItem key={size} value={String(size)} onSelect={(e) => e.preventDefault()}>
                <Menu.ItemIndicator className="menu-check">✓</Menu.ItemIndicator>
                {label}
              </Menu.RadioItem>
            ))}
          </Menu.RadioGroup>
          <Menu.Separator />
          <Menu.Label className="menu-label">Line length</Menu.Label>
          <Menu.RadioGroup value={String(prefs.width)} onValueChange={(v) => set({ width: Number(v) })}>
            {readerWidths.map(([width, label]) => (
              <Menu.RadioItem key={width} value={String(width)} onSelect={(e) => e.preventDefault()}>
                <Menu.ItemIndicator className="menu-check">✓</Menu.ItemIndicator>
                {label}
              </Menu.RadioItem>
            ))}
          </Menu.RadioGroup>
        </Menu.Content>
      </Menu.Portal>
    </Menu.Root>
  );
}

/** One-click switch between the light and dark reader. */
export function ThemeToggle() {
  const { resolvedTheme, setTheme } = useTheme();
  const dark = resolvedTheme !== "light";
  return (
    <IconButton label={dark ? "Switch to light theme" : "Switch to dark theme"} onClick={() => setTheme(dark ? "light" : "dark")}>
      {dark ? <Sun size={16} /> : <Moon size={16} />}
    </IconButton>
  );
}
