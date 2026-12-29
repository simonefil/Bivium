using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;

namespace Bivium.Models
{
    /// <summary>Immutable metadata of the desktop sessions and internal clipboard</summary>
    public sealed record DesktopSessionsSnapshot
    {
        /// <summary>Creates a lightweight projection without editor content or renamer draft</summary>
        /// <param name="editorId">Identity of the editor session</param>
        /// <param name="editorTitle">Editor title</param>
        /// <param name="editorDirty">Document differing from the saved baseline</param>
        /// <param name="renamerId">Identity of the renamer session</param>
        /// <param name="clipboardPaths">Sources of the internal clipboard</param>
        /// <param name="clipboardIsCut">Cut mode</param>
        /// <param name="viewerId">Identity of the viewer session</param>
        /// <param name="viewerTitle">Name of the shown file</param>
        public DesktopSessionsSnapshot(Guid editorId = default, string editorTitle = "", bool editorDirty = false, Guid renamerId = default, IEnumerable<string> clipboardPaths = null, bool clipboardIsCut = false, Guid viewerId = default, string viewerTitle = "")
        {
            this.EditorId = editorId;
            this.EditorTitle = editorTitle ?? "";
            this.EditorDirty = editorDirty;
            this.RenamerId = renamerId;
            this.ClipboardPaths = CopyPaths(clipboardPaths);
            this.ClipboardIsCut = clipboardIsCut;
            this.ViewerId = viewerId;
            this.ViewerTitle = viewerTitle ?? "";
        }

        /// <summary>Editor identity, empty when closed</summary>
        public Guid EditorId { get; }
        /// <summary>Title derived from the server document</summary>
        public string EditorTitle { get; }
        /// <summary>Dirty state derived from the content and the baseline</summary>
        public bool EditorDirty { get; }
        /// <summary>Renamer identity, empty when closed</summary>
        public Guid RenamerId { get; }
        /// <summary>Clipboard paths, separate from the operating system clipboard</summary>
        public IReadOnlyList<string> ClipboardPaths { get; private init; }
        /// <summary>True for cut, false for copy</summary>
        public bool ClipboardIsCut { get; private init; }
        /// <summary>Viewer identity, empty when closed</summary>
        public Guid ViewerId { get; }
        /// <summary>Name of the file shown by the viewer</summary>
        public string ViewerTitle { get; }

        /// <summary>Reads the session owning a desktop window</summary>
        /// <param name="kind">Requested window</param>
        /// <returns>Session identity, empty when closed</returns>
        public Guid GetSessionId(DesktopWindowKind kind)
        {
            return kind switch
            {
                DesktopWindowKind.Editor => this.EditorId,
                DesktopWindowKind.Renamer => this.RenamerId,
                DesktopWindowKind.Viewer => this.ViewerId,
                _ => throw new ArgumentOutOfRangeException(nameof(kind))
            };
        }

        /// <summary>Replaces the clipboard, keeping every desktop session</summary>
        /// <param name="paths">Copy/cut sources, or null to empty it</param>
        /// <param name="isCut">Cut mode</param>
        /// <returns>Copy with only the clipboard changed</returns>
        public DesktopSessionsSnapshot WithClipboard(IEnumerable<string> paths, bool isCut) => this with { ClipboardPaths = CopyPaths(paths), ClipboardIsCut = isCut };

        /// <summary>Isolates the snapshot from the list of the caller</summary>
        /// <param name="paths">Source paths, or null</param>
        /// <returns>Read-only copy</returns>
        private static ReadOnlyCollection<string> CopyPaths(IEnumerable<string> paths) => new ReadOnlyCollection<string>(paths == null ? new List<string>() : new List<string>(paths));
    }

    /// <summary>Immutable document read only by the authorized adapter, not by the global snapshot</summary>
    public sealed record EditorSessionSnapshot(Guid Id, long Revision, string FilePath, string Content, string SavedContent, string ViewState, long SavedRevision = 0, string ModelEol = "")
    {
        /// <summary>Dirty computed against the baseline actually committed</summary>
        public bool IsDirty => !string.Equals(this.Content, this.SavedContent, StringComparison.Ordinal);
    }

    /// <summary>Immutable renamer draft; materialized JSON includes entries, stack, form and preview</summary>
    public sealed record RenamerSessionSnapshot(Guid Id, long Revision, string Draft);

    /// <summary>File shown by the viewer</summary>
    /// <param name="Id">Identity of the opening</param>
    /// <param name="Revision">Number of files changed since the opening</param>
    /// <param name="FilePath">Shown file</param>
    /// <param name="PanelIndex">Panel the file was opened from (0=left, 1=right)</param>
    /// <param name="Position">Position of the file among the viewable files, kept to continue from there if the file disappears</param>
    public sealed record ViewerSessionSnapshot(Guid Id, long Revision, string FilePath, int PanelIndex, int Position);

    /// <summary>Checkpoint received through Blazor's native JS interop streaming</summary>
    public sealed class EditorCheckpoint
    {
        /// <summary>Current text</summary>
        public string Content { get; set; } = "";
        /// <summary>Serialized Monaco viewstate</summary>
        public string ViewState { get; set; } = "";
        /// <summary>Journal delta in the same commit as the content and viewstate</summary>
        public EditorHistoryMutation[] HistoryMutations { get; set; }
        /// <summary>Number of units applied after the deltas</summary>
        public int HistoryCursor { get; set; }
    }

    /// <summary>Typed payload of the renamer draft, rebuilt without recomputing the preview</summary>
    public sealed class RenamerDraft
    {
        /// <summary>Original entries</summary>
        public List<FileSystemEntry> Entries { get; set; } = new List<FileSystemEntry>();
        /// <summary>Ordered stack of methods</summary>
        public List<RenameMethod> Methods { get; set; } = new List<RenameMethod>();
        /// <summary>Exact preview, including random results</summary>
        public List<RenamePreviewItem> Preview { get; set; } = new List<RenamePreviewItem>();
        /// <summary>Method being edited</summary>
        public RenameMethod EditingMethod { get; set; } = new RenameMethod();
        /// <summary>Selected type</summary>
        public RenameMethodType SelectedMethodType { get; set; }
        /// <summary>Parameter error</summary>
        public string ParamsError { get; set; } = "";
        /// <summary>Displayed state</summary>
        public string StatusText { get; set; } = "";
        /// <summary>Partial outcome already produced by the existing workflow</summary>
        public bool DidRename { get; set; }
    }
}
