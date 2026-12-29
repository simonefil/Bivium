using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using Bivium.Models;
using Bivium.Services;
using System;
using System.Threading;
using System.Threading.Tasks;
using System.IO;
using System.Text.Json;

namespace Bivium.Components.Shared
{
    /// <summary>
    /// Floating editor window with Monaco Editor for editing text files
    /// </summary>
    public partial class EditorDialog : DesktopWindowBase
    {
        #region Injected Services

        /// <summary>
        /// File operation service for saving editor content
        /// </summary>
        [Inject]
        private IFileOperationService _fileOperationService { get; set; }

        /// <summary>Current Radzen theme from which the Monaco theme derives</summary>
        [Inject]
        private Radzen.ThemeService _themeService { get; set; }

        /// <summary>Notifications for save errors</summary>
        [Inject]
        private Radzen.NotificationService _notificationService { get; set; }

        #endregion

        #region Parameters

        /// <summary>
        /// Callback when the editor is closed (true if the file was saved at least once in the session)
        /// </summary>
        [Parameter]
        public EventCallback<bool> OnClose { get; set; }

        #endregion

        #region Class Variables

        /// <summary>Initial content consumed once after the render</summary>
        private string _pendingContent;

        /// <summary>Open generation used to discard stale initializations</summary>
        private long _openGeneration;

        /// <summary>Prevents concurrent initializations during AMD loading</summary>
        private bool _renderInteropPending;

        /// <summary>
        /// Full path of the file being edited
        /// </summary>
        private string _filePath = "";

        /// <summary>
        /// Display name of the file being edited
        /// </summary>
        private string _fileName = "";

        /// <summary>
        /// Whether the editor content has unsaved changes
        /// </summary>
        private bool _isDirty = false;

        /// <summary>
        /// JS module reference for editor interop
        /// </summary>
        private IJSObjectReference _jsModule = null;

        /// <summary>
        /// Whether the JS editor has been initialized
        /// </summary>
        private bool _jsInitialized = false;

        /// <summary>Save in progress: prevents concurrent writes and blocks the handoff drain</summary>
        private bool _isSaving;

        /// <summary>Transient guard: a save in progress is not cleared by the attempt</summary>
        internal bool HasNonTransferableWork => this._isSaving;

        /// <summary>
        /// Status bar text (file size, encoding info)
        /// </summary>
        private string _statusText = "";

        /// <summary>Server session, separate from the Monaco objects owned by the adapter</summary>
        private EditorSessionSnapshot _session;

        /// <summary>View state to apply once to the new Monaco model</summary>
        private string _pendingViewState;
        /// <summary>History of the hydrated revision, consumed only at the Monaco mount</summary>
        private EditorHistorySnapshot _pendingHistory;

        /// <summary>Lease owning the Monaco publisher of this mount</summary>
        private long _adapterLeaseGeneration;

        /// <summary>Release of the local model when the server closes or resets the session</summary>
        private bool _releaseEditorPending;

        #endregion

        #region Properties

        /// <inheritdoc />
        protected override DesktopWindowKind Kind => DesktopWindowKind.Editor;

        /// <inheritdoc />
        protected override string Prefix => "editor";

        /// <inheritdoc />
        protected override Guid SessionId => this._session?.Id ?? Guid.Empty;

        #endregion

        #region Public Methods

        /// <summary>
        /// Shows the editor window with the specified file content
        /// </summary>
        /// <param name="filePath">Full path to the file</param>
        /// <param name="content">Text content to load into the editor</param>
        public void Show(string filePath, string content)
        {
            if (this._isDisposed || this.IsOpen())
                return;
            try
            {
                EditorSessionSnapshot session = this._workspaceService.OpenEditorSession(this.GetClientToken(), filePath, content);
                this.ApplySession(session);
                this.ApplyWorkspaceWindow();
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException || ex is ObjectDisposedException)
            {
                return;
            }
            this.StateHasChanged();
            _ = this.RestoreAsync();
        }

