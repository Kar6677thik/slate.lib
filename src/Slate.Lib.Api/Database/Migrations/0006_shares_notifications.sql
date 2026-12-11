-- Share links and the activity feed kept in the database (phase 3, step 10 of docs/STORAGE.md). A link opens one note or
-- one folder (by its library path, optionally with its subfolders), and a closed link keeps its record for a month.
alter table shares alter column item_id drop not null;
alter table shares add column folder text;
alter table shares add column include_subfolders boolean not null default false;
alter table shares add column revoked_at timestamptz;
-- When the share link and feed files were copied in; until then the files hold them, even while the database serves.
alter table library add column state_moved_at timestamptz;
alter table shares add constraint shares_target check ((item_id is null) <> (folder is null));
create index shares_folder on shares (lower(folder)) where folder is not null and revoked_at is null;
-- A notification's payload is its whole record, exactly as the feed keeps it; the other columns are copies for queries.
