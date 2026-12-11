using Slate.Lib.Core;

namespace Slate.Lib.Api;

/// <summary>
/// One change to the Markdown files, made by the database store after it commits the same change (phase 3 of
/// docs/STORAGE.md), so Git, search and links follow the database. A change that names a note carries its id, and is
/// refused (counted as a failed export, the file left alone) if the files hold a different note there.
/// </summary>
public abstract record FileChange
{
    /// <summary>Writes a note's exact source at its path, making any folders on the way.</summary>
    public sealed record WriteNote(Guid Id, string Path, string Source) : FileChange;

    /// <summary>Makes a folder (with its .gitkeep, so Git keeps it while it's empty).</summary>
    public sealed record AddFolder(string Path) : FileChange;

    /// <summary>
    /// Moves or renames a note (<paramref name="Id"/>) or a folder (no id) with everything in it. For a folder,
    /// <paramref name="Holds"/> maps each note the database has in it to its path inside the folder ("/sub/name.md"); a
    /// note file there that isn't one of them, or isn't where the database puts it, stops the move.
    /// </summary>
    public sealed record MoveItem(string From, string To, Guid? Id, IReadOnlyDictionary<Guid, string>? Holds = null) : FileChange;

    /// <summary>
    /// Deletes a note (<paramref name="Id"/>) or a folder (no id). A folder goes with everything in it only when the delete
    /// was confirmed as recursive; otherwise anything still in it stops the delete. As for a move, <paramref name="Holds"/>
    /// maps a folder's notes, and a note file there that the database doesn't have in it stops the delete.
    /// </summary>
    public sealed record DeleteItem(string Path, Guid? Id, bool Recursive, IReadOnlyDictionary<Guid, string>? Holds = null) : FileChange;
}

public sealed partial class LibraryStore
{
    /// <summary>
    /// Makes changes the database store has already committed, then rereads, indexes and marks them for Git as if this
    /// store had made them. If anything fails (including a file that holds a different note than the change expects), the
    /// notes are reread from disk, so what this store serves matches the files, and the exception goes back to the
    /// database store, which counts it. If that reread fails too, the index stays marked incomplete, so no snapshot is
    /// taken from it.
    /// </summary>
    internal void Export(IReadOnlyList<FileChange> changes)
    {
        lock (gate)
        {
            try
            {
                var structural = false;
                var written = new List<string>();
                foreach (var change in changes)
                {
                    switch (change)
                    {
                        case FileChange.WriteNote(var id, var relative, var source):
                            var full = paths.Resolve(relative);
                            if (File.Exists(full)) ExpectNote(relative, id);
                            // Nor a second copy: if the files still hold this note elsewhere (a delete or move that didn't
                            // reach them), writing it here would leave two files with one id, and no reread would succeed.
                            if (notes.TryGetValue(id, out var held) && !string.Equals(held, relative, PathComparison) && File.Exists(paths.Resolve(held)))
                                throw new InvalidDataException($"The files still hold this note at {held}; it wasn't written again at {relative}.");
                            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                            AtomicReplace(full, source);
                            written.Add(relative);
                            break;
                        case FileChange.AddFolder(var relative):
                            var folder = paths.Resolve(relative);
                            Directory.CreateDirectory(folder);
                            var marker = Path.Combine(folder, ".gitkeep");
                            if (!File.Exists(marker)) WriteNew(marker, "");
                            break;
                        case FileChange.MoveItem(var from, var to, var id, var holds):
                            structural = true;
                            if (id is { } moving) ExpectNote(from, moving);
                            else ExpectFolder(from, holds ?? new Dictionary<Guid, string>(), placement: true);
                            if (SameNameOtherCase(from, to)) MoveThroughTemp(paths.Resolve(from), paths.Resolve(to), id is null);
                            else MovePhysical(paths.Resolve(from), paths.Resolve(to), id is null);
                            // The notes moved are where the move put them now, so a write that follows (a rewritten link, an
                            // alias) isn't taken for a second copy. Where the volume ignores case, the old spelling of a
                            // case-only rename still finds the same file. The index is rebuilt afterwards either way.
                            if (id is { } moved) notes[moved] = to;
                            else
                                foreach (var (holding, inside) in holds ?? new Dictionary<Guid, string>())
                                    // Only a note whose file was in the folder moved with it; one held elsewhere (an earlier
                                    // failure) stays where the index has it.
                                    if (notes.TryGetValue(holding, out var was) && string.Equals(was, from + inside, PathComparison)) notes[holding] = to + inside;
                            break;
                        case FileChange.DeleteItem(var relative, var id, var recursive, var holds):
                            structural = true;
                            var target = paths.Resolve(relative);
                            if (id is { } deleting)
                            {
                                // Already gone is fine, but not a copy of the note left somewhere else by an earlier failure.
                                if (notes.TryGetValue(deleting, out var at) && !string.Equals(at, relative, PathComparison))
                                    throw new InvalidDataException($"The files hold this note at {at}, not {relative}.");
                                if (File.Exists(target)) { ExpectNote(relative, deleting); File.Delete(target); }
                            }
                            else if (Directory.Exists(target))
                            {
                                ExpectFolder(relative, holds ?? new Dictionary<Guid, string>(), placement: true);
                                if (!recursive) { var keep = Path.Combine(target, ".gitkeep"); if (File.Exists(keep)) File.Delete(keep); }
                                Directory.Delete(target, recursive);
                            }
                            break;
                    }
                }
                if (structural) { RebuildIndex(); StructuralChange(); return; }
                foreach (var relative in written)
                {
                    Register(relative, ReadFile(relative));
                    IndexNote(ReadPath(relative));
                }
                if (written.Count == 0) { git?.MarkPending(); Interlocked.Increment(ref mutationVersion); }
            }
            catch
            {
                try { RebuildIndex(); StructuralChange(); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException) { }
                throw;
            }
        }
    }

