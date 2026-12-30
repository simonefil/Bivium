using System.Security.Claims;
using Bivium.Models;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;

namespace Bivium.Services
{
    /// <summary>
    /// Signs the administrator in through an OpenID Connect provider and verifies new settings before enabling them
    /// </summary>
    public class OidcService : IConfigureNamedOptions<OpenIdConnectOptions>
    {
        #region Constants

        /// <summary>Scheme bound to the enabled settings</summary>
        public const string LOGIN_SCHEME = "Oidc";

        /// <summary>Scheme bound to the settings under test: the enabled ones keep working meanwhile</summary>
        public const string TEST_SCHEME = "OidcTest";

        /// <summary>Endpoint that starts a sign-in</summary>
        public const string LOGIN_PATH = "/api/Auth/oidc/login";

        /// <summary>Redirect URI path to register on the provider</summary>
        public const string CALLBACK_PATH = "/api/Auth/oidc/callback";

        /// <summary>Outcome of a sign-in that took too long or was replaced</summary>
        public const string RESULT_EXPIRED = "expired";

        /// <summary>Outcome of a test that enabled its settings</summary>
        public const string RESULT_ENABLED = "enabled";

        private const string RESULT_DENIED = "denied";

        private const string RESULT_FAILED = "failed";

        private const string RESULT_UNREACHABLE = "unreachable";

        private const string TEST_PATH = "/api/Auth/oidc/test";

        private const string TEST_ID_PROPERTY = "BiviumTestId";

        private const string USERNAME_CLAIM = "preferred_username";

        private const string EMAIL_CLAIM = "email";

        private const string EMAIL_VERIFIED_CLAIM = "email_verified";

        /// <summary>Both the claim and the optional scope that some providers require to release it</summary>
        private const string GROUPS_CLAIM = "groups";

        private static readonly TimeSpan SessionDuration = TimeSpan.FromHours(8);

        #endregion

        #region Class Variables

        private readonly AuthenticationService _authenticationService;

        private readonly IOptionsMonitorCache<OpenIdConnectOptions> _optionsCache;

        private readonly ILogger<OidcService> _logger;

        private readonly object _testLock = new object();

        /// <summary>Settings waiting for a successful sign-in, kept after a failure so they can be corrected</summary>
        private OidcSettings _testSettings;

        private string _testId = "";

        #endregion

        #region Constructor

        /// <summary>
        /// Creates a new OpenID Connect service
        /// </summary>
        /// <param name="authenticationService">Authority of sessions and saved settings</param>
        /// <param name="settingsMonitor">Settings monitor</param>
        /// <param name="optionsCache">Cache of the options built from the settings</param>
        /// <param name="logger">Logger</param>
        public OidcService(AuthenticationService authenticationService, IOptionsMonitor<CommanderSettings> settingsMonitor, IOptionsMonitorCache<OpenIdConnectOptions> optionsCache, ILogger<OidcService> logger)
        {
            this._authenticationService = authenticationService;
            this._optionsCache = optionsCache;
            this._logger = logger;
            settingsMonitor.OnChange((settings, name) => this._optionsCache.TryRemove(LOGIN_SCHEME));
        }

        #endregion

        #region Public Methods

        /// <summary>
        /// Gets the settings to show in the form, without the client secret
        /// </summary>
        /// <returns>Settings of the last test, or the saved ones</returns>
        public OidcSettings GetEditableSettings()
        {
            OidcSettings source = this.GetTestSettings() ?? this._authenticationService.GetOidcSettings() ?? new OidcSettings();
            OidcSettings result = this.Normalize(source);
            result.ClientSecret = "";
            return result;
        }

        /// <summary>
        /// Validates new settings and keeps them aside until a sign-in proves that they work
        /// </summary>
        /// <param name="request">Settings to test</param>
        /// <returns>Address that starts the test sign-in on the public URL</returns>
        public string StartTest(OidcSettings request)
        {
            if (request == null)
                throw new InvalidOperationException("Missing OpenID Connect settings");

            OidcSettings settings = this.Normalize(request);
            if (settings.ClientSecret == "")
            {
                // The secret already known is kept only for the same client of the same provider
                OidcSettings known = this.GetTestSettings() ?? this._authenticationService.GetOidcSettings();
                if (known != null && known.Authority == settings.Authority && known.ClientId == settings.ClientId)
                    settings.ClientSecret = known.ClientSecret ?? "";
            }

            string error = this.GetValidationError(settings);
            if (error != null)
                throw new InvalidOperationException(error);

            string id = Guid.NewGuid().ToString("N");
            lock (this._testLock)
            {
                this._testSettings = settings;
                this._testId = id;
            }
            this._optionsCache.TryRemove(TEST_SCHEME);
            return settings.PublicUrl + TEST_PATH + "?id=" + id;
        }

