namespace Slate.Lib.Api;

/// <summary>
/// One change to the Markdown files, made by the database store after it commits the same change (phase 3 of
/// docs/STORAGE.md), so Git, search and links follow the database.
/// </summary>
public abstract record FileChange
{
    /// <summary>Writes a note's exact source at its path, making any folders on the way.</summary>
    public sealed record WriteNote(string Path, string Source) : FileChange;

    /// <summary>Makes a folder (with its .gitkeep, so Git keeps it while it's empty).</summary>
    public sealed record AddFolder(string Path) : FileChange;

    /// <summary>Moves or renames a note or a folder, with everything in it.</summary>
    public sealed record MoveItem(string From, string To, bool IsDirectory) : FileChange;

    /// <summary>Deletes a note, or a folder with everything in it.</summary>
    public sealed record DeleteItem(string Path, bool IsDirectory) : FileChange;
}

public sealed partial class LibraryStore
{
    /// <summary>
    /// Makes changes the database store has already committed. The database has checked them, so they're applied as given;
    /// then the notes are reread, indexed and marked for Git as if this store had made them. If one fails partway, the
    /// notes are reread from disk anyway, so what this store serves matches the files, and the exception goes back to
    /// the database store.
    /// </summary>
    internal void Export(IReadOnlyList<FileChange> changes)
    {
        lock (gate)
        {
            var structural = false;
            var written = new List<string>();
            try
            {
                foreach (var change in changes)
                {
                    switch (change)
                    {
                        case FileChange.WriteNote(var relative, var source):
                            var full = paths.Resolve(relative);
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
                        case FileChange.MoveItem(var from, var to, var isDirectory):
                            structural = true;
                            MovePhysical(paths.Resolve(from), paths.Resolve(to), isDirectory);
                            break;
                        case FileChange.DeleteItem(var relative, var isDirectory):
                            structural = true;
                            var target = paths.Resolve(relative);
                            if (isDirectory) { if (Directory.Exists(target)) Directory.Delete(target, true); }
                            else if (File.Exists(target)) File.Delete(target);
                            break;
                    }
                }
            }
            catch
            {
                try { RebuildIndex(); StructuralChange(); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException) { }
                throw;
            }
            if (structural) { RebuildIndex(); StructuralChange(); return; }
            foreach (var relative in written)
            {
                Register(relative, ReadFile(relative));
                IndexNote(ReadPath(relative));
            }
            if (written.Count == 0) { git?.MarkPending(); Interlocked.Increment(ref mutationVersion); }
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
