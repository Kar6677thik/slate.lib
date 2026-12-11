-- Bulk operations (moving, copying, duplicating, renaming or deleting a selection) prepared and applied by the database
-- store: the preview someone reviewed, and the plan applying it carries out. Applying one is a single transaction, so an
-- operation is only ever prepared or committed. (Phase 3, step 6b of docs/STORAGE.md.)
create table bulk_operations (
    id uuid primary key,
    operation text not null check (operation in ('move', 'copy', 'duplicate', 'delete', 'rename')),
    state text not null check (state in ('prepared', 'committed')),
    preview jsonb not null,
    plan jsonb not null,
    repair_incoming boolean not null default false,
    created_at timestamptz not null default now(),
    updated_at timestamptz not null default now()
);
