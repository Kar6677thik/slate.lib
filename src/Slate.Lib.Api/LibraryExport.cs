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
    /// <paramref name="Holds"/> lists the notes the database has in it; any other note the files have there stops it.
    /// </summary>
    public sealed record MoveItem(string From, string To, Guid? Id, IReadOnlyCollection<Guid>? Holds = null) : FileChange;

    /// <summary>
    /// Deletes a note (<paramref name="Id"/>) or a folder (no id). A folder goes with everything in it only when the delete
    /// was confirmed as recursive; otherwise anything still in it stops the delete. As for a move, <paramref name="Holds"/>
    /// lists a folder's notes, and a note the files have there that the database puts elsewhere stops it.
    /// </summary>
    public sealed record DeleteItem(string Path, Guid? Id, bool Recursive, IReadOnlyCollection<Guid>? Holds = null) : FileChange;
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
                            else ExpectFolder(from, holds ?? []);
                            MovePhysical(paths.Resolve(from), paths.Resolve(to), id is null);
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
                                ExpectFolder(relative, holds ?? []);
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

    // Every note the files have in a folder must be one the database has there too; otherwise moving or deleting the
    // folder would take a note with it that the database keeps somewhere else.
    private void ExpectFolder(string relative, IReadOnlyCollection<Guid> holds)
    {
        var prefix = relative + "/";
        foreach (var (id, path) in notes)
            if (path.StartsWith(prefix, PathComparison) && !holds.Contains(id))
                throw new InvalidDataException($"The files hold a note at {path} that the database keeps elsewhere; the folder was left alone.");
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
            if (from is not null && CaseOnlyChange(paths.Resolve(from), destination)) return;
            EnsureAvailable(destination);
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
