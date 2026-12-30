using Bivium.Models;
using Bivium.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using LocalAuthenticationService = Bivium.Services.AuthenticationService;

namespace Bivium.Controllers
{
    /// <summary>
    /// API controller for administrator login and logout
    /// </summary>
    [ApiController]
    [Route("api/[controller]")]
    public class AuthController : ControllerBase
    {
        #region Class Variables

        private readonly LocalAuthenticationService _authenticationService;

        private readonly OidcService _oidcService;

        #endregion

        #region Constructor

        /// <summary>
        /// Creates a new auth controller
        /// </summary>
        /// <param name="authenticationService">Authentication service</param>
        /// <param name="oidcService">OpenID Connect sign-in</param>
        public AuthController(LocalAuthenticationService authenticationService, OidcService oidcService)
        {
            this._authenticationService = authenticationService;
            this._oidcService = oidcService;
        }

        #endregion

        #region Public Methods

        /// <summary>
        /// Gets current authentication status
        /// </summary>
        /// <returns>Authentication status</returns>
        [AllowAnonymous]
        [HttpGet("status")]
        public IActionResult GetStatus()
        {
            AuthenticationStatus status = this._authenticationService.GetStatus(this.User);
            if (status.Required && !status.Authenticated)
            {
                status.Username = "";
                status.Disabled = false;
                status.TwoFactorEnabled = false;
                status.CanManageSettings = false;
            }

            IActionResult result = this.Ok(status);
            return result;
        }

        /// <summary>
        /// Attempts to sign in the local administrator
        /// </summary>
        /// <param name="request">Login request</param>
        /// <returns>Login result</returns>
        [AllowAnonymous]
        [HttpPost("login")]
        public async System.Threading.Tasks.Task<IActionResult> Login([FromBody] LoginRequest request)
        {
            IActionResult result;

            LoginValidationResult validation = await this._authenticationService.ValidateLoginAsync(request);
            if (validation.Success)
            {
                AuthenticationProperties properties = new AuthenticationProperties();
                properties.IsPersistent = true;
                properties.ExpiresUtc = DateTimeOffset.UtcNow.AddHours(8);

                await this.HttpContext.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, validation.Principal, properties);
                result = this.Ok(new { success = true });
            }
            else
            {
                result = this.Unauthorized(new { success = false, error = validation.ErrorMessage });
            }

            return result;
        }

        /// <summary>
        /// Starts the sign-in on the configured OpenID Connect provider
        /// </summary>
        /// <returns>Redirect to the provider</returns>
        [AllowAnonymous]
        [HttpGet("oidc/login")]
        public async System.Threading.Tasks.Task<IActionResult> OidcLogin()
        {
            string target = await this._oidcService.ChallengeLoginAsync(this.HttpContext);
            IActionResult result = target == null ? new EmptyResult() : this.LocalRedirect(target);
            return result;
        }

        /// <summary>
        /// Starts the sign-in that verifies and enables new OpenID Connect settings
        /// </summary>
        /// <param name="id">Identifier returned when the test was prepared</param>
        /// <returns>Redirect to the provider</returns>
        [AllowAnonymous]
        [HttpGet("oidc/test")]
        public async System.Threading.Tasks.Task<IActionResult> OidcTest([FromQuery] string id)
        {
            string target = await this._oidcService.ChallengeTestAsync(this.HttpContext, id);
            IActionResult result = target == null ? new EmptyResult() : this.LocalRedirect(target);
            return result;
        }

        /// <summary>
        /// Receives only the provider responses that no sign-in in progress recognizes
        /// </summary>
        /// <returns>Redirect to the login page</returns>
        [AllowAnonymous]
        [HttpGet("oidc/callback")]
        public IActionResult OidcCallback()
        {
            return this.LocalRedirect(OidcService.GetResultUrl(OidcService.RESULT_EXPIRED));
        }

        /// <summary>
        /// Signs out the current administrator
        /// </summary>
        /// <returns>Logout result</returns>
        [HttpPost("logout")]
        public async System.Threading.Tasks.Task<IActionResult> Logout()
        {
            await this.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            IActionResult result = this.Ok(new { success = true });
            return result;
        }

        #endregion
    }
}
