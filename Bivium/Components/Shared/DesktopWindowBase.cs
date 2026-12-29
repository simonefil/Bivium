using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using Bivium.Models;
using Bivium.Services;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace Bivium.Components.Shared
{
    /// <summary>
    /// Lifecycle, activation and geometry shared by the modeless windows backed by a desktop session
    /// </summary>
    public abstract class DesktopWindowBase : ComponentBase, IAsyncDisposable
    {
        #region Injected Services

        /// <summary>Browser interop</summary>
        [Inject]
        protected IJSRuntime JSRuntime { get; set; }

        /// <summary>
        /// Workspace lease authority
        /// </summary>
        [Inject]
        protected BiviumWorkspaceService _workspaceService { get; set; }

        #endregion

        #region Parameters

        /// <summary>Visual state received from the JS stacking</summary>
        [Parameter]
        public bool IsActive { get; set; }

        /// <summary>Notifies window lifecycle and title</summary>
        [Parameter]
        public EventCallback OnStateChanged { get; set; }

        /// <summary>Browser attachment of the current mount</summary>
        [Parameter]
        public string AttachmentId { get; set; } = "";

        /// <summary>Lease generation of the current mount</summary>
        [Parameter]
        public long LeaseGeneration { get; set; }

        #endregion

        #region Class Variables

        /// <summary>
        /// Whether the window is visible
        /// </summary>
        protected bool _isVisible;

        /// <summary>Window open but temporarily hidden</summary>
        protected bool _isMinimized;

        /// <summary>Activation request that the JS manager can invalidate</summary>
        protected long _pendingActivation;

        /// <summary>Revision owning the post-render ticket</summary>
        private long _pendingActivationRevision;

        /// <summary>Provisional visible restore still awaiting the JS outcome</summary>
        protected bool _restorePending;

        /// <summary>Origin preserved across repeated restores before the outcome</summary>
        private bool _restoreWasMinimized;

        /// <summary>Local order of lifecycle requests, distinct from stacking</summary>
        protected long _lifecycleRevision;

        /// <summary>
        /// Whether component-owned callbacks have been released
        /// </summary>
        protected bool _isDisposed;

        /// <summary>
        /// JS module reference for window management
        /// </summary>
        protected IJSObjectReference _interopModule;

        /// <summary>JS module reference for the keys handled by the window</summary>
        private IJSObjectReference _keysModule;

        /// <summary>
        /// .NET reference for the JS callbacks of the window
        /// </summary>
        protected DotNetObjectReference<DesktopWindowBase> _dotNetRef;

        /// <summary>Last authoritative window from which updates derive</summary>
        protected FloatingWindowSnapshot _window;

        /// <summary>Last geometry notification accepted for this session</summary>
        protected long _geometrySequence;

        #endregion

        #region Properties

        /// <summary>Window owned by the component</summary>
        protected abstract DesktopWindowKind Kind { get; }

        /// <summary>Prefix of the DOM ids and classes of the window</summary>
        protected abstract string Prefix { get; }

        /// <summary>Open session, empty when closed</summary>
        protected abstract Guid SessionId { get; }

        /// <summary>DOM id of the window</summary>
        private string WindowId => this.Prefix + "-window";

        #endregion

        #region Public Methods

        /// <summary>Indicates whether the same session is still open</summary>
        public bool IsOpen() => this._isVisible || this._isMinimized;

        /// <summary>Current window title</summary>
        public abstract string GetTitle();

        /// <summary>Hides the window preserving DOM, content and geometry</summary>
        public async Task MinimizeAsync()
        {
            if (this._isDisposed || !this._isVisible)
                return;
            this._isVisible = false;
            this._isMinimized = true;
            this._lifecycleRevision++;
            this._pendingActivation = 0;
            this._restorePending = false;
            this.PersistVisibility();
            await this.CancelActivationAsync();
            this.StateHasChanged();
            await this.OnStateChanged.InvokeAsync();
        }

        /// <summary>Restores and activates the same instance after the visible render</summary>
        public async Task RestoreAsync()
        {
            if (this._isDisposed || !this.IsOpen())
                return;
            long revision = ++this._lifecycleRevision;
            await this.EnsureInteropModuleAsync();
            if (this._isDisposed || !this.IsOpen() || revision != this._lifecycleRevision)
                return;
            long activation = await this._interopModule.InvokeAsync<long>("requestFloatingWindowActivation", this.WindowId);
            if (this._isDisposed || !this.IsOpen() || revision != this._lifecycleRevision)
            {
                await this._interopModule.InvokeVoidAsync("cancelFloatingWindowActivation", this.WindowId, activation);
                return;
            }
            if (activation == 0)
            {
                await this.CompleteRestoreAsync(revision, "blocked");
                return;
            }
            if (!this._restorePending)
                this._restoreWasMinimized = this._isMinimized;
            this._restorePending = true;
            this._pendingActivationRevision = revision;
            this._pendingActivation = activation;
            this._isVisible = true;
            this._isMinimized = false;
            this.PersistVisibility();
            this.StateHasChanged();
            await this.OnStateChanged.InvokeAsync();
        }

        /// <summary>Receives geometry, semantic focus and MRU order from the local manager</summary>
        /// <param name="update">Measurements of the mounted window</param>
        /// <returns>Authoritative window, also used to reconcile a rejected CAS</returns>
        [JSInvokable]
        public FloatingWindowSnapshot OnWindowGeometryChanged(FloatingWindowGeometryUpdate update)
        {
            if (this._isDisposed || update == null || !update.IsValid || !this.IsOpen() || this.SessionId == Guid.Empty || update.SessionId != this.SessionId.ToString() || update.LeaseGeneration != this.LeaseGeneration || update.Sequence <= this._geometrySequence)
                return null;
            this._geometrySequence = update.Sequence;
            this.PersistWindow(this._window with { Left = update.Left, Top = update.Top, Width = update.Width, Height = update.Height, ViewportWidth = update.ViewportWidth, ViewportHeight = update.ViewportHeight, MruOrder = update.MruOrder, FocusTarget = update.FocusTarget });
            return this._window;
        }

        #endregion

        #region Protected Methods

        /// <summary>Starts from the closed window of the desktop until a session is hydrated</summary>
        protected override void OnInitialized()
        {
            this._window = new FloatingWindowsSnapshot().Get(this.Kind);
        }

        /// <summary>Token of the current mount</summary>
        /// <returns>Lease to revalidate under the workspace lock</returns>
        protected WorkspaceClientToken GetClientToken() => new WorkspaceClientToken(this.AttachmentId, this.LeaseGeneration);

        /// <summary>Projects the workspace window without activating it as a new open</summary>
        protected void ApplyWorkspaceWindow()
        {
            this.ApplyWindow(this._workspaceService.GetSnapshot().FloatingWindows.Get(this.Kind));
        }

        /// <summary>Loads the window manager once</summary>
        protected async Task EnsureInteropModuleAsync()
        {
            if (this._interopModule == null)
                this._interopModule = await this.JSRuntime.InvokeAsync<IJSObjectReference>("import", "./js/interop.js");
        }

        /// <summary>Registers drag, resize and stacking of the rendered window</summary>
        /// <returns>False when the component was released in the meantime</returns>
        protected async Task<bool> RegisterWindowAsync()
        {
            await this.EnsureInteropModuleAsync();
            if (this._isDisposed)
                return false;
            if (this._dotNetRef == null)
                this._dotNetRef = DotNetObjectReference.Create(this);
            await this._interopModule.InvokeVoidAsync("initWindowDrag", this.WindowId, this.Prefix + "-titlebar", this.Prefix + "-resize-handle", this._dotNetRef, this.SessionId == Guid.Empty ? "" : this.SessionId.ToString(), this.LeaseGeneration);
            return !this._isDisposed;
        }

        /// <summary>Registers once the keys that the window handles before the Commander</summary>
        /// <param name="bindings">Handled keys</param>
        /// <returns>False when the component was released in the meantime</returns>
        protected async Task<bool> RegisterKeysAsync(params WindowKeyBinding[] bindings)
        {
            if (this._keysModule != null)
                return true;
            IJSObjectReference module = await this.JSRuntime.InvokeAsync<IJSObjectReference>("import", "./js/window-keys.js");
            if (this._isDisposed || this._keysModule != null)
            {
                await module.DisposeAsync();
                return !this._isDisposed;
            }
            this._keysModule = module;
            await this._keysModule.InvokeVoidAsync("registerWindowKeys", this.WindowId, this._dotNetRef, bindings);
            return !this._isDisposed;
        }

        /// <summary>Applies the pending activation to the rendered window</summary>
        /// <returns>Ticket of the activation still current, or 0</returns>
        protected async Task<long> ActivatePendingAsync()
        {
            if (!this._isVisible || this._pendingActivation <= 0)
                return 0;
            long activation = this._pendingActivation;
            long revision = this._pendingActivationRevision;
            this._pendingActivation = 0;
            string result = await this._interopModule.InvokeAsync<string>("activateFloatingWindowWithResult", this.WindowId, activation);
            await this.CompleteRestoreAsync(revision, result);
            return result == "activated" && revision == this._lifecycleRevision ? activation : 0;
        }

        /// <summary>Invalidates the activation still owned by the window</summary>
        protected async Task CancelActivationAsync()
        {
            if (this._interopModule != null)
                await this._interopModule.InvokeVoidAsync("cancelFloatingWindowActivation", this.WindowId);
        }

        /// <summary>Clears the local lifecycle after the session is closed</summary>
        protected void ResetLifecycle()
        {
            this._isVisible = false;
            this._isMinimized = false;
            this._lifecycleRevision++;
            this._pendingActivation = 0;
            this._restorePending = false;
        }

        /// <summary>Confirms the final geometry before a handoff</summary>
        /// <param name="cancellationToken">Attempt limit</param>
        /// <returns>True only for an acknowledged geometry</returns>
        protected async Task<bool> FlushGeometryAsync(CancellationToken cancellationToken)
        {
            return this._interopModule != null && await this._interopModule.InvokeAsync<bool>("flushWindowGeometry", cancellationToken, this.WindowId);
        }

        /// <summary>Releases what the concrete window mounted in the browser</summary>
        protected virtual Task ReleaseContentAsync() => Task.CompletedTask;

        /// <summary>Runs the cleanup of a JS module and releases it, tolerating a lost circuit</summary>
        /// <param name="module">Module to release, or null</param>
        /// <param name="method">Cleanup function</param>
        /// <param name="arguments">Arguments of the cleanup</param>
        protected static async Task ReleaseModuleAsync(IJSObjectReference module, string method, params object[] arguments)
        {
            if (module == null)
                return;
            try
            {
                try
                {
                    await module.InvokeVoidAsync(method, arguments);
                }
                finally
                {
                    await module.DisposeAsync();
                }
            }
            catch (Exception ex) when (ex is JSDisconnectedException || ex is OperationCanceledException)
            {
            }
        }

        #endregion

        #region Private Methods

        /// <summary>Projects the authoritative window</summary>
        /// <param name="window">Authoritative state</param>
        private void ApplyWindow(FloatingWindowSnapshot window)
        {
            this._window = window;
            this._isVisible = window.Visible;
            this._isMinimized = window.Minimized;
        }

        /// <summary>Publishes the lifecycle before the JS adapter awaits</summary>
        private void PersistVisibility()
        {
            this.PersistWindow(this._window with { Visible = this._isVisible, Minimized = this._isMinimized });
        }

        /// <summary>Compares window and revision; a retry requires proof that the same window is unchanged</summary>
        /// <param name="window">Change derived from the local window</param>
        private void PersistWindow(FloatingWindowSnapshot window)
        {
            if (this.SessionId == Guid.Empty || this._isDisposed)
                return;
            Guid id = this.SessionId;
            FloatingWindowSnapshot expectedWindow = this._window;
            BiviumWorkspaceSnapshot observed = this._workspaceService.GetSnapshot();
            bool updated = this._workspaceService.TryUpdateDesktopWindow(this.GetClientToken(), observed.Revision, id, this.Kind, expectedWindow, window, out BiviumWorkspaceSnapshot snapshot);
            if (!updated && snapshot.Revision != observed.Revision && snapshot.Desktop.GetSessionId(this.Kind) == id && snapshot.FloatingWindows.Get(this.Kind) == expectedWindow)
                this._workspaceService.TryUpdateDesktopWindow(this.GetClientToken(), snapshot.Revision, id, this.Kind, expectedWindow, window, out snapshot);
            this.ApplyWindow(snapshot.FloatingWindows.Get(this.Kind));
        }

        /// <summary>Confirms the restore or cancels only the one rejected by the modal</summary>
        /// <param name="revision">Revision owning the request</param>
        /// <param name="result">JS outcome, distinct from a stale ticket</param>
        /// <returns>Asynchronous notification of any rollback</returns>
        private async Task CompleteRestoreAsync(long revision, string result)
        {
            if (this._isDisposed || revision != this._lifecycleRevision || !this._restorePending)
                return;
            this._restorePending = false;
            this._pendingActivation = 0;
            if (result == "blocked" && this._restoreWasMinimized)
            {
                this._isVisible = false;
                this._isMinimized = true;
                this._lifecycleRevision++;
                this.PersistVisibility();
                this.StateHasChanged();
                await this.OnStateChanged.InvokeAsync();
            }
        }

        #endregion

        #region IAsyncDisposable

        /// <summary>
        /// Releases content, keys, window manager and callbacks
        /// </summary>
        /// <returns>Asynchronous release operation</returns>
        public async ValueTask DisposeAsync()
        {
            if (this._isDisposed)
                return;
            this._isDisposed = true;

            try
            {
                try
                {
                    await this.ReleaseContentAsync();
                }
                finally
                {
                    await ReleaseModuleAsync(this._keysModule, "disposeWindowKeys", this.WindowId);
                    await ReleaseModuleAsync(this._interopModule, "disposeWindowDrag", this.WindowId);
                }
            }
            finally
            {
                this._dotNetRef?.Dispose();
                this._dotNetRef = null;
            }
        }

        #endregion
    }
}
