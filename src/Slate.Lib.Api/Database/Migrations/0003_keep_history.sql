-- A deleted note can be recovered, and so can its comments; a share link keeps its record after its note goes. So deleting
-- an item no longer deletes its versions, its comment threads or its share links, and a comment no longer loses the item
-- it linked to. Those rows stay until something removes them on purpose. (Phase 3 of docs/STORAGE.md.)
alter table item_versions drop constraint item_versions_item_id_fkey;
alter table comment_threads drop constraint comment_threads_item_id_fkey;
alter table comments drop constraint comments_linked_item_id_fkey;
alter table shares drop constraint shares_item_id_fkey;
create index item_versions_saved on item_versions (item_id, saved_at desc);

-- Which store serves the library: 'files' (the Markdown library, copied here) or 'database' (this database, after the
-- cutover). Recorded here so the copy from the files can never overwrite what was written to the database since.
alter table library add column store text not null default 'files' check (store in ('files', 'database'));
alter table library add column cutover_at timestamptz;
