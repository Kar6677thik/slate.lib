import type { MetadataRoute } from "next";
export default function manifest(): MetadataRoute.Manifest {
  return {
    name: "Slate Library",
    short_name: "Slate",
    description: "Your private knowledge library.",
    start_url: "/",
    scope: "/",
    display: "standalone",
    background_color: "#131312",
    theme_color: "#131312",
    icons: [
      {
        src: "/icons/slate-192.png",
        sizes: "192x192",
        type: "image/png",
        purpose: "any",
      },
      {
        src: "/icons/slate-512.png",
        sizes: "512x512",
        type: "image/png",
        purpose: "any",
      },
    ],
  };
}