        /// <summary>
        /// Hides the editor window and disposes the Monaco instance
        /// </summary>
        private void Hide()
        {
            if (this._session != null && !this._workspaceService.TryCloseDesktopSession(this.GetClientToken(), this._session.Id, this._session.Revision, this.Kind))
                return;
            this._session = null;
            this.ResetLifecycle();
            this._pendingContent = null;
            this._openGeneration++;
            this._isDirty = false;
            _ = this.CancelActivationAsync();

            // Dispose the Monaco editor instance
            if (this._jsModule != null)
            {
                _ = this._jsModule.InvokeVoidAsync("disposeEditor");
                this._jsInitialized = false;
            }

            this.StateHasChanged();
            _ = this.OnStateChanged.InvokeAsync();
        }

        /// <summary>Current title with unsaved changes indicator</summary>
        public override string GetTitle() => "Edit: " + this._fileName + (this._isDirty ? " *" : "");

        #endregion

        #region Private Methods

        /// <summary>Follows Radzen theme changes to update Monaco</summary>
        protected override void OnInitialized()
        {
            base.OnInitialized();
            this._themeService.ThemeChanged += this.HandleThemeChanged;
        }

        /// <summary>Hydrates from the runtime without re-reading the file or clearing dirty</summary>
        protected override void OnParametersSet()
        {
            if (this._isDisposed)
                return;
            EditorSessionSnapshot session = this._workspaceService.GetEditorSession(this.GetClientToken());
            if (session == null)
            {
                if (this._session != null)
                    this._releaseEditorPending = true;
                this._session = null;
                this._isVisible = false;
                this._isMinimized = false;
                this._pendingContent = null;
                this._pendingViewState = null;
                this._openGeneration++;
                return;
            }
            this.ApplySession(session);
            this.ApplyWorkspaceWindow();
        }

        /// <summary>Rebuilds the adapter only when the document identity changes</summary>
        /// <param name="session">Authoritative document</param>
        private void ApplySession(EditorSessionSnapshot session)
        {
            if (this._session?.Id != session.Id || this._adapterLeaseGeneration != this.LeaseGeneration)
            {
                this._adapterLeaseGeneration = this.LeaseGeneration;
                this._geometrySequence = 0;
                this._releaseEditorPending = false;
                this._openGeneration++;
                this._lifecycleRevision++;
                this._pendingContent = session.Content;
                this._pendingViewState = session.ViewState;
                this._pendingHistory = this._workspaceService.GetEditorHistory(this.GetClientToken(), session.Id, session.Revision);
                this._jsInitialized = false;
                this._filePath = session.FilePath;
                this._fileName = System.IO.Path.GetFileName(session.FilePath);
            }
            this._session = session;
            this._isDirty = session.IsDirty;
            this._statusText = ByteSizeFormatter.Format(session.Content.Length) + (session.IsDirty ? " - Modified" : " - Saved");
        }

        /// <summary>Accepts the JS checkpoint only on the previous confirmed revision</summary>
        /// <param name="sessionId">Identity captured from the Monaco instance</param>
        /// <param name="revision">Revision of the previous checkpoint</param>
        /// <param name="leaseGeneration">Generation captured by the JS publisher</param>
        /// <param name="checkpointStream">Checkpoint transferred outside the ordinary SignalR message</param>
        /// <returns>New revision, or -1 to stop the revoked or stale publisher</returns>
        [JSInvokable("OnEditorCheckpoint")]
        public async Task<long> OnEditorCheckpointAsync(string sessionId, long revision, long leaseGeneration, IJSStreamReference checkpointStream)
        {
            await using (checkpointStream)
            {
                WorkspaceClientToken token = new WorkspaceClientToken(this.AttachmentId, leaseGeneration);
                if (this._isDisposed || leaseGeneration != this.LeaseGeneration || this._session == null || !Guid.TryParse(sessionId, out Guid id) || id != this._session.Id || !this._workspaceService.ValidatePublication(token))
                    return -1;
                CancellationToken cancellationToken = this._workspaceService.GetRevocationToken(token);
                await using Stream stream = await checkpointStream.OpenReadStreamAsync(checkpointStream.Length, cancellationToken);
                EditorCheckpoint checkpoint = await JsonSerializer.DeserializeAsync<EditorCheckpoint>(stream, cancellationToken: cancellationToken);
                if (this._isDisposed || checkpoint == null || !this._workspaceService.TryUpdateEditorDraft(token, id, revision, checkpoint, out EditorSessionSnapshot session))
                    return -1;
                this.ApplySession(session);
                this.StateHasChanged();
                return session.Revision;
            }
        }

