# Storage: moving the library to Postgres

Slate's library is moving from Markdown files with Git sync and a Lucene index to a single Postgres database. This page covers the plan, the schema, and how backups and restores work. Nothing changes for readers until the cutover phase. Until then the database stays switched off unless a connection string is set.

## Why

- **Speed.** One indexed query replaces a file scan, a parse cache, a Lucene index and a link index that all have to agree.
- **More kinds of content.** Images, files, tables and spreadsheets don't fit in Markdown front matter. In the database, each one is an item with a `kind` and a JSON `content` column.
- **One source of truth.** The owner never edits files outside Slate. Notes are written through the app or by agents over MCP, so Git sync no longer earns its complexity.

## Phases

| Phase | What ships | Rollback |
| --- | --- | --- |
| 0 | Speed fixes to the current file store (done) | Revert the PR |
| 1 | The database foundation: schema, migrations, startup, `/v1/database`, a Postgres StatefulSet, and backups with a restore drill | The database is unused, so remove it |
| 2 | An importer from Markdown, plus shadow reads that compare database results with file results | Turn shadow reads off |
| 3 | Cutover: reads and writes go to the database. The Markdown library stays on disk, read-only | Point the API back at the files |
| 4 | New kinds: images and files, tables, and spreadsheets that the UI and MCP can both edit (done) | Hide the new kinds |
| 5 | Remove Lucene, the link index and Git sync | None needed: the database has been the source of truth since phase 3 |

## Configuration

| Setting | Meaning |
| --- | --- |
| `Database__ConnectionString` | An Npgsql connection string. When it's empty, the database is off and `/v1/database` reports `NotConfigured`. |
| `Database__Mirror` | `false` stops the phase 2 copy (below). On by default when the database is configured. |
| `Library__Store` | `files` (the default) or `database`: which store serves the library. See "The switch" below. |

When the API starts, it connects in the background and applies any pending migrations. If Postgres isn't reachable, it retries with backoff from 2 seconds up to 60 seconds and reports `Unavailable`. While the files serve, startup never blocks on the database (beyond 10 seconds to learn whether it served last). With `Library__Store=database`, startup waits up to two minutes for it, then fails.

`GET /v1/database` reports `state`, `schemaVersion`, `latestSchemaVersion`, `migratedAt`, `detail`, `mirror` and `store`. The state is one of `NotConfigured`, `Starting`, `Ready`, `Unavailable` or `Incompatible`. **Settings → Storage** in the web app shows the same thing in one line.

## The copy (phase 2)

While the Markdown library is still the source of truth, the API keeps a copy of it in the database and checks the copy after every change. Nothing reads from the copy yet; it's how phase 3 gets proven safe.

- **When it runs.** Once the database is `Ready`, and again whenever the library changes. It checks for changes every two seconds. `POST /v1/database/mirror` runs it at once; at most one such run starts every 30 seconds, and an unchanged library checked in that time just gets the last result.
- **What it copies.** Every note, folder and attachment record, and which notes use which attachments. A note's `body` is its exact Markdown source, front matter included, so the cutover can serve it byte for byte. `front_matter` holds a parsed copy of the tags, aliases, type, status and dates, for queries. Each change to a note adds a row to `item_versions`.
- **What it checks.** After each copy it reads everything back and compares it with the library: each note's path, title and source (by SHA-256), every folder, every note-to-attachment link, and every folder's listing as the database would serve it. It then reads the library back through the database store the way the API will after the cutover (every note by id and by path, and every page of every folder) and compares each answer with the file store's; `mirror.comparison.reads` counts those, and a difference counts as `different` (`read: …`). `mirror.state` is `InSync` when all of that matches, and `Different` (with counts and up to 20 examples in `mirror.comparison`) when it doesn't. The next run rewrites the copy from the library, so a difference that stays `Different` across runs points at a real mismatch to fix before cutover.
- **An incomplete library is never copied.** If rereading the library fails partway, the list of notes is incomplete until a reread succeeds. Runs fail in that time, rather than copying the partial list and deleting the rest from the database.
- **Names the database can't tell apart.** The library compares names ignoring case the way .NET does; the database's unique indexes use its own `lower()`, which in a Unicode-aware locale can fold two of those names into one (the theta symbol `ϴ` and `θ`). A run looks for such pairs first and, if there are any, fails with their names before changing anything. Rename one of each.
- **One library per database.** If the database already holds a different library (another `library` row), the copy stops before changing anything and `mirror.state` is `Failed` with the reason. Point Slate at an empty database or at that library's own.
- **Notes with a NUL character.** Postgres text can't hold NUL, so a note with one (only an outside edit can make one; Slate refuses to save it) is left out of the copy and reported. While it's left out, its row in the copy is gone (its `item_versions` rows stay); once the NUL is removed, the next run copies it again, numbering on from its earlier versions. Until cutover, Git holds every note's real history, and the copy's `item_versions` only record the changes the mirror saw. Restoring an older version that has one drops the NUL. A YAML escape that decodes to NUL (`title: "E\0x"`) is different: Slate drops the NUL when it reads the front matter, so the title is `Ex` everywhere (and a value that was only NULs counts as absent), and the note is copied like any other.
- **Failure reasons.** `mirror.detail` shows a reason as is only when it is one of the mirror's own (a different library, an incomplete reread). Any other failure shows a general message, and the details, which can name server paths, go to the server log.
- **Turning it off.** Set `Database__Mirror=false`. The copy stays in the database, unused.
- **Not copied.** Share links and notifications move into the database at the switch (step 10), not before. Devices stay in their file, so authentication never depends on the database.

