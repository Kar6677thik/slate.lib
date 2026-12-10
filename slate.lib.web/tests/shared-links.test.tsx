import { render, screen } from "@testing-library/react";
import { it, expect } from "vitest";
import { MarkdownBody } from "@/components/reader/markdown";

const href = (id: string) => `/s/token/n/${id}`;

it("opens a bare wiki link at the note's start, even after a link to one of its sections", () => {
  render(
    <MarkdownBody
      source={"See [[Target#One]] and [[Target]]."}
      shared={{
        base: "/s/token",
        href,
        notes: [
          { raw: "[[Target#One]]", target: "Target", heading: "One", noteId: "a" },
          { raw: "[[Target]]", target: "Target", heading: null, noteId: "a" },
        ],
      }}
    />,
  );
  expect(screen.getByRole("link", { name: "Target#One" })).toHaveAttribute("href", "/s/token/n/a#one");
  expect(screen.getByRole("link", { name: "Target" })).toHaveAttribute("href", "/s/token/n/a");
});

it("matches a Markdown link with non-ASCII characters however the renderer encodes it", () => {
  render(
    <MarkdownBody
      source={"[Read](Café.md) and [Broken](100%.md)"}
      shared={{ base: "/s/token", href, notes: [{ raw: "[Read](Café.md)", target: "Café.md", heading: null, noteId: "b" }] }}
    />,
  );
  expect(screen.getByRole("link", { name: "Read" })).toHaveAttribute("href", "/s/token/n/b");
  expect(screen.queryByRole("link", { name: "Broken" })).toBeNull();
});

it("keeps wiki targets as written, so [[A B]] and [[A%20B]] stay different notes", () => {
  render(
    <MarkdownBody
      source={"[[A B|space]] and [[A%20B|literal]]"}
      shared={{
        base: "/s/token",
        href,
        notes: [
          { raw: "[[A B|space]]", target: "A B", heading: null, noteId: "c" },
          { raw: "[[A%20B|literal]]", target: "A%20B", heading: null, noteId: "d" },
        ],
      }}
    />,
  );
  expect(screen.getByRole("link", { name: "space" })).toHaveAttribute("href", "/s/token/n/c");
  expect(screen.getByRole("link", { name: "literal" })).toHaveAttribute("href", "/s/token/n/d");
});