        /// <summary>
        /// Discards the settings under test: a sign-in still in progress can no longer enable them
        /// </summary>
        public void CancelTest()
        {
            lock (this._testLock)
            {
                this._testSettings = null;
                this._testId = "";
            }
            this._optionsCache.TryRemove(TEST_SCHEME);
        }

        /// <summary>
        /// Sends the browser to the enabled provider
        /// </summary>
        /// <param name="context">Current request</param>
        /// <returns>Local address to go to instead, or null when the redirect to the provider is ready</returns>
        public async System.Threading.Tasks.Task<string> ChallengeLoginAsync(HttpContext context)
        {
            string result = "/";
            if (this._authenticationService.IsOidcActive())
                result = await this.ChallengeAsync(context, LOGIN_SCHEME, new AuthenticationProperties());
            return result;
        }

        /// <summary>
        /// Sends the browser to the provider under test
        /// </summary>
        /// <param name="context">Current request</param>
        /// <param name="id">Identifier returned when the test was prepared</param>
        /// <returns>Local address to go to instead, or null when the redirect to the provider is ready</returns>
        public async System.Threading.Tasks.Task<string> ChallengeTestAsync(HttpContext context, string id)
        {
            string result = GetResultUrl(RESULT_EXPIRED);
            if (this.IsCurrentTest(id))
            {
                AuthenticationProperties properties = new AuthenticationProperties();
                properties.Items[TEST_ID_PROPERTY] = id;
                result = await this.ChallengeAsync(context, TEST_SCHEME, properties);
            }
            return result;
        }

        /// <summary>
        /// Gets the page address that reports the outcome of a sign-in
        /// </summary>
        /// <param name="outcome">Outcome code</param>
        /// <returns>Local address</returns>
        public static string GetResultUrl(string outcome)
        {
            return "/?signin=" + outcome;
        }

        /// <summary>
        /// Gets the message for a failed sign-in
        /// </summary>
        /// <param name="outcome">Outcome code received by the page</param>
        /// <returns>Message, or an empty string when the code is not a failure</returns>
        public static string GetFailureText(string outcome)
        {
            string result = outcome switch
            {
                RESULT_DENIED => "This account is not allowed to use Bivium.",
                RESULT_EXPIRED => "The sign-in expired. Try again.",
                RESULT_UNREACHABLE => "The sign-in provider could not be reached.",
                RESULT_FAILED => "The sign-in provider rejected the request. Check the Bivium log for details.",
                _ => ""
            };
            return result;
        }

        /// <summary>
        /// Builds the options of the two schemes from the current settings
        /// </summary>
        /// <param name="name">Scheme name</param>
        /// <param name="options">Options to fill</param>
        public void Configure(string name, OpenIdConnectOptions options)
        {
            OidcSettings settings = name == TEST_SCHEME ? this.GetTestSettings() : this._authenticationService.GetOidcSettings();
            settings = this.Normalize(settings ?? new OidcSettings());
            if (this.GetValidationError(settings) != null)
            {
                // The options are read on every request and must be complete even when there is nothing to sign in to
                settings.Authority = "https://not-configured.invalid";
                settings.ClientId = "not-configured";
            }

            options.SignInScheme = CookieAuthenticationDefaults.AuthenticationScheme;
            options.Authority = settings.Authority;
            options.ClientId = settings.ClientId;
            options.ClientSecret = settings.ClientSecret;
            options.CallbackPath = CALLBACK_PATH;
            // The two schemes share the callback: each one leaves to the other the responses it did not ask for
            options.SkipUnrecognizedRequests = true;
            options.RequireHttpsMetadata = !this.IsLoopback(settings.Authority);
            options.ResponseType = OpenIdConnectResponseType.Code;
            options.ResponseMode = OpenIdConnectResponseMode.Query;
            options.MapInboundClaims = false;
            options.GetClaimsFromUserInfoEndpoint = true;
            options.ClaimActions.MapUniqueJsonKey(USERNAME_CLAIM, USERNAME_CLAIM);
            options.ClaimActions.MapUniqueJsonKey(EMAIL_VERIFIED_CLAIM, EMAIL_VERIFIED_CLAIM);
            options.ClaimActions.MapJsonKey(GROUPS_CLAIM, GROUPS_CLAIM);

            // The response is a normal navigation: Lax is enough and, unlike None, also works without HTTPS
            CookieSecurePolicy securePolicy = settings.PublicUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? CookieSecurePolicy.Always : CookieSecurePolicy.SameAsRequest;
            options.CorrelationCookie.SameSite = SameSiteMode.Lax;
            options.CorrelationCookie.SecurePolicy = securePolicy;
            options.NonceCookie.SameSite = SameSiteMode.Lax;
            options.NonceCookie.SecurePolicy = securePolicy;

            options.Events.OnRedirectToIdentityProvider = context => this.HandleRedirectAsync(context, settings);
            options.Events.OnTicketReceived = this.HandleTicketAsync;
            options.Events.OnRemoteFailure = this.HandleFailureAsync;
        }

