# slate.lib.web

A responsive web client for the existing Slate ASP.NET Core API. The server remains the source of truth. This folder is independent of the Windows/Android projects and does not change the backend.

## Run locally

Use Node.js 24 and pnpm 11.19.0. From this folder:

```powershell
pnpm install --frozen-lockfile
Copy-Item .env.example .env.local
pnpm dev
```

Open http://localhost:3000. Before connecting, edit `.env.local`:

```dotenv
NEXT_PUBLIC_SLATE_DEFAULT_SERVER=https://your-existing-slate-backend
SLATE_ALLOWED_SERVERS=https://your-existing-slate-backend
```

`NEXT_PUBLIC_SLATE_DEFAULT_SERVER` is a non-secret form default, embedded at build time. `SLATE_ALLOWED_SERVERS` is a server-only, comma-separated list of exact approved backend base URLs, read at runtime. Both accept HTTP only for loopback development. Restart after changing configuration. Enter a device token in the connection form; never put it in an environment file, URL or source file.

For a k3s deployment, `SLATE_UPSTREAM_URL` may map that approved HTTPS identity to one operator-controlled internal HTTP service URL. The proxy supplies `X-Forwarded-Proto: https` only for this explicit mapping. The backend must trust only the actual web-pod CIDR; never configure unrestricted forwarded-header trust.

When the web app is behind a reverse proxy, set `SLATE_PUBLIC_ORIGIN` to its exact public HTTPS origin. Browser writes and sync requests use it for strict same-origin checks instead of the container's internal request origin.

Set `SLATE_SHARE_UPSTREAM_URL` to the API's share listener to turn on public share links; see docs/OPERATIONS.md.

The Next server must be able to reach the backend, including private DNS and Tailscale routing. A browser being connected to Tailscale does not automatically give a container that connectivity. No CORS change to Slate is required: requests pass through the same-origin `/api/slate/` proxy.

## Build and verify

```powershell
pnpm check
pnpm exec playwright install chromium
pnpm test:e2e
pnpm start
```

`check` runs lint, strict TypeScript, focused tests and the production build. `start` serves the standalone build on loopback port 3000, loading `.env.local` if present. Set `PORT` and `SLATE_WEB_HOST` to override. The start helper copies only generated/public web assets into `.next/standalone`; it never touches library data.

Browser tests run the production build on port 3100 using isolated, stateful API fixtures. They cover the requested six screen sizes, editing, conflict preservation, draft recovery, file operations, capture, attachments, links/history, mobile navigation, themes and accessibility. Generated screenshots are in `output/playwright`; HTML reports are in `playwright-report`.

Optional real integration is **read-only** and skipped unless `SLATE_TEST_SERVER` and `SLATE_TEST_TOKEN` are supplied. Use a development library, not production. It checks status and root listing only; it does not replace manual end-to-end validation against your server. Do not capture real tokens in shared test traces or terminal transcripts.

## Workspace

- Tabs sit at the top edge on every screen, with a close action for each note and horizontal scrolling when needed. Desktop keeps a Workspace tab; phones prioritize the open notes.
- One search icon opens a floating window. Ctrl/Cmd+K also opens it; filters, pagination, and saved searches stay inside that window.
- Desktop: resizable library and document panes; optional details pane; light/dark/system themes. Workspace menu contains settings, theme, and less frequent actions.
- Mobile: full-page notes, three core navigation destinations, capture, and an optional AI menu. Library and document details open in dismissible sheets.
- AI features are off by default and switched on per browser in Settings → AI. While off, intelligence commands and suggestions are hidden, search is keyword-only, and the browser runs no automatic analysis; saves still send change notifications so the server index stays current. Reading and comments are unaffected. The switch does not change server indexing or other clients.
- Editing: CodeMirror, Write/Read/Split, formatting, paste/drop/file uploads, explicit revision-protected saves.
- Reading: GFM, tables/tasks, syntax-highlighted code, callouts, math, diagrams, links and authenticated assets. Arbitrary HTML and external images are not loaded.
- Comments: select text in Read mode and choose **Ask about this** to leave a question on that passage, or use the Discussion section under every note. Agents answer through MCP with a reply or a linked page. Resolved threads stay visible; **Hide** tucks one away. See `../docs/COMMENTS.md`.
- Notifications: the bell (Activity on phones) opens a history of replies and new pages from other devices and agents. Each comment is its own entry and bulk page creation is bundled; there are no pop-ups.
- Library: lazy paged folders, create/rename/move/copy/duplicate/delete, search, Inbox and capped local Recent.
- Search: Lucene Keyword mode plus optional pgvector Meaning and fused All modes, shared metadata syntax, graceful keyword fallback and server-only provider credentials.
- Ask Slate: optional source-grounded research over library, note, folder/project, selected-note or selected-text scopes; strict evidence by default, streamed validated citations, and browser-local bounded follow-ups.
- Details: backlinks, outgoing links, metadata, read-only history and server Git status.

