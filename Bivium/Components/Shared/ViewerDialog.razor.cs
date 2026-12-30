using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using Bivium.Models;
using Bivium.Services;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Bivium.Components.Shared
{
    /// <summary>
    /// Modeless viewer for the images and videos of a folder
    /// </summary>
    public partial class ViewerDialog : DesktopWindowBase
    {
        #region Parameters

        /// <summary>Viewable files of the folder, in the order of the panel</summary>
        [Parameter]
        public IReadOnlyList<FileSystemEntry> Files { get; set; } = Array.Empty<FileSystemEntry>();

        /// <summary>Notifies that navigation has moved to another file</summary>
        [Parameter]
        public EventCallback<ViewerSessionSnapshot> OnNavigated { get; set; }

        /// <summary>Requests the download of a file</summary>
        [Parameter]
        public EventCallback<string> OnDownload { get; set; }

        #endregion

        #region Injected Services

        /// <summary>Finds the audio that the video element cannot play</summary>
        [Inject]
        private IAudioConversionService _audioConversionService { get; set; }

        #endregion

        #region Class Variables

        /// <summary>Authoritative session, null when closed</summary>
        private ViewerSessionSnapshot _session;

        /// <summary>JS module that owns the media element</summary>
        private IJSObjectReference _viewerModule;

        /// <summary>Position of the shown file in the folder, or -1 when it is not listed</summary>
        private int _index = -1;

        /// <summary>Session and listed file the disk state was read for</summary>
        private (Guid Id, long Revision, DateTime? LastModified, long? SizeBytes) _readState;

        /// <summary>Whether the shown file is on disk</summary>
        private bool _fileExists;

        /// <summary>Size of the shown file</summary>
        private long _fileSize;

        /// <summary>Content version of the shown file</summary>
        private long _fileVersion;

        /// <summary>Opening, file and version mounted in the browser, or null</summary>
        private (Guid Id, string FilePath, bool Exists, long Version, long Size)? _mounted;

        /// <summary>Whether the mounted media has been paused for a hidden window</summary>
        private bool _isPaused;

        /// <summary>Ends the loading of the mounted video when another file takes its place</summary>
        private CancellationTokenSource _loading;

        /// <summary>Audio converted by the server for the mounted video, or null when the video plays its own</summary>
        private ConvertedAudioTrack _audioTrack;

        #endregion

        #region Properties

        /// <inheritdoc />
        protected override DesktopWindowKind Kind => DesktopWindowKind.Viewer;

        /// <inheritdoc />
        protected override string Prefix => "viewer";

        /// <inheritdoc />
        protected override Guid SessionId => this._session?.Id ?? Guid.Empty;

        #endregion

        #region Public Methods

        /// <summary>
        /// Shows a file, replacing the one already open
        /// </summary>
        /// <param name="filePath">Full path to the file</param>
        /// <param name="panelIndex">Panel the file was opened from</param>
        /// <param name="position">Position among the viewable files of the folder</param>
        public void Show(string filePath, int panelIndex, int position)
        {
            if (this._isDisposed)
                return;
            try
            {
                this.ApplySession(this._workspaceService.OpenViewerSession(this.GetClientToken(), filePath, panelIndex, position));
                this.ApplyWorkspaceWindow();
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException || ex is ObjectDisposedException)
            {
                return;
            }
            this.StateHasChanged();
            _ = this.RestoreAsync();
        }

        /// <summary>Name of the shown file</summary>
        public override string GetTitle() => Path.GetFileName(this._session?.FilePath ?? "");

        /// <summary>Moves to the previous or next file, stopping at the ends of the folder</summary>
        /// <param name="delta">-1 for the previous file, 1 for the next one</param>
        [JSInvokable]
        public async Task OnViewerNavigate(int delta)
        {
            FileSystemEntry target = this._isDisposed || !this._isVisible ? null : this.GetNeighbor(delta);
            if (target == null || !this._workspaceService.TryNavigateViewer(this.GetClientToken(), this._session.Id, this._session.Revision, target.FullPath, this.GetNeighborPosition(delta)))
                return;
            this.ApplySession(this._workspaceService.GetViewerSession(this.GetClientToken()));
            this.StateHasChanged();
            await this.OnNavigated.InvokeAsync(this._session);
        }

        /// <summary>Finds the position from which the converted video really starts</summary>
        /// <param name="start">Requested position in seconds</param>
        /// <returns>Position in seconds</returns>
        [JSInvokable]
        public async Task<double> GetStreamStart(double start)
        {
            if (this._isDisposed || this._audioTrack == null || !double.IsFinite(start) || start <= 0)
                return 0;
            return await this._audioConversionService.GetStreamStartAsync(this._session.FilePath, this._audioTrack, start, this._loading.Token);
        }

        /// <summary>Closes the viewer on the Escape captured by the window</summary>
        [JSInvokable]
        public async Task OnViewerEscape()
        {
            if (!this._isDisposed && this._isVisible)
                await this.CloseAsync();
        }

        #endregion

        #region Private Methods

        /// <summary>Hydrates from the runtime and follows the changes of the folder</summary>
        protected override void OnParametersSet()
        {
            if (this._isDisposed)
                return;
            this.ApplySession(this._workspaceService.GetViewerSession(this.GetClientToken()));
            this.ApplyWorkspaceWindow();
        }

        /// <summary>Projects the session and reads the file again when it or its listed entry changes</summary>
        /// <param name="session">Authoritative session, or null</param>
        private void ApplySession(ViewerSessionSnapshot session)
        {
            if (session != null && this._session?.Id != session.Id)
                this._geometrySequence = 0;
            this._session = session;
            this._index = -1;
            if (session == null)
                return;

            for (int i = 0; i < this.Files.Count && this._index < 0; i++)
            {
                if (this.Files[i].FullPath == session.FilePath)
                    this._index = i;
            }
            FileSystemEntry listed = this._index >= 0 ? this.Files[this._index] : null;
            (Guid, long, DateTime?, long?) state = (session.Id, session.Revision, listed?.LastModified, listed?.SizeBytes);
            if (this._readState == state)
                return;
            this._readState = state;
            FileInfo file = new FileInfo(session.FilePath);
            this._fileExists = file.Exists;
            this._fileSize = file.Exists ? file.Length : 0;
            this._fileVersion = file.Exists ? file.LastWriteTimeUtc.Ticks : 0;
        }

        /// <summary>Computes the position next to the shown file; a file that disappeared leaves its place to the following one</summary>
        /// <param name="delta">-1 for the previous file, 1 for the next one</param>
        /// <returns>Position, possibly outside the folder</returns>
        private int GetNeighborPosition(int delta)
        {
            if (this._index >= 0)
                return this._index + delta;
            int position = Math.Min(this._session.Position, this.Files.Count);
            return delta > 0 ? position : position - 1;
        }

        /// <summary>Finds the file next to the shown one</summary>
        /// <param name="delta">-1 for the previous file, 1 for the next one</param>
        /// <returns>File, or null at the ends of the folder</returns>
        private FileSystemEntry GetNeighbor(int delta)
        {
            if (this._session == null)
                return null;
            int position = this.GetNeighborPosition(delta);
            return position >= 0 && position < this.Files.Count ? this.Files[position] : null;
        }

        /// <summary>Describes position in the folder and size of the file</summary>
        /// <returns>Status bar text</returns>
        private string GetStatusText()
        {
            string position = (this._index >= 0 ? (this._index + 1).ToString() : "–") + " / " + this.Files.Count;
            return this._fileExists ? position + " - " + ByteSizeFormatter.Format(this._fileSize) : position;
        }

        /// <summary>Downloads the shown file</summary>
        private Task DownloadAsync() => this.OnDownload.InvokeAsync(this._session.FilePath);

        /// <summary>Closes the session; the next render releases the media</summary>
        private async Task CloseAsync()
        {
            if (this._session != null && !this._workspaceService.TryCloseDesktopSession(this.GetClientToken(), this._session.Id, this._session.Revision, this.Kind))
                return;
            this._session = null;
            this.ResetLifecycle();
            await this.CancelActivationAsync();
            this.StateHasChanged();
            await this.OnStateChanged.InvokeAsync();
        }

        /// <summary>
        /// Registers window and keys, then aligns the media with the shown file
        /// </summary>
        /// <param name="firstRender">Indicates the first render of the component</param>
        protected override async Task OnAfterRenderAsync(bool firstRender)
        {
            try
            {
                if (this._isDisposed || !await this.RegisterWindowAsync())
                    return;
                if (!await this.RegisterKeysAsync(
                    new WindowKeyBinding("Escape", nameof(this.OnViewerEscape), WhileActive: true),
                    new WindowKeyBinding("ArrowLeft", nameof(this.OnViewerNavigate), new object[] { -1 }, true),
                    new WindowKeyBinding("ArrowRight", nameof(this.OnViewerNavigate), new object[] { 1 }, true)))
                    return;
                await this.SyncMediaAsync();
                await this.ActivatePendingAsync();
            }
            catch (Exception ex) when (ex is JSDisconnectedException || ex is OperationCanceledException || ex is ObjectDisposedException)
            {
            }
        }

        /// <summary>Mounts the shown file, pauses it while the window is hidden and releases it when closed</summary>
        private async Task SyncMediaAsync()
        {
            if (this._viewerModule == null)
            {
                if (!this._isVisible)
                    return;
                IJSObjectReference module = await this.JSRuntime.InvokeAsync<IJSObjectReference>("import", "./js/viewer.js");
                if (this._isDisposed || this._viewerModule != null)
                    await module.DisposeAsync();
                else
                    this._viewerModule = module;
                if (this._isDisposed)
                    return;
            }

            // The state is updated before each call: overlapping renders never send the same request twice
            if (this._session == null)
            {
                if (this._mounted == null)
                    return;
                this._mounted = null;
                this.CancelLoading();
                await this._viewerModule.InvokeVoidAsync("releaseMedia");
            }
            else if (!this._isVisible)
            {
                if (this._mounted == null || this._isPaused)
                    return;
                this._isPaused = true;
                await this._viewerModule.InvokeVoidAsync("pauseMedia");
            }
            else
            {
                this._isPaused = false;
                (Guid, string, bool, long, long) wanted = (this._session.Id, this._session.FilePath, this._fileExists, this._fileVersion, this._fileSize);
                if (this._mounted == wanted)
                    return;
                this._mounted = wanted;
                this.CancelLoading();
                string url = this._fileExists ? "/api/FileTransfer/view?path=" + Uri.EscapeDataString(this._session.FilePath) + "&v=" + this._fileVersion : null;
                if (url != null && ViewerMediaTypes.IsVideo(this._session.FilePath))
                {
                    this._loading = new CancellationTokenSource();
                    CancellationToken loadingToken = this._loading.Token;
                    await this._viewerModule.InvokeVoidAsync("releaseMedia");
                    _ = this.ShowVideoAsync(url, loadingToken);
                }
                else
                    await this._viewerModule.InvokeVoidAsync("showMedia", "viewer-stage", url, this.GetTitle(), false, this._dotNetRef);
            }
        }

        /// <summary>Shows a video after choosing whether the browser gets the original or one with the audio converted</summary>
        /// <param name="url">URL of the original</param>
        /// <param name="cancellationToken">Cancelled when another file takes its place</param>
        private async Task ShowVideoAsync(string url, CancellationToken cancellationToken)
        {
            try
            {
                string filePath = this._session.FilePath;
                ConvertedAudioTrack track = await this._audioConversionService.GetTrackAsync(filePath, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                this._audioTrack = track;
                object converted = track == null ? null : new
                {
                    url = "/api/FileTransfer/view-converted?path=" + Uri.EscapeDataString(filePath) + "&track=" + track.Index,
                    duration = track.Duration
                };
                await this._viewerModule.InvokeVoidAsync("showMedia", cancellationToken, "viewer-stage", url, Path.GetFileName(filePath), true, this._dotNetRef, converted);
                // The window may have been hidden in the meantime, when there was nothing to pause
                if (this._isPaused)
                    await this._viewerModule.InvokeVoidAsync("pauseMedia", cancellationToken);
            }
            catch (Exception ex) when (ex is JSDisconnectedException || ex is OperationCanceledException || ex is ObjectDisposedException)
            {
            }
        }

        /// <summary>Ends the loading of the file that leaves the stage</summary>
        private void CancelLoading()
        {
            this._loading?.Cancel();
            this._loading = null;
            this._audioTrack = null;
        }

        /// <summary>Confirms the final geometry; the file is already in the workspace</summary>
        /// <param name="cancellationToken">Attempt limit and lifecycle</param>
        /// <returns>True only for an acknowledged window and an unchanged session</returns>
        internal async Task<bool> FlushForHandoffAsync(CancellationToken cancellationToken)
        {
            if (this._isDisposed || this._restorePending)
                return false;
            if (this._session == null)
                return !this.IsOpen();
            Guid id = this._session.Id;
            if (!await this.FlushGeometryAsync(cancellationToken))
                return false;
            return !this._isDisposed && this._session?.Id == id && this._workspaceService.ValidatePublication(this.GetClientToken());
        }

        /// <summary>
        /// Stops playback and network load
        /// </summary>
        protected override Task ReleaseContentAsync()
        {
            this.CancelLoading();
            return ReleaseModuleAsync(this._viewerModule, "releaseMedia");
        }

        #endregion
    }
}
