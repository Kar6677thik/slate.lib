import type { Metadata, Viewport } from "next";
import { Inter, Newsreader } from "next/font/google";
import { Providers } from "@/components/layout/providers";
import "./globals.css";
import "./ux.css";
import "./comments.css";
import "./notifications.css";
import "./theme.css";
// Self-hosted at build time: the browser never contacts Google for fonts.
const sans = Inter({ subsets: ["latin"], variable: "--font-sans", display: "swap" });
const serif = Newsreader({
  subsets: ["latin"],
  variable: "--font-serif",
  display: "swap",
  axes: ["opsz"],
  style: ["normal", "italic"],
});
export const metadata: Metadata = {
  title: "Slate — Your knowledge library",
  description: "A private space for everything you know.",
  applicationName: "slate.lib.web",
};
export const viewport: Viewport = {
  width: "device-width",
  initialScale: 1,
  viewportFit: "cover",
  themeColor: [
    { media: "(prefers-color-scheme: light)", color: "#f4f3ef" },
    { media: "(prefers-color-scheme: dark)", color: "#131312" },
  ],
};
export default function Layout({ children }: { children: React.ReactNode }) {
  return (
    <html lang="en" className={`${sans.variable} ${serif.variable}`} suppressHydrationWarning>
      <body>
        <Providers>{children}</Providers>
      </body>
    </html>
  );
}