        /// <summary>Streaming handshake of the base, before enabling input and the journal publisher</summary>
        /// <param name="sessionId">Captured document</param>
        /// <param name="revision">Hydrated revision</param>
        /// <param name="generation">Captured lease</param>
        /// <param name="eol">Public EOL of the model</param>
        /// <param name="contentStream">getValue without the limits of the ordinary SignalR message</param>
        /// <returns>Agreed revision, or -1</returns>
        [JSInvokable("OnEditorModelInitialized")]
        public async Task<long> OnEditorModelInitializedAsync(string sessionId, long revision, long generation, string eol, IJSStreamReference contentStream)
        {
            await using (contentStream)
            {
                WorkspaceClientToken token = new WorkspaceClientToken(this.AttachmentId, generation);
                if (this._isDisposed || generation != this.LeaseGeneration || !Guid.TryParse(sessionId, out Guid id) || this._session?.Id != id || !this._workspaceService.ValidatePublication(token))
                    return -1;
                CancellationToken cancellationToken = this._workspaceService.GetRevocationToken(token);
                await using Stream stream = await contentStream.OpenReadStreamAsync(contentStream.Length, cancellationToken);
                string content = await JsonSerializer.DeserializeAsync<string>(stream, cancellationToken: cancellationToken);
                if (this._isDisposed || generation != this.LeaseGeneration || this._session?.Id != id)
                    return -1;
                EditorSessionSnapshot session = this._workspaceService.InitializeEditorModel(token, id, revision, content, eol);
                if (session == null)
                    return -1;
                this.ApplySession(session);
                return session.Revision;
            }
        }

        /// <summary>
        /// Initializes Monaco once and applies the activation after the render
        /// </summary>
        /// <param name="firstRender">Indicates the first render of the component</param>
        protected override async Task OnAfterRenderAsync(bool firstRender)
        {
            if (this._isDisposed || this._renderInteropPending)
                return;
            long generation = this._openGeneration;
            this._renderInteropPending = true;
            try
            {
                if (this._releaseEditorPending && this._jsModule != null)
                {
                    this._releaseEditorPending = false;
                    this._jsInitialized = false;
                    await this._jsModule.InvokeVoidAsync("disposeEditor");
                }
                if (!await this.RegisterWindowAsync() || !this.IsOpen() || generation != this._openGeneration)
                    return;
                if (this._jsModule == null)
                    this._jsModule = await this.JSRuntime.InvokeAsync<IJSObjectReference>("import", "./js/editor.js");
                if (this._isDisposed || !this.IsOpen() || generation != this._openGeneration)
                    return;

                if (this._pendingContent != null)
                {
                    string content = this._pendingContent;
                    this._pendingContent = null;
                    string extension = System.IO.Path.GetExtension(this._filePath).ToLowerInvariant();
                    string language = await this._jsModule.InvokeAsync<string>("getLanguageFromExtension", extension);
                    await this._jsModule.InvokeVoidAsync("setSaveCallback", this._dotNetRef);
                    await this._jsModule.InvokeVoidAsync("setEditorTheme", this.GetMonacoTheme());
                    if (this._isDisposed || generation != this._openGeneration)
                        return;
                    if (this._pendingHistory == null)
                        return;
                    bool initialized = await this._jsModule.InvokeAsync<bool>("initEditor", "monaco-container", content, language, this._session.Id.ToString(), this._session.Revision, this._pendingViewState, this.LeaseGeneration, this._pendingHistory, this._session.ModelEol);
                    if (this._isDisposed || generation != this._openGeneration)
                        return;
                    this._jsInitialized = initialized;
                    this._pendingViewState = null;
                    this._pendingHistory = null;
                    if (initialized && this._isVisible)
                        await this._jsModule.InvokeVoidAsync("layoutEditor");
                }

                long activation = await this.ActivatePendingAsync();
                if (activation > 0)
                    await this._jsModule.InvokeVoidAsync("layoutEditor", activation);
            }
            catch (Exception ex) when (ex is JSDisconnectedException || ex is OperationCanceledException || ex is ObjectDisposedException)
            {
            }
            finally
            {
                this._renderInteropPending = false;
                if (!this._isDisposed && this.IsOpen() && (this._pendingContent != null || this._pendingActivation > 0))
                    this.StateHasChanged();
            }
        }

