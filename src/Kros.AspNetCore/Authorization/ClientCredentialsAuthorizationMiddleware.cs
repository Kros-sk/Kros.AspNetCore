using Kros.AspNetCore.Options;
using Kros.Utils;
using Microsoft.AspNetCore.Http;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using System;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;

namespace Kros.AspNetCore.Authorization
{
    /// <summary>
    /// Middleware for identity server authorization with client credentials..
    /// </summary>
    internal class ClientCredentialsAuthorizationMiddleware
    {
        private readonly RequestDelegate _next;
        private readonly ClientCredentialsAuthorizationOptions _authorizationOptions;
        private readonly ConfigurationManager<OpenIdConnectConfiguration> _configurationManager;
        private readonly IDocumentRetriever _documentRetriever;

        /// <summary>
        /// Ctor.
        /// </summary>
        /// <param name="next">Next middleware.</param>
        /// <param name="options">Client credentials authorization options.</param>
        public ClientCredentialsAuthorizationMiddleware(RequestDelegate next, ClientCredentialsAuthorizationOptions options)
            : this(next, options, new HttpDocumentRetriever())
        {
        }

        internal ClientCredentialsAuthorizationMiddleware(
            RequestDelegate next,
            ClientCredentialsAuthorizationOptions options,
            IDocumentRetriever documentRetriever)
        {
            _next = Check.NotNull(next, nameof(next));
            _authorizationOptions = Check.NotNull(options, nameof(options));
            Check.NotNullOrWhiteSpace(options.AuthorityUrl, nameof(options.AuthorityUrl));
            Check.NotNullOrWhiteSpace(options.Scope, nameof(options.Scope));
            _documentRetriever = Check.NotNull(documentRetriever, nameof(documentRetriever));
            _configurationManager = new(
                options.AuthorityUrl + "/.well-known/openid-configuration",
                new OpenIdConnectConfigurationRetriever(),
                _documentRetriever)
            {
                RefreshInterval = ConfigurationManager<OpenIdConnectConfiguration>.MinimumRefreshInterval
            };
        }

        /// <summary>
        /// HttpContext pipeline processing.
        /// </summary>
        /// <param name="httpContext">Http context.</param>
        public async Task Invoke(HttpContext httpContext)
        {
            await ValidateJwtToken(httpContext);
            await _next(httpContext);
        }

        private async Task ValidateJwtToken(HttpContext httpContext)
        {
            if (JwtAuthorizationHelper.TryGetTokenValue(httpContext.Request.Headers, out string value, true))
            {
                if (await IsAccessTokenValid(value))
                {
                    return;
                }
            }
            throw new UnauthorizedAccessException(Properties.Resources.AuthorizationServiceForbiddenRequest);
        }

        private async Task<bool> IsAccessTokenValid(string accessToken)
        {
            Check.NotNullOrWhiteSpace(accessToken, nameof(accessToken));

            OpenIdConnectConfiguration configuration = await _configurationManager.GetConfigurationAsync(default);
            try
            {
                return ValidateToken(accessToken, configuration) != null;
            }
            catch (SecurityTokenSignatureKeyNotFoundException)
            {
                _configurationManager.RequestRefresh();
                configuration = await OpenIdConnectConfigurationRetriever.GetAsync(
                    _configurationManager.MetadataAddress, _documentRetriever, default);
            }

            try
            {
                return ValidateToken(accessToken, configuration) != null;
            }
            catch (SecurityTokenSignatureKeyNotFoundException)
            {
                return false;
            }
        }

        private JwtSecurityToken ValidateToken(string token, OpenIdConnectConfiguration discoveryDocument)
        {
            TokenValidationParameters validationParameters = new()
            {
                RequireExpirationTime = true,
                RequireSignedTokens = true,
                ValidateIssuer = true,
                ValidIssuer = _authorizationOptions.AuthorityUrl,
                ValidateIssuerSigningKey = true,
                IssuerSigningKeys = discoveryDocument.SigningKeys,
                ValidateLifetime = true,
                ValidAudience = _authorizationOptions.Scope,
                ClockSkew = _authorizationOptions.ClockSkew
            };

            try
            {
                ClaimsPrincipal principal = new JwtSecurityTokenHandler()
                    .ValidateToken(token, validationParameters, out SecurityToken rawValidatedToken);

                return (JwtSecurityToken)rawValidatedToken;
            }
            catch (SecurityTokenValidationException ex) when (ex is not SecurityTokenSignatureKeyNotFoundException)
            {
                return null;
            }
        }
    }
}
