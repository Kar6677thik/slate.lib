-- Slate library schema, version 1.
-- Postgres becomes the single source of truth for the library (see docs/STORAGE.md).
-- Attachment bytes stay in the asset store on disk; only their metadata lives here.

create extension if not exists pg_trgm;

-- The library's identity (one row). Mirrors .slate/library.json.
create table library (
    id uuid primary key,
    schema_version int not null,
    created_at timestamptz not null default now()
);

-- Folders that exist on their own (empty folders, or folders created before any item).
-- An item's folder does not need a row here; listing derives folders from item paths too.
create table folders (
    path text primary key check (path <> '' and path !~ '(^/|/$|//)'),
    created_at timestamptz not null default now()
);
create unique index folders_path_ci on folders (lower(path));

-- Every library item. A Markdown note is kind 'note' with its source in body.
-- Later kinds (image, file, table, sheet) keep a short description in body and their typed payload in content.
create table items (
    id uuid primary key,
    kind text not null check (kind in ('note', 'image', 'file', 'table', 'sheet')),
    path text not null check (path <> '' and path !~ '(^/|/$|//)'),
    folder text not null generated always as (
        case when strpos(path, '/') = 0 then '' else regexp_replace(path, '/[^/]*$', '') end) stored,
    title text not null,
    body text not null default '',
    front_matter jsonb not null default '{}'::jsonb,
    content jsonb,
    revision bigint not null default 1,
    created_at timestamptz not null default now(),
    updated_at timestamptz not null default now(),
    search tsvector generated always as (
        setweight(to_tsvector('simple', coalesce(title, '')), 'A') ||
        setweight(to_tsvector('english', coalesce(body, '')), 'C')) stored
);
create unique index items_path_ci on items (lower(path));
create index items_folder_ci on items (lower(folder));
create index items_search on items using gin (search);
create index items_title_trgm on items using gin (lower(title) gin_trgm_ops);
create index items_updated on items (updated_at desc);
create index items_tags on items using gin ((front_matter -> 'tags'));

-- Every saved revision of an item, newest last. Replaces Git history for the library.
create table item_versions (
    item_id uuid not null references items (id) on delete cascade,
    revision bigint not null,
    path text not null,
    title text not null,
    body text not null,
    front_matter jsonb not null,
    content jsonb,
    saved_at timestamptz not null default now(),
    saved_by text,
    primary key (item_id, revision)
);

-- Comment threads on an item: page threads, or text threads anchored by a quote selector.
create table comment_threads (
    id uuid primary key,
    item_id uuid not null references items (id) on delete cascade,
    anchor jsonb not null,
    status text not null check (status in ('open', 'resolved')),
    hidden boolean not null default false,
    hidden_at timestamptz,
    created_at timestamptz not null,
    updated_at timestamptz not null,
    resolved_at timestamptz
);
create index comment_threads_item on comment_threads (item_id);
create index comment_threads_open on comment_threads (updated_at desc) where status = 'open' and not hidden;

create table comments (
    id uuid primary key,
    thread_id uuid not null references comment_threads (id) on delete cascade,
    author_kind text not null check (author_kind in ('user', 'agent')),
    author_name text not null,
    body text not null,
    linked_item_id uuid references items (id) on delete set null,
    created_at timestamptz not null
);
create index comments_thread on comments (thread_id, created_at);

-- Public read-only share links. Only a hash of each token is kept.
create table shares (
    id uuid primary key,
    item_id uuid not null references items (id) on delete cascade,
    label text,
    token_hash text not null unique,
    created_at timestamptz not null,
    expires_at timestamptz,
    opens int not null default 0,
    last_opened_at timestamptz
);
create index shares_item on shares (item_id);

-- Activity feed shown to the owner.
create table notifications (
    id uuid primary key,
    kind text not null,
    key text,
    actor jsonb not null,
    payload jsonb not null,
    created_at timestamptz not null,
    updated_at timestamptz not null,
    read_at timestamptz
);
create index notifications_recent on notifications (updated_at desc);
create unique index notifications_key on notifications (key) where key is not null;

-- Signed-in devices. Only a hash of each token is kept.
create table devices (
    id uuid primary key,
    label text not null,
    token_hash text not null unique,
    created_at timestamptz not null,
    last_used_at timestamptz,
    revoked_at timestamptz
);

-- Attachment metadata. The bytes stay in the asset store at objects/{id}{extension}.
create table assets (
    id uuid primary key,
    original_filename text not null,
    content_type text not null,
    byte_size bigint not null check (byte_size >= 0),
    sha256 text not null,
    extension text not null,
    inline_image boolean not null,
    created_at timestamptz not null,
    removed_at timestamptz
);
create index assets_sha256 on assets (sha256);

-- Which items reference which attachments, so removing an attachment can see who still uses it.
create table item_assets (
    item_id uuid not null references items (id) on delete cascade,
    asset_id uuid not null references assets (id) on delete cascade,
    primary key (item_id, asset_id)
);
create index item_assets_asset on item_assets (asset_id);
