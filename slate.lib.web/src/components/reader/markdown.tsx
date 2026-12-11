"use client";
import { Children, createContext, isValidElement, useContext, useState, type ReactNode } from "react";
import dynamic from "next/dynamic";
import ReactMarkdown from "react-markdown";
import remarkGfm from "remark-gfm";
import remarkFrontmatter from "remark-frontmatter";
import rehypeSanitize from "rehype-sanitize";
import rehypeHighlight from "rehype-highlight";
import type { PluggableList } from "unified";
import { Copy, Check } from "lucide-react";
import { assetId } from "@/lib/markdown/assets";
import { AssetView } from "@/components/assets/asset";
import { slateMarkdown, headingSlug } from "@/lib/markdown/slate-markdown";
import { useOptionalApi } from "@/lib/auth/context";
import { resolveNoteHref } from "@/lib/markdown/links";
import { normalizeMathDelimiters } from "@/lib/markdown/math";
import { useOptionalWorkspace } from "@/features/notes/workspace-context";
import type { Links, SharedNoteLink } from "@/lib/api/contracts";
import { IconButton } from "@/components/common/primitives";
import { renderBlock, sheetInfo } from "@/lib/sheet/sheet";
const Diagram = dynamic(() => import("./diagram"), { ssr: false });
const SheetGrid = dynamic(() => import("./sheet"), { ssr: false });
const MathReader = dynamic(() => import("./math-reader"), { ssr: false });
export type MarkdownProps = {
  source: string;
  links?: Links;
  title?: string;
  /** The note's library path, used to resolve relative links to other notes. */
  path?: string;
  /** Called with the source offset of a task list item whose checkbox the reader clicked. */
  onToggleTask?: (offset: number) => void;
  /** Called to replace the source from `start` to `end` (a block the reader edited, such as a sheet) with `text`. */
  /** Replaces a block of the source; false when the note can't take the change yet (a save is under way). */
  onEditBlock?: (start: number, end: number, text: string) => boolean;
  /**
   * A public share link's view of the note. The note then renders on its own: embedded files load through the link
   * (at `assets/{id}` under `base`) instead of the owner's session, and links to other notes become plain text unless
   * `notes` says the same link opens them, at `href(noteId)`.
   */
  shared?: SharedRendering;
};
export type SharedRendering = {
  base: string;
  notes?: SharedNoteLink[] | null;
  href?: (noteId: string) => string;
};
/** A Markdown link's destination as written: the renderer percent-encodes hrefs (Café.md arrives as Caf%C3%A9.md), the API keeps them as written. */
function decoded(value: string) {
  try {
    return decodeURI(value);
  } catch {
    return value; // A stray % is just text.
  }
}
/**
 * The note a link points at, matching the way the reader names it: by raw text, then the whole destination
 * (target#heading), and only then the bare target, so [[Target]] never borrows an earlier [[Target#One]]'s heading.
 * Wiki links match only wiki entries, compared as written ([[A B]] and [[A%20B]] are different notes); Markdown links
 * match only Markdown entries, decoded first because the renderer encodes their hrefs.
 */
