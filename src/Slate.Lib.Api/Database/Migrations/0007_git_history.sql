-- The library's Git history, copied into item_versions (phase 3, step 11 of docs/STORAGE.md): each version a commit saved
-- is a row with saved_by 'git' and the commit it came from. They number below the versions the database recorded itself,
-- oldest first, so history reads in order whichever recorded it. library.history_imported_at says the copy has run.
alter table item_versions add column git_commit text;
create index item_versions_commit on item_versions (item_id, git_commit) where git_commit is not null;
alter table library add column history_imported_at timestamptz;
