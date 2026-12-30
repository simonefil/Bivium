using System.Text.Json;
using Bivium.Models;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace Bivium.Components.Shared
{
    /// <summary>
    /// Login page for the sign-in method in use
    /// </summary>
    public partial class LoginDialog : ComponentBase
    {
        #region Parameters

        /// <summary>
        /// Callback invoked after a successful login
        /// </summary>
        [Parameter]
        public EventCallback OnLogin { get; set; }

        /// <summary>
        /// Sign-in method in use and its requirements
        /// </summary>
        [Parameter]
        public AuthenticationStatus Status { get; set; }

        /// <summary>
        /// Outcome of a failed sign-in on the provider
        /// </summary>
        [Parameter]
        public string FailureText { get; set; } = "";

        #endregion

        #region Class Variables

        private string _username = "";

        private string _password = "";

        private string _twoFactorCode = "";

        private string _statusText = "";

        private bool _isSubmitting = false;

        private IJSObjectReference _jsModule;

        /// <summary>Username field mounted in the gated page</summary>
        private Radzen.Blazor.RadzenTextBox _usernameInput;

        /// <summary>Button that opens the provider, mounted instead of the username field</summary>
        private Radzen.Blazor.RadzenButton _oidcButton;

        #endregion

        #region Private Methods

        /// <summary>Shows the outcome of the sign-in that led to this page</summary>
        protected override void OnInitialized()
        {
            this._statusText = this.FailureText;
        }

        /// <summary>Sets the focus only on the first mount of the page</summary>
        /// <param name="firstRender">First real render</param>
        protected override async System.Threading.Tasks.Task OnAfterRenderAsync(bool firstRender)
        {
            if (firstRender)
                await (this._oidcButton?.Element ?? this._usernameInput.Element).FocusAsync();
        }

        /// <summary>
        /// Ensures the JS module is loaded
        /// </summary>
        private async System.Threading.Tasks.Task EnsureJsModule()
        {
            if (this._jsModule == null)
            {
                this._jsModule = await this.JSRuntime.InvokeAsync<IJSObjectReference>("import", "./js/interop.js");
            }
        }

        /// <summary>
        /// Leaves the page for the provider, passing through the public address that receives the response
        /// </summary>
        private void HandleOidcLogin()
        {
            this._isSubmitting = true;
            this.NavigationManager.NavigateTo(this.Status.OidcLoginUrl, true);
        }

        /// <summary>
        /// Attempts login via browser fetch so the auth cookie is set in the browser
        /// </summary>
        private async System.Threading.Tasks.Task HandleLogin()
        {
            if (this._isSubmitting)
            {
                return;
            }

            this._isSubmitting = true;
            this._statusText = "";

            try
            {
                LoginRequest request = new LoginRequest();
                request.Username = this._username;
                request.Password = this._password;
                request.TwoFactorCode = this._twoFactorCode;

                string json = JsonSerializer.Serialize(request);
                await this.EnsureJsModule();
                JsFetchResult response = await this._jsModule.InvokeAsync<JsFetchResult>("postJsonResult", "/api/Auth/login", json);

                if (response.Ok)
                {
                    await this.OnLogin.InvokeAsync();
                    await this._jsModule.InvokeVoidAsync("reloadPage");
                }
                else
                {
                    this._statusText = this.GetFailureText(response);
                }
            }
            finally
            {
                this._isSubmitting = false;
            }
        }

        /// <summary>Distinguishes rejected credentials from an unreachable or failing server</summary>
        /// <param name="response">Result of the browser request</param>
        /// <returns>Message for the user</returns>
        private string GetFailureText(JsFetchResult response)
        {
            if (response.Status == 0)
                return "The server could not be reached. Check the connection and try again.";
            if (response.Status == 401)
            {
                if (response.Data.ValueKind == JsonValueKind.Object && response.Data.TryGetProperty("error", out JsonElement error) && error.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(error.GetString()))
                    return error.GetString();
                return "Invalid credentials";
            }
            return "Login failed because of a server error (HTTP " + response.Status + "). Try again later.";
        }

        #endregion

        #region Public Methods

        /// <summary>Releases the imported JS module, tolerating an already closed circuit</summary>
        public async System.Threading.Tasks.ValueTask DisposeAsync()
        {
            if (this._jsModule == null)
                return;
            try
            {
                await this._jsModule.DisposeAsync();
            }
            catch (Exception ex) when (ex is JSDisconnectedException || ex is OperationCanceledException)
            {
                // Circuit already released
            }
            this._jsModule = null;
        }

        #endregion
    }
}