        /// <summary>
        /// Receives the Ctrl+S save request from JavaScript
        /// </summary>
        [JSInvokable("OnEditorSave")]
        public async System.Threading.Tasks.Task OnEditorSaveAsync()
        {
            await this.InvokeAsync(this.HandleSaveAsync);
        }

        /// <summary>
        /// Retrieves Monaco content and saves it with lease-authorized commit; a save in progress ignores new requests
        /// </summary>
        private async System.Threading.Tasks.Task HandleSaveAsync()
        {
            await this.SaveAsync();
        }

        /// <summary>Saves one at a time and reports the outcome</summary>
        /// <returns>True only when the file was written and committed</returns>
        private async Task<bool> SaveAsync()
        {
            if (this._isSaving)
                return false;
            this._isSaving = true;
            this.StateHasChanged();
            try
            {
                return await this.HandleSaveCoreAsync();
            }
            finally
            {
                this._isSaving = false;
                if (!this._isDisposed)
                    this.StateHasChanged();
            }
        }

        /// <summary>Saves only the document captured before the flush, preserving the generation guards</summary>
        /// <returns>True only for the committed save</returns>
        private async Task<bool> HandleSaveCoreAsync()
        {
            if (this._isDisposed || this._session == null || this._jsModule == null || !this._jsInitialized)
                return false;

            long generation = this._openGeneration;
            Guid sessionId = this._session.Id;

            WorkspaceClientToken token = new WorkspaceClientToken(this.AttachmentId, this.LeaseGeneration);
            if (!this._workspaceService.ValidateMutation(token))
            {
                this._notificationService.Notify(Radzen.NotificationSeverity.Warning, "Save rejected", "This browser no longer controls the workspace.", 8000);
                return false;
            }

            // The flush may suspend the adapter while the document is closed and reopened
            if (!await this._jsModule.InvokeAsync<bool>("flushEditorCheckpoint"))
                return false;
            if (this._isDisposed || generation != this._openGeneration || this._session?.Id != sessionId)
                return false;
            EditorSessionSnapshot savingSession = this._workspaceService.GetEditorSession(token);
            if (savingSession == null || savingSession.Id != sessionId)
                return false;
            string content = savingSession.Content;

            CancellationToken revocationToken = this._workspaceService.GetRevocationToken(token);
            if (revocationToken.IsCancellationRequested || this._isDisposed || generation != this._openGeneration || this._session?.Id != sessionId)
                return false;

            // Keep the editor dirty when the write or final commit fails
            FileOperationResult result = await this._fileOperationService.WriteFileTextAsync(savingSession.FilePath, content, mutation => this._workspaceService.TryCommitEditorSave(token, sessionId, savingSession.Revision, content, mutation), revocationToken);
            if (this._isDisposed || !this.IsOpen() || generation != this._openGeneration || this._session?.Id != sessionId)
                return false;
            if (!result.Success)
            {
                this._notificationService.Notify(Radzen.NotificationSeverity.Error, "Save failed", result.ErrorMessage, 10000);
                this._isDirty = this._workspaceService.GetEditorSession(token)?.IsDirty ?? this._isDirty;
                await this.OnStateChanged.InvokeAsync();
                return false;
            }

            // Update state only after the final file commit
            EditorSessionSnapshot savedSession = this._workspaceService.GetEditorSession(token);
            if (savedSession != null && savedSession.Id == savingSession.Id)
                this.ApplySession(savedSession);
            await this.OnStateChanged.InvokeAsync();
            return true;
        }