## The cutover (phase 3, planned)

Phase 3 makes the database the library's source of truth. Callers depend on `ILibraryStore`; `LibraryStore` (Markdown files) is one implementation and a database-backed store will be the other, so no response changes whichever one serves.

What stays the same for clients:
- A note's revision stays the SHA-256 of its id, path and source, so an `If-Match` taken before the switch still works after it.
- Lookups by path stay exact-case on Linux, and new names are still refused when they match an existing one ignoring case.
- Folder pages keep their order (folders first, then names ignoring case).
- Errors keep their status codes.

How it's kept safe:
- **Write-through export.** After the switch, every change is still written to the Markdown files, and Git keeps committing them. So history, restore and recovery work unchanged, and switching back loses nothing. A failed export never fails the request: an export check compares the files with the database on a schedule and rewrites any that differ.
- **The switch.** It's a setting (`Library__Store`). Before the first switch, the API copies the files into the database one last time and requires an exact match. Switching back first brings the files up to date from the database and checks them.
- **What stays where.** Search (Lucene) and links stay in memory, loaded from whichever store serves. Devices stay in their file, so authentication never depends on the database.
- **Comments, shares and notifications** move into the database, with their JSON files kept as an export.
- **Git history** is imported into `item_versions` last, once everything else runs from the database.

The work lands in small pull requests, each safe to deploy alone:
1. The `ILibraryStore` seam (done).
2. A contract test suite (`tests/Slate.Lib.Tests/LibraryStoreContract.cs`) that runs against the file store now, and against both later (done).
3. A schema change (migration 0003): deleting a note keeps its versions, comment threads and share links, since a deleted note can be recovered; the library records which store serves it, and the copy from the files stops once that's the database (done). The table changes comments, shares, bulk operations and replay need come with those steps.
4. Database reads (`DatabaseLibraryStore`), compared against file reads in production after every copy, and passing the contract suite (done).
5. Database writes, written through to the files (done). See "Database writes" below.
6. Replay, the note workflows (answering a question, appending a capture, wiki export, link repair) and attachment cleanup (done). See "Workflows, replay and cleanup" below.
   - 6b. Bulk operations (move, copy, duplicate, rename and delete of a selection), each applied in one transaction, with their plans kept in the database (migration 0004). See "Bulk operations" below.
7. The export check: it compares the files with the database and rewrites any that differ (done). See "The export check" below.
8. Comments in the database, written through to their files (migration 0005) (done). See "Comments" below.
9. The switch itself, with the checks above and switching back (done). Then production switches. See "The switch" below.
10. Share links and notifications in the database, written through to their files; a folder change closes its links in its own transaction (migration 0006) (done). See "Share links and notifications" below.
11. Git history copied into `item_versions`, once, below the versions the database recorded itself (migration 0007) (done). See "Git history" below.

### Database writes (step 5)

The database store creates, saves, captures, renames, moves, copies and deletes notes and folders itself, and makes daily notes. Nothing in production uses it until the switch (step 9); the contract suite runs it against every behaviour the file store has.