    // The file at a path must be the note a change expects there, never another one left by an earlier failed export.
    private void ExpectNote(string relative, Guid id)
    {
        var found = NoteDocument.Parse(ReadFile(relative), relative, allowMissingId: true).Id;
        if (found != id) throw new InvalidDataException($"The file at {relative} holds a different note; it was left alone.");
    }

    // Every note file in a folder must be one the database has there too (with placement, at the same place inside it);
    // otherwise moving or deleting the folder would carry off a note the database keeps somewhere else. The files on
    // disk are read, not this store's index, which can be behind them. Returns how many note files it found.
    private int ExpectFolder(string relative, IReadOnlyDictionary<Guid, string> holds, bool placement)
    {
        var folder = paths.Resolve(relative);
        if (!Directory.Exists(folder)) return 0;
        var count = 0;
        foreach (var file in NoteFiles(folder))
        {
            count++;
            var path = Path.GetRelativePath(paths.Root, file).Replace('\\', '/');
            var inside = path[relative.Length..];
            Guid? id;
            try { id = NoteDocument.Parse(ReadFile(path), path, allowMissingId: true).Id; }
            catch (InvalidDataException) { id = null; }
            if (id is not { } found || !holds.TryGetValue(found, out var expected) || (placement && !string.Equals(expected, inside, PathComparison)))
                throw new InvalidDataException($"The files hold a note at {path} that the database doesn't have there; the folder was left alone.");
        }
        return count;
    }