        /// <summary>
        /// Required by the options contract; both schemes are named
        /// </summary>
        /// <param name="options">Options of the unnamed scheme</param>
        public void Configure(OpenIdConnectOptions options)
        {
        }

        #endregion

        #region Private Methods

        /// <summary>
        /// Starts a sign-in, reporting an unreachable provider on the page
        /// </summary>
        /// <param name="context">Current request</param>
        /// <param name="scheme">Scheme to use</param>
        /// <param name="properties">State to find again on return</param>
        /// <returns>Address of the failure page, or null when the redirect is ready</returns>
        private async System.Threading.Tasks.Task<string> ChallengeAsync(HttpContext context, string scheme, AuthenticationProperties properties)
        {
            string result = null;
            properties.RedirectUri = "/";
            try
            {
                await context.ChallengeAsync(scheme, properties);
            }
            catch (Exception ex) when (!context.RequestAborted.IsCancellationRequested)
            {
                this._logger.LogError(ex, "OpenID Connect sign-in could not start");
                // Some providers check the client before showing their page: their refusal is not a connection problem
                result = GetResultUrl(ex is OpenIdConnectProtocolException ? RESULT_FAILED : RESULT_UNREACHABLE);
            }
            return result;
        }

        /// <summary>
        /// Completes the request with the public address and with the groups scope where it exists
        /// </summary>
        /// <param name="context">Request about to be sent</param>
        /// <param name="settings">Settings of the scheme</param>
        private async System.Threading.Tasks.Task HandleRedirectAsync(RedirectContext context, OidcSettings settings)
        {
            // Behind a reverse proxy the request does not show the address used by the browser
            context.ProtocolMessage.RedirectUri = settings.PublicUrl + CALLBACK_PATH;
            string scope = "openid profile email";
            if (settings.AllowedGroup != "")
            {
                // Some providers refuse the whole request when it asks for a scope they do not have
                OpenIdConnectConfiguration configuration = await context.Options.ConfigurationManager.GetConfigurationAsync(context.HttpContext.RequestAborted);
                if (configuration.ScopesSupported.Contains(GROUPS_CLAIM))
                    scope += " " + GROUPS_CLAIM;
            }
            context.ProtocolMessage.Scope = scope;
        }

        /// <summary>
        /// Admits only allowed accounts, enables tested settings and replaces the provider identity with the Bivium one
        /// </summary>
        /// <param name="context">Verified sign-in</param>
        private System.Threading.Tasks.Task HandleTicketAsync(TicketReceivedContext context)
        {
            bool test = context.Scheme.Name == TEST_SCHEME;
            OidcSettings settings = null;
            if (!test && this._authenticationService.IsOidcActive())
                settings = this.Normalize(this._authenticationService.GetOidcSettings());
            else if (test && context.Properties.Items.TryGetValue(TEST_ID_PROPERTY, out string id) && this.IsCurrentTest(id))
                settings = this.GetTestSettings();

            string username = this.GetUsername(context.Principal);
            if (settings == null)
            {
                this.Reject(context, RESULT_EXPIRED);
            }
            else if (!this.IsAllowed(settings, context.Principal))
            {
                this._logger.LogWarning("OpenID Connect account {Username} is not among the allowed users, verified email addresses or groups", username);
                this.Reject(context, RESULT_DENIED);
            }
            else
            {
                if (test)
                {
                    this._authenticationService.ActivateOidc(settings);
                    this.CancelTest();
                    context.ReturnUri = GetResultUrl(RESULT_ENABLED);
                }

                DateTimeOffset expiration = DateTimeOffset.UtcNow.Add(SessionDuration);
                AuthenticationProperties properties = new AuthenticationProperties();
                properties.IsPersistent = true;
                properties.ExpiresUtc = expiration;
                properties.AllowRefresh = false;
                context.Properties = properties;
                context.Principal = this._authenticationService.CreateOidcPrincipal(username, expiration);
            }

            return System.Threading.Tasks.Task.CompletedTask;
        }

        /// <summary>
        /// Reports on the page a sign-in refused by the provider or not verifiable
        /// </summary>
        /// <param name="context">Failed sign-in</param>
        private System.Threading.Tasks.Task HandleFailureAsync(RemoteFailureContext context)
        {
            this._logger.LogWarning(context.Failure, "OpenID Connect sign-in failed");
            this.Reject(context, RESULT_FAILED);
            return System.Threading.Tasks.Task.CompletedTask;
        }

        /// <summary>
        /// Ends the sign-in without a session
        /// </summary>
        /// <param name="context">Sign-in to end</param>
        /// <param name="outcome">Outcome code</param>
        private void Reject(HandleRequestContext<RemoteAuthenticationOptions> context, string outcome)
        {
            context.Response.Redirect(GetResultUrl(outcome));
            context.HandleResponse();
        }