- **One transaction per change.** It makes the same checks as the file store, in the same order, so a refused change fails with the same error. It takes the file store's writer lock and the copy's advisory lock, so changes stay in order and a copy from the files never runs halfway through one.
- **Versions.** Every save writes a row to `item_versions` (`saved_by` is `slate`; the copy's rows say `mirror`), including a move or rename, since the path is part of a note's revision.
- **Checked before anything changes.** Size, NUL characters, names, clashes, and every path a folder's contents would have at its new place (the 220-character limit) are checked before the transaction writes anything or folder listeners (share links) hear of it.
- **Written through.** Once the change commits, the same change is made to the Markdown files (`LibraryStore.Export`), and the file store rereads, reindexes and marks it for Git as if it had made it. So search, links, snapshots and Git history follow the database. Each step names the note it expects; a file that holds a different note (one an earlier failure left behind) is never overwritten, moved or deleted. If writing the files fails, the change still stands, the file store rereads the disk so it serves what's really there, and `DatabaseLibraryStore.ExportFailures` counts it; the export check (step 7) brings the files back in line. Until it does, that change isn't in Git, so Git restore can't see it; the database keeps its versions, and restoring from `item_versions` comes with step 11.
- **Deleted ids.** A deleted note's versions, comment threads and share links stay under its id, so creating a note with that id is refused, and so is a capture retried after its note was deleted. Recovering a deleted note (`Recover`, which Git restore's "recover" uses) may take it back, and the note's versions carry on from where they stopped.
- **Attachments.** Uploads go to the asset store, not the database. When a saved note uses an attachment, its details are recorded in `assets` with the note's link, since after the switch no copy fills them in.
- **Where the two stores differ.** The database holds only notes and folders. So a folder copies whole even when its directory holds other files (the file store refuses those), and the item count a folder delete reports counts only notes and folders. A delete still needs recursive confirmation when the folder's directory holds anything at all, and without it, the files are never deleted recursively.
- **Not yet.** A refresh after the files change outside Slate (a Git pull or restore) still goes through the file store, and the database copies the result, until Git writes to the database.

### Workflows, replay and cleanup (step 6)

