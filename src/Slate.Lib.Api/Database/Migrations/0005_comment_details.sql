-- What a note's comment file holds that the tables didn't yet: the order of its threads and of each thread's comments
-- (a file lists them as they were added, and two can share a timestamp), and the title and path a linked answer note had
-- when it was linked, which is what's shown once that note is gone. (Phase 3, step 8 of docs/STORAGE.md.)
alter table comment_threads add column position integer not null default 0;
alter table comments add column position integer not null default 0;
alter table comments add column linked_title text;
alter table comments add column linked_path text;
-- A thread belongs to one note, and its order is within that note; a comment's within its thread.
create index comment_threads_order on comment_threads (item_id, position);