        /// <summary>
        /// Gets whether the account is one of those allowed by the settings
        /// </summary>
        /// <param name="settings">Normalized settings</param>
        /// <param name="principal">Identity verified by the provider</param>
        /// <returns>True if the account can sign in</returns>
        private bool IsAllowed(OidcSettings settings, ClaimsPrincipal principal)
        {
            string username = principal.FindFirstValue(USERNAME_CLAIM) ?? "";
            string email = principal.FindFirstValue(EMAIL_CLAIM) ?? "";
            bool emailVerified = string.Equals(principal.FindFirstValue(EMAIL_VERIFIED_CLAIM), "true", StringComparison.OrdinalIgnoreCase);
            bool result = false;

            foreach (string allowed in this.SplitUsers(settings.AllowedUsers))
            {
                // An address counts only when verified: on many providers users can write any address in their profile
                string actual = allowed.Contains('@') ? (emailVerified ? email : "") : username;
                if (string.Equals(allowed, actual, StringComparison.OrdinalIgnoreCase))
                    result = true;
            }

            if (settings.AllowedGroup != "")
            {
                // Keycloak can report a top-level group as a path
                string group = settings.AllowedGroup.TrimStart('/');
                foreach (Claim claim in principal.FindAll(GROUPS_CLAIM))
                {
                    if (string.Equals(claim.Value.TrimStart('/'), group, StringComparison.Ordinal))
                        result = true;
                }
            }

            return result;
        }

        /// <summary>
        /// Gets the name that identifies the session
        /// </summary>
        /// <param name="principal">Identity verified by the provider</param>
        /// <returns>Username, email address or subject</returns>
        private string GetUsername(ClaimsPrincipal principal)
        {
            return principal.FindFirstValue(USERNAME_CLAIM) ?? principal.FindFirstValue(EMAIL_CLAIM) ?? principal.FindFirstValue("sub") ?? "";
        }

        private OidcSettings GetTestSettings()
        {
            lock (this._testLock)
            {
                return this._testSettings;
            }
        }

        private bool IsCurrentTest(string id)
        {
            lock (this._testLock)
            {
                return this._testSettings != null && this._testId == id;
            }
        }

        /// <summary>
        /// Copies the settings in the form used for comparison and requests
        /// </summary>
        /// <param name="settings">Settings typed or read from the file</param>
        /// <returns>Independent copy without blanks and trailing slashes</returns>
        private OidcSettings Normalize(OidcSettings settings)
        {
            OidcSettings result = new OidcSettings();
            result.Enabled = settings.Enabled;
            result.ProviderName = (settings.ProviderName ?? "").Trim();
            result.Authority = (settings.Authority ?? "").Trim();
            result.ClientId = (settings.ClientId ?? "").Trim();
            result.ClientSecret = (settings.ClientSecret ?? "").Trim();
            result.PublicUrl = (settings.PublicUrl ?? "").Trim().TrimEnd('/');
            result.AllowedUsers = string.Join(", ", this.SplitUsers(settings.AllowedUsers));
            result.AllowedGroup = (settings.AllowedGroup ?? "").Trim();
            return result;
        }

        private string[] SplitUsers(string users)
        {
            return (users ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }

        /// <summary>
        /// Checks that the settings are complete and safe to use
        /// </summary>
        /// <param name="settings">Normalized settings</param>
        /// <returns>Message for the user, or null when valid</returns>
        private string GetValidationError(OidcSettings settings)
        {
            string result = null;

            if (settings.ProviderName == "")
                result = "Provider name is required";
            else if (!Uri.TryCreate(settings.Authority, UriKind.Absolute, out Uri authority) || (authority.Scheme != Uri.UriSchemeHttps && !(authority.Scheme == Uri.UriSchemeHttp && authority.IsLoopback)))
                result = "Issuer URL must be an https:// address";
            else if (settings.ClientId == "")
                result = "Client ID is required";
            else if (!Uri.TryCreate(settings.PublicUrl, UriKind.Absolute, out Uri publicUrl) || (publicUrl.Scheme != Uri.UriSchemeHttps && publicUrl.Scheme != Uri.UriSchemeHttp) || publicUrl.GetLeftPart(UriPartial.Authority).Length != settings.PublicUrl.Length)
                result = "Bivium URL must be the address used in the browser, without a path";
            else if (settings.AllowedUsers == "" && settings.AllowedGroup == "")
                result = "Enter at least one allowed user or an allowed group";

            return result;
        }

        private bool IsLoopback(string address)
        {
            return Uri.TryCreate(address, UriKind.Absolute, out Uri uri) && uri.IsLoopback;
        }

        #endregion
    }
}