- **One copy of the workflows.** Answering a question, appending a capture, wiki export and link repair are written once (`NoteWorkflows`) against `ILibraryStore`. Each store runs that same code, reading and saving through itself under its writer lock, so the two make the same checks and the same change. The save is the store's ordinary save, so in the database it's a new version written through to the files.
- **Replay** is the file store's code too, run against whichever store serves. Its receipts stay where they are, beside the operation journals in `.slate/operations/replay`, so work replayed before a switch (or before switching back) isn't done twice. Replaying the creation of a note that was deleted is refused in the database, as any new note with a deleted note's id is.
- **Attachment cleanup** can't be undone, so the database store needs both sources to agree that no note uses the attachment: the file store's checks (every note file, and the attachment's age), then every note in the database. The attachment's row goes from `assets` in the same transaction as that last check, and the file after it, under the same writer lock. If removing the file fails or the process stops in between, the file is still there and still listed, so cleaning it up again finishes the job. A retry after the file is gone removes any row left too.

### Bulk operations (step 6b)

- **Preview.** The database store reads the selection in one transaction, makes the file store's checks (one to 500 items, a folder never into itself, no two items landing on one name, at most 5,000 notes and 64 MiB), and works out everything applying will write: each note's new path and Markdown, with links between the selected notes pointed at their new place (or, for a copy, at the copies, which get new ids), and the link repairs a move offers. That plan is stored in `bulk_operations` beside the preview, and the fingerprint covers both.
- **Apply.** It checks that every note in the plan still has the revision it had, that each folder still holds the same folders and notes, and that every destination is still free, and it checks the repairs it was asked to make the same way. Then it makes the whole change and marks the operation committed in one transaction, so an operation happens once and entirely or not at all, and is written through to the files. The file store needs a journal and a rollback for the same guarantee; the database doesn't.
- **Retries and status.** Applying a committed operation again reports it completed and changes nothing. An operation ID is used once, in either store. An operation the file store prepared before the switch stays the file store's: its status is still answered, and a retry of one it applied still reports completed, but one it never applied has to be previewed again.
- **What a delete takes.** A bulk delete takes a folder only if its directory holds nothing but the notes the database put there and `.gitkeep` markers. Another file, a hidden file or folder, a link, or a note only on disk was never shown to whoever reviewed the delete, and Git doesn't keep the other files, so it's refused at the preview and again at apply, before any share link closes. The file store refuses the same.
- **Where the two stores differ.** As for single changes, the database holds only notes and folders, so a folder with other files in it still moves whole (nothing is lost), and a copy takes only its notes and folders, where the file store refuses both.
- **Folders on disk.** Before any share link closes, a folder that moves or goes (in a bulk operation or a single rename, move or delete) must hold on disk exactly the notes the database has there, each at its place. A folder that moves must also have none of them missing (the move carries only what's on disk), and any other file it carries along must still be a path the library accepts at its new place, such as within the 220-character limit. Otherwise it's refused and nothing changes, rather than committed and then refused by the export or left unreadable.
- **Share links and the database.** While the files serve, a share link closes before the change, so a failure after that leaves the link closed though nothing moved. Once the database serves, links close in the change's own transaction (step 10).
- **What's reported.** The notes a change made, which notifications list, are read from the database (`NotesAt`), so they're what was committed.
- **Size.** A link repair that would take a note over 2 MiB is refused at the preview, like any other save that would.
- **Case.** A bulk rename may change only the case of a name, on any platform, as in the file store.

### The export check (step 7)

`DatabaseLibraryStore.VerifyExport` makes the Markdown files hold what the database does, after a change whose write-through failed or an edit made to the files by hand. Step 9 runs it on a schedule once the database serves, and before switching back.
- It rereads the files, then makes each folder the database has, and writes each note where the database puts it with its exact source, moving the note's file there first if the files hold it somewhere else.
- Each repair is its own change to the files, made through the same export as any other change, so it follows the same rules: a file that holds a different note is never overwritten or moved, and a repair that can't be made is counted as failed while the rest still go ahead.
- Nothing is deleted. A note or folder on disk that the database doesn't have is reported (`Extra`), since it may hold work the database never saw.
- It runs under the writer lock, so no change happens halfway through it.
- `DatabaseCommentFiles.VerifyFiles` does the same for comment files. A comment file that can't be read, or that names another note, is left alone and counted, since it may be the only copy of comments the database never saw. A note whose last thread was deleted while its file couldn't be written has no rows left, so the store remembers it until the check has emptied the file. A comment change and the check's repair of the same note never run at once.

### Comments (step 8)

- **Where they're kept.** `NoteCommentStore` decides what each comment change does; where a note's comments are kept is behind `ICommentFiles`. `CommentFiles` keeps them in `.slate/comments/{noteId}.json`, as before. `DatabaseCommentFiles` keeps them in `comment_threads` and `comments` and writes each change through to the note's file, so Git keeps comments as before. If that write fails, the change still stands, and `ExportFailures` counts it; the export check rewrites the file. Production keeps using the files until the switch.
- **Exactly the file.** Migration 0005 adds what the file holds and the tables didn't: the order of threads and of each thread's comments (two can share a timestamp), and the title and path a linked answer note had when it was linked, which is what's shown once that note is gone. Read back, a note's comments serialize to the same bytes as its file.
- **Time.** Postgres keeps time to the microsecond, so comment changes now record time to the microsecond in either store. Files written before then can hold finer times; files and database copies are compared as data, with times in UTC to the microsecond, so those count as the same.
- **The copy.** The copy from the files brings each note's comments across too, and the check compares them. It runs again when a comment file changes, not only when notes do. A file with a NUL character is left out and reported, as notes are. Two files that use the same thread or comment ids (a file copied by hand) stop the copy, with their ids named, before it changes anything. New comments drop NUL characters, which the database can't hold.

### The switch (step 9)

`Library__Store` chooses the store, and the database records which one serves (`library.store`, with `cutover_at`). The API decides once at startup (`LibraryCutover.Decide`), before it serves anything:
- **The first switch** (`database`, while the database records `files`). The files are copied into the database one last time, with every comment, and the copy is checked as the copy always is: every note, folder, attachment link, listing and comment, and every read the API makes, through both stores. Only an exact match switches; the database then records that it serves. Anything else (a difference, a note the database can't hold, a comment file that can't be read, another library in the database) keeps the files serving, and `store.detail` and the server log say why. Fix it and restart.
- **While the database serves.** Notes, folders and comments are read and written in the database and written through to the files, which Git keeps committing. Each start runs the export check before serving, and it runs again every minute (`ExportCheckService`); `store` reports the last result and how many write-throughs failed since startup. The phase 2 copy is off.
- **Changes made to the files outside Slate** (a Git pull, import or restore) are taken into the database when the library rereads them, under the writer lock, as the copy would take them. Until that import succeeds, a marker beside the library (`.slate/database-import-pending`, never committed) keeps it pending across restarts, and the export check waits rather than write the database's older notes back over the files. The import holds the comment storage's lock too, so a comment saved meanwhile isn't undone by the older copy it read, and it takes everything or nothing: a file the database can't store (one with a NUL character) leaves it pending, rather than making a note vanish from what's served. The export check settles a waiting import and checks the files under one hold of the writer lock, so no outside change can slip in between. A plain refresh is refused while a change the database holds hasn't reached the files (a note or comment write-through failed and no export check has caught up since), since it would put the older file back over it; the check and the import happen under one hold of the writer lock. A Git import isn't refused. Before it's taken in, the changes the files missed are written to them, except where Git changed the same file (a note or a comment file): there the Git change wins. A folder Git emptied or removed is left as Git has it; any other folder the files are missing is made. Which changes the files missed isn't kept across a restart, so until a full export check has run (or the first switch has compared the copies) every note, folder and comment file is checked, and a plain refresh waits for that check. If one still can't be written, the import waits (pending, with Git's paths kept in its marker) rather than take the stale file in over the database's value; the export check retries it every minute.
- **Switching back** (`files`, while the database records `database`). The export check brings the files up to date from the database first, notes, folders and comment files alike. A note the database deleted whose file is still there (the delete's write-through failed) is removed, and so are comments the database deleted on a note it has or had: the database keeps every note's versions, so it can tell a delete the files missed from work it never saw. Anything else the database doesn't have is left alone and logged. Only if every repair succeeded does the database record that the files serve; otherwise the database goes on serving and `store.detail` says why. The database's bulk operations stay answerable from the file store: their status, a retry of one the database applied (reported completed), and their IDs, which stay used. One the database only prepared has to be previewed again. Replay's receipts were in files throughout.
- **The database that served last.** While the database serves, a marker beside the library (`.slate/database-serves`, never committed) says so. The first switch writes it before the database records the switch, so a marker that can't be written leaves nothing switched; any later start that can't write it fails. If the files are asked to serve and the database can't be reached to bring them up to date (or no connection string is set at all), startup fails rather than serve files that may be missing its latest changes; once the database is back, switching back runs as above and removes the marker. Without the marker, an unreachable database just leaves the files serving. While the files serve after a switch back, a bulk operation ID is checked against the database's records, and the request fails (503) if it can't be reached, rather than treat the ID as unused.
- **Status.** `store` carries the startup export check's result from the start. A problem that stopped a check (an import still waiting, a file that couldn't be read) is cleared by the next check that runs; a refused switch is reported until the next start.
- **Unreadable files.** A file the export check can't read (one the library's own checks refuse) stops the check until it's fixed; the library is still served, and `store.detail` says what stopped it. Switching back is refused while that's so.

### Share links and notifications (step 10)

- **Where they're kept.** `NoteShareStore` and `NotificationStore` decide what each change does; where they're kept is behind `IShareFile` and `INotificationFile`. While the files serve, that's `shares.json` and `notifications.json` in the server state directory, as before. While the database serves, it's `shares` (one row a link, with its folder and whether subfolders count, migration 0006) and `notifications` (each notification's whole record in `payload`), and every change is written through to the files, so switching back loses nothing. A failed write to a file is counted, and the export check rewrites it.
- **The first switch** copies both files into the database (with any link a folder change closed whose closing only reached the side file), reads them back and requires a match, or the files go on serving.
- **Folder changes close their links in the same transaction.** While the database serves, a folder that's renamed, moved or deleted (alone or in a bulk operation) closes its share links in the change's own transaction. A change that fails closes nothing, and one that commits leaves no moment when an old link opens the folder's new place. Listeners hear once it commits. A link closed in the database stays closed, even when a write that read it earlier arrives later.
- **Time.** Share link times are kept to the microsecond, as the database keeps them.

### Git history (step 11)

- **What's copied.** Every version of a Markdown note that a commit saved (added or changed), read as that commit saved it, becomes a row in `item_versions` with `saved_by` `git`, the commit's time as `saved_at` and the commit in `git_commit` (migration 0007). Deleted notes' versions are copied too, so they can be recovered from the database. Files without an id, over the note size limit or with a NUL are left out, and a commit that saved a note unchanged isn't a version of its own.
- **Numbering.** Git's versions are numbered below the versions the database recorded itself (from zero down, for a note whose first database version is 1), oldest first, so a note's history reads in order whoever recorded it, and later saves carry on numbering as before. The database's first version is usually the text Git saved last (the copy took the note as Git had it); that one isn't copied twice.
- **When.** `GitHistoryImportService` runs it once the database is ready and the copy of the files has made the library's row, and `library.history_imported_at` records that it ran. It takes the copy's advisory lock, so no save numbers a version while it inserts. A note that already has rows from Git is left alone. At most 20,000 versions are copied, the newest; older ones stay in Git only, and the log says so.
- **Reading it.** History, restore and recovery still read Git; reading them from `item_versions` comes with phase 5, when Git goes.

### Follow-up list

Minor findings from review, left for later. From step 9 on, every pull request is reviewed in full again.
- **From #34 (bulk operations):**
  - A folder that moves can hold two entries whose names differ only in case on a case-sensitive volume; the move preflight doesn't check that they'd still be told apart at the new place.
  - Links (symlinks) under a moving folder are refused by the delete preflight but not looked at by the move preflight.
  - A regular file at the source path of a planned folder isn't named in the refusal; the change still fails safely.
  - The folder preflight walks every entry under the folder on disk, with no cap. A folder with a very large number of non-note files would make it slow.
- **From #35 (export check and comments):**
  - One unreadable Markdown file stops the export check until it's fixed (it's reported in `store.detail`, and the library is still served). Repairing everything else around such a file would be better.
- **From #36 (the switch):**
  - A comment change reads the thread set under the comment store's own lock and saves under the storage lock, so an import of outside changes that commits in between can be undone by the change. Hold one lock across the read and the save.
  - After a switch back, if the API restarts while the database is down, it serves the files without the lookup of the database's bulk operation IDs, since the marker is gone. Keep a separate marker until the database's operations are no longer needed.
  - While an import of outside changes waits (its marker set), the export check and switching back wait, but ordinary saves don't. A save of a note whose outside edit is still waiting writes over that edit (the database's revision is still current). Saves of notes with a waiting import should be refused.
  - If the database commits the first switch but the acknowledgement is lost, the switch is treated as refused: the marker is removed and the files serve while the database records that it does. Check the record again before serving the files.
  - The file store reads every note when the API starts, so a Markdown file it refuses (not UTF-8, say) stops startup whichever store serves. Slate only writes files it can read, so this needs an outside edit; letting the database serve regardless would be better.
  - Git records a fast-forward as done before the database import's marker is written; a crash between the two leaves the pulled change in the files and in Git, but not marked for import. The export check would then write the database's older note back over it (Git still has the pulled version).
- **From #38 (share links, notifications and Git history):**
  - If the Git history copy runs while the library has no Git repository (or no commit yet), it finds nothing and still records the copy as done, so the history is never copied later. It should only record a run that could read Git.
  - The folder-gone listeners that close a folder's links run after the folder change commits; if one throws, the request reports a failure for a change that was made.
  - The export check's rewrite of `shares.json` doesn't take the share store's lock, so a link created or closed during it can be missing from the file until the next check, and both writers use the same temporary file. The database is unaffected, and switching back rewrites the file from it first.

## New kinds (phase 4)

Spreadsheets, tables and image or file notes are notes whose Markdown holds the content, marked by `type` in the front matter. They aren't separate items with JSON `content`, which was the first plan. Keeping them as Markdown means the export, history, comments, sharing, search and backups all work for them unchanged, and the files on disk stay readable. The `content` column stays unused for now.

- **Spreadsheets and tables** (`type: sheet`): a ```` ```sheet ```` block whose body is CSV (RFC 4180) of the cells as entered. A formula starts with `=`. ```` ```sheet header ```` makes the first row the column names, which is what a table is. A note can hold more than one block, and any note can carry one.
  - The web app shows each top-level block as a grid: arrows move, typing or Enter edits, Enter or Tab commits, Escape cancels, Delete clears. There are buttons to add a row or a column and to download the CSV. An edit rewrites the block and saves the note like a ticked task. Shared pages show the grid read-only.
  - Formulas follow Excel: operators, `A1`, `$A$1` and `A1:B9` references, and the functions listed in [MCP_TOOLS.md](MCP_TOOLS.md#spreadsheets). A sheet holds at most 1,000 rows and 100 columns. Numbers show as Excel's General format does (15 significant digits).
  - Evaluation is bounded, the same way in both evaluators. A formula is at most 8,192 characters long, with brackets, functions and signs nested at most 100 deep, and a chain of references can run about 1,000 cells. One evaluation visits at most two million range cells in total; past that a formula reads `#ERROR!`. Text made with `&` or `CONCAT` is capped at 32,767 characters a value, as in Excel, and 8 million in all; past either cap it reads `#VALUE!`.
  - An edit made while the note is saving, or while an upload is under way, is held by the grid ("Not saved yet") and saved once the note can take it.
  - Left for later (from review of #37): a note with `\(x\)` style math shows its sheets read-only, since the math rewrite shifts the offsets an edit would use. The grid also draws every cell, so a sheet near the 1,000 by 100 limit is slow to edit; it should draw only the cells in view.
  - There are two evaluators: `Slate.Lib.Core/Sheets.cs` for MCP, and `slate.lib.web/src/lib/sheet/sheet.ts` for the grid. Both run the cases in `tests/fixtures/sheet-cases.json`, so they can't drift apart without a test failing.
  - Agents use `read_sheet`, `update_sheet_cells`, `append_sheet_rows` and `create_sheet`. Each edit checks the note's revision.
- **Image and file notes** (`type: image` when every file is an image, otherwise `type: file`): the files are uploaded as assets and the note links them, so images show inline and other files download. The explorer and the command palette create them (New image or file note), and agents use `create_file_note` and `attach_file` (base64, at most 8 MB a file). CSV, XLSX and PPTX uploads keep their type and extension.
- **Creating them:** the explorer's new-kind button and the command palette entries New spreadsheet, New table and New image or file note. `type:sheet`, `type:image` and `type:file` work in search.

## Migrations

- Migrations are embedded SQL files in `src/Slate.Lib.Api/Database/Migrations`, named `NNNN_name.sql` and numbered from 1 with no gaps.
- Each one runs in its own transaction and is recorded in `schema_migrations`.
- A Postgres advisory lock serializes migrations, so two API pods can't both apply one.
- If the database's schema is newer than the build, the API refuses to touch it (`Incompatible`). This stops an old image from running against a newer schema after a rollback.
- Never edit a migration that has shipped. Add a new one instead.

## Schema (migrations 0001 to 0007)

- **`items`** holds every library entry. `kind` is `note`, `image`, `file`, `table` or `sheet`. Other columns:
  - `path` is unique, ignoring case. `folder` is generated from `path`.
  - `title`, `body` and `front_matter` (JSON).
  - `content` (JSON) holds the structured data for non-note kinds.
  - `revision`, `created_at` and `updated_at`.
  - `search` is a generated full-text vector: the title has weight A, the body weight C. Postgres caps one at 1 MB, so for a note whose full vector would be larger, `slate_search_vector` (migration 0002) indexes the title and the first 100,000 characters of the body instead.
  - Indexes: full text (GIN), title trigrams for fuzzy matching, a tag index on `front_matter->'tags'`, and `updated_at`.
- **`item_versions`** keeps earlier revisions of an item, with who saved each (`saved_by`: `slate`, `mirror` or `git`; a version copied from Git keeps its commit in `git_commit`, migration 0007). Deleting the item keeps them (migration 0003), and the same goes for its comment threads and share links, so a recovered note gets them back. A note that comes back numbers its revisions on from the ones it kept.
- **`library.store`** says which store serves the library: `files` (the default; the database holds a checked copy) or `database` (after the cutover, with `cutover_at`). While it's `database`, the copy from the files refuses to run.
- **`folders`** holds folder paths, including empty folders. A check rejects leading, trailing or doubled slashes.
- **`comment_threads`** and **`comments`** hold review comments. A comment's author is a `user` or an `agent`. Migration 0005 adds each thread's and comment's `position` (their order in the note's comment file) and a linked note's `linked_title` and `linked_path`.
- **`shares`** holds share links. Only a hash of each token is stored. Since migration 0006 a link opens a note (`item_id`) or a folder (`folder`, with `include_subfolders`), and a closed link keeps `revoked_at`.
- **`notifications`**, **`devices`**, **`assets`** and **`item_assets`** move the remaining file-based state into the database.
- **`bulk_operations`** (migration 0004) holds each bulk operation the database store prepared: the preview, the plan applying it carries out, and whether it's `prepared` or `committed`.

## Running the database tests

The database tests need a real Postgres. Without one, they pass without doing anything.

```bash
export SLATE_TEST_POSTGRES="Host=127.0.0.1;Port=5432;Username=slate;Password=...;Database=postgres"
dotnet test tests/Slate.Lib.Tests --filter "FullyQualifiedName~DatabaseTests|FullyQualifiedName~MirrorTests|FullyQualifiedName~StoreContractTests"
```

Each test creates a database named `slate_test_<random>` and drops it afterwards. CI runs these tests in the `validate-postgres` job, against the same Postgres image the cluster uses.

## Backups and restores

The manifests are in `deploy/k3s`: `postgres.yaml` for the database, and `backup-cronjob.yaml` for the nightly backup and the monthly drill. The scripts are in `deploy/backup`. CI's `validate-backup` job builds the backup image and runs a real backup and restore drill against two throwaway Postgres servers. They start running once the host deploy script applies them.

Backups go to Slate's own restic repository, in the same off-site bucket as the other apps (one repository per app), so there's one place to look. The CronJob's snapshots use `--host slate`. Older snapshots from the host-level backup that ran before this job (tag `slate`, with the node as host) stay in the same repository. Retention doesn't touch them. To restore one, use `restic restore <id>` directly: its files sit under `/srv/slate/data`, so `scripts/restore-slate.sh` doesn't apply.

- **Nightly (02:17).** The job scales the API to 0 and backs up `/data` (library, assets, auth and state) with the tag `slate-files`. Then `pg_dump --format=custom` streams into restic as `/slate.dump` with the tag `slate-db`. restic uses `--stdin-from-command`, so a failed dump leaves no snapshot behind. Both snapshots of a night share a `run-<timestamp>` tag. If either half fails, the job forgets the half that succeeded, so only complete pairs remain. The API comes back up before the slow work: retention (7 daily, 4 weekly and 6 monthly snapshots for each tag), `restic prune` and `restic check`.
- **Monthly restore drill (03:41 on the 3rd).** The drill pod runs its own scratch Postgres as a sidecar. It picks the newest complete pair (the same `run-` tag on a `slate-files` and a `slate-db` snapshot) and checks that it's under 48 hours old. It restores `library.json` and `devices.json` from the file backup. It restores the database dump into the scratch server, then checks that `schema_migrations` has rows and that `items` has at least `DRILL_MIN_ITEMS` rows. That threshold is 0 until the cutover. Any failed check fails the Job. Production data is never touched.
- **Manual restore.**
  1. Scale the API to 0. To bring back the files and database from the same night, run `restic snapshots --host slate`, pick one `run-` tag, and use its two snapshot ids in place of `latest`: here, and in `scripts/restore-slate.sh`.
  2. Restore the latest dump into the library database. With `pipefail`, a failed `restic dump` fails the whole pipeline. `--single-transaction --exit-on-error` makes a failed restore roll back instead of leaving half the database restored:

     ```bash
     set -o pipefail
     restic dump --tag slate-db latest /slate.dump \
       | pg_restore --clean --if-exists --no-owner --single-transaction --exit-on-error --dbname "$DATABASE_URL" \
       && echo "restore ok"
     ```

     `$DATABASE_URL` is a libpq URI, such as `postgresql://slate@slate-postgres:5432/slate`. It must use the same user, host, port and database as the API's `Database__ConnectionString`. Don't paste the Npgsql string itself: its `Key=Value;` form isn't valid for `pg_restore` or `psql`. Let libpq read the password from `PGPASSWORD` or `~/.pgpass` rather than putting it in the URI. With `--no-owner`, restored objects belong to whichever role runs the restore. Restoring as a superuser would leave tables the API can't read.

     `pg_trgm` is a trusted extension, so the API's role creates and owns it when migration 0001 runs, and `--clean` can drop and recreate it. If an administrator installed it beforehand under another role, the drop fails and the restore rolls back. In that case, restore everything except the extension. Save the dump from `restic dump` as `slate.dump` first, because `-l` and `-L` need a file:

     ```bash
     set -euo pipefail
     pg_restore -l slate.dump | grep -v ' EXTENSION ' > restore.list
     grep -q ' TABLE ' restore.list   # stop if the list came out empty or truncated
     pg_restore -L restore.list --clean --if-exists --no-owner --single-transaction --exit-on-error --dbname "$DATABASE_URL" slate.dump \
       && echo "restore ok"
     ```

     Either way, go on only if it prints `restore ok`. Otherwise leave the API at 0 and investigate.
  3. Using the same libpq URI, check that the API's role can read the result. Both of these should succeed:
     - `psql "$DATABASE_URL" -c "select max(version) from schema_migrations"`
     - `psql "$DATABASE_URL" -c "select count(*) from items"`
  4. Scale the API back up.
  5. Check that `/v1/database` reports `Ready`.

Restic credentials come from the `slate-backup` secret, which points at Slate's repository in the off-site bucket. The database password comes from `slate-postgres`. Neither is stored in this repository; see `deploy/k3s/secrets.example.yaml`.