function matchLink<T extends { raw: string; target: string; heading?: string | null; kind?: string }>(
  links: T[] | null | undefined,
  target: string | null | undefined,
  encoded: boolean,
) {
  if (!links || target == null) return undefined;
  // A wiki link and a Markdown link with the same text can resolve to different notes: only compare like with like.
  const kind = encoded ? "markdown" : "wiki";
  const candidates = links.filter((l) => (l.kind ?? "wiki") === kind);
  let whole: (l: T) => boolean;
  let bare: (l: T) => boolean;
  if (encoded) {
    const want = decoded(target);
    whole = (l) => decoded(l.target + (l.heading ? "#" + l.heading : "")) === want;
    bare = (l) => decoded(l.target) === want;
  } else {
    // Trimmed around the # the way the indexer does, so [[ Target # One | label ]] matches; otherwise exactly as written.
    const hash = target.indexOf("#");
    const page = (hash < 0 ? target : target.slice(0, hash)).trim();
    const heading = hash < 0 ? "" : target.slice(hash + 1).trim();
    whole = (l) => l.target === page && (l.heading ?? "") === heading;
    bare = (l) => l.target === page;
  }
  return candidates.find((l) => l.raw === target || l.raw === `[[${target}]]`) ?? candidates.find(whole) ?? candidates.find(bare);
}
const outward = /^(?:https?:|mailto:|#)/i;
type Position = { start: { offset?: number; column: number }; end: { offset?: number } } | undefined;
/**
 * A ```sheet block at the top level of the note, read from the source itself (as Slate.Lib.Core's SheetBlocks reads it):
 * whether its first row is a header, and its CSV.
 */
function sheetBlock(source: string, position: Position) {
  const start = position?.start.offset;
  const end = position?.end.offset;
  if (start == null || end == null || position!.start.column !== 1) return null;
  const lines = source.slice(start, end).split("\n").map((line) => line.replace(/\r$/, ""));
  const fence = /^ {0,3}(`{3,}|~{3,})(.*)$/.exec(lines[0]);
  const info = fence && (fence[1][0] !== "`" || !fence[2].includes("`")) ? sheetInfo(fence[2]) : null;
  if (!fence || !info) return null;
  let body = lines.slice(1);
  const closing = new RegExp(`^ {0,3}${fence[1][0] === "`" ? "`" : "~"}{${fence[1].length},}[ \\t]*$`);
  if (body.length > 0 && closing.test(body.at(-1)!)) body = body.slice(0, -1);
  return { start, end, header: info.header, csv: body.join("\n").replace(/\n+$/, "") };
}
function plain(children: ReactNode): string {
  return Children.toArray(children)
    .map((c) =>
      typeof c === "string" || typeof c === "number"
        ? String(c)
        : isValidElement<{ children?: ReactNode }>(c)
          ? plain(c.props.children)
          : "",
    )
    .join("");
}
function CodeBlock({ children }: { children: ReactNode }) {
  const [copied, setCopied] = useState(false);
  const child = Children.toArray(children)[0];
  const code = plain(children);
  if (
    isValidElement<{ className?: string }>(child) &&
    child.props.className?.includes("language-mermaid")
  )
    return <Diagram code={code} />;
  return (
    <div className="code-block">
      <div className="code-caption">
        <span>Code</span>
        <IconButton
          label={copied ? "Copied" : "Copy code"}
          onClick={() =>
            void navigator.clipboard
              .writeText(code)
              .then(() => {
                setCopied(true);
                setTimeout(() => setCopied(false), 1500);
              })
              .catch(() => setCopied(false))
          }
        >
          {copied ? <Check size={14} /> : <Copy size={14} />}
        </IconButton>
      </div>
      <pre>{children}</pre>
    </div>
  );
}
// What a code block needs from the note it's in. Passed by context so the block renderer can be one stable component:
// ReactMarkdown remounts a component whose function changes, which would throw away a sheet's selection on every save.
type BlockSource = { source: string; title?: string; onEditBlock?: MarkdownProps["onEditBlock"]; shared: boolean };
const BlockContext = createContext<BlockSource>({ source: "", shared: false });
function BlockRenderer({ node, children }: { node?: { position?: unknown }; children?: ReactNode }) {
  const { source, title, onEditBlock, shared } = useContext(BlockContext);
  const sheet = sheetBlock(source, node?.position as Position);
  if (!sheet) return <CodeBlock>{children}</CodeBlock>;
  return (
    <SheetGrid
      csv={sheet.csv}
      header={sheet.header}
      title={title}
      onChange={onEditBlock && !shared ? (csv) => onEditBlock(sheet.start, sheet.end, renderBlock(csv, sheet.header)) : undefined}
    />
  );
}
export default function Markdown(props: MarkdownProps) {
  const source = normalizeMathDelimiters(props.source);
  // Rewriting delimiters shifts source offsets, so task toggling only stays enabled when nothing was rewritten.
  const rendered = source === props.source ? props : { ...props, source, onToggleTask: undefined, onEditBlock: undefined };
  return /\$[^\n$]+\$|\$\$/.test(source) ? (
    <MathReader {...rendered} />
  ) : (
    <MarkdownBody {...rendered} />
  );
}
export function MarkdownBody({
  source,
  links,
  title,
  path,
  onToggleTask,
  onEditBlock,
  shared,
  remarkExtras = [],
  rehypeExtras = [],
}: MarkdownProps & {
  remarkExtras?: PluggableList;
  rehypeExtras?: PluggableList;
}) {
  const w = useOptionalWorkspace();
  const signedIn = useOptionalApi();
  const api = shared ? null : signedIn;
  const sharedAsset = (id: string) => `${shared!.base}/assets/${id}`;
  const seen = new Map<string, number>();
  function heading(level: 1 | 2 | 3 | 4 | 5 | 6, children: ReactNode) {
    const base = headingSlug(plain(children));
    const count = seen.get(base) ?? 0;
    seen.set(base, count + 1);
    const id = base + (count ? `-${count}` : "");
    const H = `h${level}` as const;
    if (
      level === 1 &&
      title === plain(children) &&
      seen.size === 1 &&
      count === 0
    ) {
      return <span id={id} />;
    }
    return (
      <H id={id}>
        <a
          className="heading-anchor"
          href={"#" + id}
          aria-label={`Link to ${plain(children)}`}
        >
          #
        </a>
        {children}
      </H>
    );
  }
  return (
    <article className="markdown">
      <BlockContext.Provider value={{ source, title, onEditBlock, shared: !!shared }}>
      <ReactMarkdown
        remarkPlugins={[
          remarkGfm,
          remarkFrontmatter,
          slateMarkdown,
          ...remarkExtras,
        ]}
        rehypePlugins={[
          rehypeSanitize,
          [rehypeHighlight, { detect: false, ignoreMissing: true }],
          ...rehypeExtras,
        ]}
        skipHtml
        components={{
          li: ({ node, children, className }) => (
            <li
              className={className}
              data-task-offset={
                className?.includes("task-list-item")
                  ? node?.position?.start.offset
                  : undefined
              }
            >
              {children}
            </li>
          ),
          input: ({ checked }) => (
            <input
              type="checkbox"
              disabled={!onToggleTask}
              checked={!!checked}
              readOnly
              aria-label={
                onToggleTask
                  ? checked
                    ? "Mark task as not done"
                    : "Mark task as done"
                  : checked
                    ? "Completed task"
                    : "Incomplete task"
              }
              onClick={(event) => {
                event.preventDefault();
                const offset = Number(
                  event.currentTarget.closest("li")?.dataset.taskOffset,
                );
                if (onToggleTask && Number.isFinite(offset))
                  onToggleTask(offset);
              }}
            />
          ),
          h1: ({ children }) => heading(1, children),
          h2: ({ children }) => heading(2, children),
          h3: ({ children }) => heading(3, children),
          h4: ({ children }) => heading(4, children),
          h5: ({ children }) => heading(5, children),
          h6: ({ children }) => heading(6, children),
          pre: BlockRenderer,
          a: ({ children, href }) => {
            const id = assetId(href);
            if (id && shared)
              return (
                <a href={sharedAsset(id)} target="_blank" rel="noopener noreferrer">
                  {children}
                </a>
              );
            if (id) return <AssetView id={id} label={plain(children)} />;
            const wiki = href?.startsWith("/__slate/wiki?");
            const target = wiki
              ? new URL(href!, "https://slate.invalid").searchParams.get(
                  "target",
                )
              : href;
            // A shared page opens only the notes its link covers; links to the rest of the library read as plain text.
            if (shared && !outward.test(href ?? "")) {
              const open = shared.href && matchLink(shared.notes, target, !wiki);
              return open ? (
                <a className="shared-note-link" href={shared.href!(open.noteId) + (open.heading ? "#" + headingSlug(open.heading) : "")}>
                  {children}
                </a>
              ) : (
                <span className="shared-note-ref">{children}</span>
              );
            }
            const link = matchLink(links?.outgoing, target, !wiki);
            if (w && (wiki || link)) {
              const byIdTarget = /^id:[0-9a-f-]{36}(?:#.*)?$/i.test(target ?? "");
              return (
                <button
                  className={`wiki-link ${link?.state === "resolved" || (!link && byIdTarget) ? "" : "unresolved"}`}
                  title={
                    link?.state === "resolved"
                      ? "Open note"
                      : link?.state === "ambiguous"
                        ? "Ambiguous note title"
                        : "Find this note"
                  }
                  onClick={() => {
                    const byId = target?.match(/^id:([0-9a-f-]{36})(?:#.*)?$/i)?.[1];
                    if (link?.targetId) w.open(link.targetId);
                    else if (byId) w.open(byId);
                    else {
                      w.setQuery(target ?? plain(children));
                      w.navigate("search");
                    }
                  }}
                >
                  {children}
                  {link?.state !== "resolved" && !(!link && byIdTarget) && (
                    <small> {link?.state === "ambiguous" ? "?" : "↗"}</small>
                  )}
                </button>
              );
            }
            // Relative links to other notes open inside Slate, even before (or without) the server's link index.
            const local = path && api ? resolveNoteHref(path, href) : null;
            if (local && api && w)
              return (
                <button
                  className="wiki-link"
                  title="Open note"
                  onClick={() =>
                    void api
                      .noteByPath(local.path)
                      .then((target) => w.open(target.id))
                      .catch(() => {
                        w.setQuery(local.path.split("/").at(-1)!.replace(/\.md$/i, ""));
                        w.navigate("search");
                      })
                  }
                >
                  {children}
                </button>
              );
            return (
              <a
                href={href}
                target={href?.startsWith("#") ? undefined : "_blank"}
                rel="noopener noreferrer"
              >
                {children}
              </a>
            );
          },
          img: ({ alt, src }) => {
            const id = assetId(typeof src === "string" ? src : undefined);
            if (id && shared)
              return <img src={sharedAsset(id)} alt={alt ?? ""} loading="lazy" />;
            return id ? (
              <AssetView id={id} label={alt ?? "Image"} image />
            ) : (
              <span className="muted">
                External image: {alt ?? "image"} (not loaded)
              </span>
            );
          },
        }}
      >
        {source}
      </ReactMarkdown>
      </BlockContext.Provider>
    </article>
  );
}