        /// <summary>
        /// Handles the close button click: with unsaved changes asks Save, Discard or Cancel through a workspace workflow
        /// </summary>
        private async System.Threading.Tasks.Task HandleClose()
        {
            if (this._isSaving || this._session == null)
                return;
            if (this._jsInitialized && this._jsModule != null && !await this._jsModule.InvokeAsync<bool>("flushEditorCheckpoint"))
                return;
            WorkspaceClientToken token = this.GetClientToken();
            EditorSessionSnapshot session = this._workspaceService.GetEditorSession(token);
            if (session == null || session.Id != this._session?.Id)
                return;
            if (!session.IsDirty)
            {
                await this.CloseSessionAsync();
                return;
            }
            try
            {
                this._workspaceService.BeginConfirmationWorkflow(token, WorkspaceWorkflowKind.EditorClose, "Unsaved changes", "Save changes to " + this._fileName + " before closing?");
            }
            catch (Exception ex) when (ex is InvalidOperationException || ex is UnauthorizedAccessException || ex is ObjectDisposedException)
            {
                this._notificationService.Notify(Radzen.NotificationSeverity.Warning, "Editor not closed", "Finish the active workflow, then close the editor again.", 8000);
            }
        }

        /// <summary>Executes the choice consumed by the close question: save and close, or discard and close</summary>
        /// <param name="save">True to save before closing</param>
        /// <returns>Completion of the close; a failed save leaves the editor open</returns>
        internal async Task CompleteCloseAsync(bool save)
        {
            if (this._isDisposed || this._session == null)
                return;
            if (save && !await this.SaveAsync())
                return;
            await this.CloseSessionAsync();
        }

        /// <summary>Closes the session and notifies whether at least one save was performed in the session</summary>
        private async Task CloseSessionAsync()
        {
            bool saved = this._session?.SavedRevision > 0;
            this.Hide();
            if (this._session != null)
                return;
            await this.OnClose.InvokeAsync(saved);
        }

        /// <summary>Applies to Monaco the theme derived from the current Radzen theme</summary>
        private void HandleThemeChanged()
        {
            _ = this.InvokeAsync(async () =>
            {
                if (this._isDisposed || this._jsModule == null)
                    return;
                try
                {
                    await this._jsModule.InvokeVoidAsync("setEditorTheme", this.GetMonacoTheme());
                }
                catch (Exception ex) when (ex is JSDisconnectedException || ex is OperationCanceledException || ex is ObjectDisposedException)
                {
                }
            });
        }

        /// <summary>Monaco theme consistent with the Radzen theme: light, dark or WCAG high contrast</summary>
        /// <returns>Monaco theme identifier</returns>
        private string GetMonacoTheme()
        {
            string theme = this._themeService.Theme ?? RadzenThemeCatalog.DEFAULT_THEME;
            bool dark = theme == "dark" || theme.EndsWith("-dark", StringComparison.Ordinal);
            if (this._themeService.Wcag == true)
                return dark ? "hc-black" : "hc-light";
            return dark ? "vs-dark" : "vs";
        }

        #endregion

        /// <summary>Drains checkpoint and geometry without saving the file or rebuilding Monaco</summary>
        /// <param name="cancellationToken">Attempt limit and lifecycle</param>
        /// <returns>True only for confirmed publishers and an unchanged session</returns>
        internal async Task<bool> FlushForHandoffAsync(CancellationToken cancellationToken)
        {
            if (this._isDisposed || this._isSaving || this._restorePending || this._renderInteropPending)
                return false;
            if (this._session == null)
                return !this.IsOpen();
            Guid id = this._session.Id;
            long generation = this._openGeneration;
            if (this._jsModule == null || !this._jsInitialized)
                return false;
            if (!await this._jsModule.InvokeAsync<bool>("flushEditorCheckpoint", cancellationToken))
                return false;
            if (!await this.FlushGeometryAsync(cancellationToken))
                return false;
            return !this._isDisposed && !this._isSaving && generation == this._openGeneration && this._session?.Id == id && this._workspaceService.ValidatePublication(this.GetClientToken());
        }

        /// <summary>
        /// Releases the theme subscription and the Monaco editor
        /// </summary>
        protected override Task ReleaseContentAsync()
        {
            this._themeService.ThemeChanged -= this.HandleThemeChanged;
            return ReleaseModuleAsync(this._jsModule, "disposeEditor");
        }
    }
}