    // The note files under a folder as the library sees them: extensions matched ignoring case as Discover does (*.md
    // alone misses B.MD on Linux), hidden entries never part of it and never entered, and links never followed, so a
    // link loop can't trap the walk.
    private static IEnumerable<string> NoteFiles(string directory)
    {
        foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos())
        {
            if (entry.Name.StartsWith('.') || entry.LinkTarget is not null) continue;
            if (entry is DirectoryInfo folder) { foreach (var file in NoteFiles(folder.FullName)) yield return file; }
            else if (entry.Extension.Equals(".md", StringComparison.OrdinalIgnoreCase)) yield return entry.FullName;
        }
    }

    /// <summary>
    /// Refuses a move, rename or copy whose destination is taken on disk, even if the database has nothing there (a file it
    /// doesn't know about), as the file store does: checked before anything changes, so folder links aren't closed for a
    /// change the files can't take.
    /// </summary>
    internal void EnsureFreeOnDisk(string? from, string to)
    {
        lock (gate)
        {
            var destination = paths.Resolve(to);
            // What's moved, and the folder it goes into, must be on disk too, or the files couldn't follow.
            if (from is not null && !Directory.Exists(paths.Resolve(from)) && !File.Exists(paths.Resolve(from))) throw new FileNotFoundException();
            if (!Directory.Exists(Path.GetDirectoryName(destination))) throw new DirectoryNotFoundException();
            if (from is not null && SameNameOtherCase(from, to))
            {
                // The item keeps its own name, but on a volume that minds case another entry may hold the new one.
                var own = Path.GetFileName(paths.Resolve(from));
                var name = Path.GetFileName(destination);
                if (Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(destination)!).Select(Path.GetFileName)
                    .Any(entry => entry!.Equals(name, StringComparison.OrdinalIgnoreCase) && entry != own))
                    throw new LibraryConflictException("The destination already exists.");
                return;
            }
            EnsureAvailable(destination);
        }
    }

    /// <summary>
    /// Refuses to let a bulk delete take a folder holding anything but the notes the database put there and .gitkeep
    /// markers: another file, a hidden file or folder, a link, or a note the database doesn't hold. Those were never shown
    /// to whoever reviewed the delete, Git doesn't keep the other files, and the file store refuses them too.
    /// </summary>
    internal void EnsureDeletable(string relative, IReadOnlyDictionary<Guid, string> holds)
    {
        lock (gate)
        {
            var full = paths.Resolve(relative);
            if (!Directory.Exists(full)) return;
            var pending = new Stack<string>([full]);
            while (pending.TryPop(out var folder))
                foreach (var entry in Directory.EnumerateFileSystemEntries(folder))
                {
                    LibraryPaths.RejectLink(entry);
                    var name = Path.GetFileName(entry);
                    if (Directory.Exists(entry))
                    {
                        if (name.StartsWith('.')) throw new LibraryConflictException("This folder contains hidden content; review it outside Slate.");
                        pending.Push(entry);
                    }
                    else if (name != ".gitkeep" && (name.StartsWith('.') || !name.EndsWith(".md", StringComparison.OrdinalIgnoreCase)))
                        throw new LibraryConflictException("This folder contains unsupported files; review them outside Slate.");
                }
            EnsureFolderHolds(relative, holds);
        }
    }

    /// <summary>
    /// Refuses to let a folder go or move (before any listener hears of it) unless every note file in it on disk is one the
    /// database holds there, at the same place: the export would refuse it after the change committed otherwise.
    /// </summary>
    internal void EnsureFolderHolds(string relative, IReadOnlyDictionary<Guid, string> holds)
    {
        lock (gate)
        {
            try { ExpectFolder(relative, holds, placement: true); }
            catch (InvalidDataException exception) { throw new LibraryConflictException(exception.Message); }
        }
    }

    /// <summary>
    /// Refuses a folder move (before any listener hears of it) unless the folder on disk holds exactly the notes the
    /// database has there, each at its place, none missing, and everything the library reads in it (any other file it
    /// carries along included) is still a path the library accepts at its new place, such as within the length limit.
    /// </summary>
    internal void EnsureFolderMovable(string from, string to, IReadOnlyDictionary<Guid, string> holds)
    {
        lock (gate)
        {
            var full = paths.Resolve(from);
            if (!Directory.Exists(full)) return;
            int found;
            try { found = ExpectFolder(from, holds, placement: true); }
            catch (InvalidDataException exception) { throw new LibraryConflictException(exception.Message); }
            // A note the files lack would be left behind for good: the move carries only what's on disk.
            if (found != holds.Count) throw new LibraryConflictException("The files are missing a note the database has in this folder; the folder was left alone.");
            foreach (var entry in VisibleEntries(full)) paths.Resolve(to + "/" + Path.GetRelativePath(full, entry).Replace('\\', '/'));
        }
    }

    // What the library reads under a folder, as Discover walks it: hidden entries skipped and links never entered.
    private static IEnumerable<string> VisibleEntries(string directory)
    {
        foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos())
        {
            if (entry.Name.StartsWith('.') || entry.LinkTarget is not null) continue;
            yield return entry.FullName;
            if (entry is DirectoryInfo folder) foreach (var inner in VisibleEntries(folder.FullName)) yield return inner;
        }
    }

    /// <summary>Whether a folder on disk holds anything but its .gitkeep, such as a file the database doesn't know about.</summary>
    internal bool HoldsAnything(string relative)
    {
        lock (gate)
        {
            var full = paths.Resolve(relative);
            return Directory.Exists(full) && Directory.EnumerateFileSystemEntries(full).Any(entry => Path.GetFileName(entry) != ".gitkeep");
        }
    }

    /// <summary>Tells folder listeners (share links) that a folder is about to go, as this store's own changes do.</summary>
    internal void AnnounceFolderGone(string relative)
    {
        lock (gate) FolderGone(relative);
    }

    /// <summary>Commits pending edits to Git, as a delete does first, so what's deleted can be recovered from history.</summary>
    internal void FlushHistory() => git?.FlushAsync(this).GetAwaiter().GetResult();
}