Shortcuts: `Ctrl/Cmd+K` opens search outside the editor and inserts a Markdown link inside it; `Ctrl/Cmd+S` saves; `Ctrl/Cmd+B/I` formats; `Ctrl/Cmd+F` searches in the editor; `Ctrl+Shift+C` captures; `Ctrl/Cmd+J` opens Ask Slate; `J` and `K` step to the next and previous note in the open note's folder whenever no field has the keyboard. `Ctrl+Tab`, `Ctrl+Shift+Tab` and `Ctrl+W` are handled where the browser permits interception; browser-reserved shortcuts may take precedence. Middle-click closes a document tab.

## Work and privacy

Tokens use session storage by default. “Remember this device” opts into local storage. Browser storage is accessible to scripts running on this origin and is not an encrypted vault. Use a trusted device and private HTTPS hosting. Disconnect removes the saved credential and in-memory API cache; it preserves unsaved drafts.

IndexedDB stores unsaved note/capture drafts scoped by server and library UUID. Recovery is explicit; it never writes to the server automatically. Capture retries keep the same UUID, timestamp and submitted text. A stale revision preserves the local draft and offers review. Browser storage can be cleared or evicted and is not a backup.

The PWA caches static assets only. It does **not** cache authenticated API responses or claim full offline editing/synchronization. Offline navigation shows a reconnect page. Unsaved drafts can be recovered after reconnecting. Install through the browser's app installation menu on HTTPS; physical Android Chrome installation still requires a device check.

## Deployment templates

`Dockerfile` uses this folder as build context. `deploy/k3s/web.yaml` is the root-owned production template for the separate `slate-web` namespace. It runs as a non-root user with a read-only root filesystem, fixed resources, health probes, private-registry credentials, an ingress NetworkPolicy and a fixed ClusterIP (`10.43.0.108:3000`) that the node's Cloudflare tunnel proxies to. There is no NodePort.

`TAILNET_NAME` in that file, and `DEPLOY_USER` in `deploy/server/`, are placeholders because this repository is public. `deploy/server/install.sh` fills them in. When you update a root-owned copy on the server by hand, fill them in first.

The manifest optionally reads a `slate-web-intelligence` Secret. If that Secret is absent, the deployment remains in keyword-only mode. See `docs/OPERATIONS.md` for the exact pgvector and embedding-provider variables; never place their values in the ConfigMap or image.

The browser uses `https://lib.karthiksurkanti.in` as its server identity. The server-side proxy maps that identity to the internal `slate.slate.svc.cluster.local` backend and validates browser write origins against the public HTTPS origin. The backend and native-client Tailscale route remain available.

Pushes to `main` validate the web client, publish immutable SHA and moving `main` images to GHCR, stage only the exact image reference on Megatron, and call the root-owned `slate-deploy-web` helper. The helper validates the SHA/path pair, renders the root-owned manifest, checks disk and filesystem constraints, waits for rollout, and verifies the authenticated sync boundary. It never applies storage resources or modifies the Library.

To repeat browser verification against a running local container, set its loopback URL and run:

```powershell
$env:SLATE_CONTAINER_URL = 'http://127.0.0.1:YOUR_MAPPED_PORT'
pnpm exec playwright test --config playwright.container.config.ts
```

This configuration does not start a second web server and accepts only loopback HTTP URLs. It uses isolated API fixtures and writes its report under `output/docker/playwright-report`.

See `docs/IMPLEMENTATION.md` for the endpoint map and phase checkpoints, and `docs/VERIFICATION.md` for tested coverage and limits.
