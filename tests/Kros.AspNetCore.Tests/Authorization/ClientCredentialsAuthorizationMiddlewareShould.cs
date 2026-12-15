using Kros.AspNetCore.Authorization;
using Kros.AspNetCore.Options;
using Microsoft.AspNetCore.Http;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Tokens;
using Microsoft.Net.Http.Headers;
using System;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Kros.AspNetCore.Tests.Authorization
{
    public class ClientCredentialsAuthorizationMiddlewareShould
    {
        private const string AuthorityUrl = "http://any.com";
        private const string Scope = "123";
        private const string JwksUri = AuthorityUrl + "/jwks";

        [Fact]
        public async Task ThrowUnauthorizedAccessExceptionOnNonAuthHeader()
        {
            HttpContext context = CreateHttpContext();
            ClientCredentialsAuthorizationMiddleware middleware = CreateMiddleware();
            Func<Task> funcInvoke = async () => await middleware.Invoke(context);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(funcInvoke);
        }

        [Theory]
        [InlineData("NonBearerToken")]
        [InlineData("Bearer NonJwtToken")]
        public async Task ThrowExceptionOnBadAuthHeader(string authHeader)
        {
            HttpContext context = CreateHttpContext(authHeader);
            ClientCredentialsAuthorizationMiddleware middleware = CreateMiddleware();
            Func<Task> funcInvoke = async () => await middleware.Invoke(context);
            await Assert.ThrowsAnyAsync<Exception>(funcInvoke);
        }

        [Fact]
        public async Task CallNextMiddlewareForValidToken()
        {
            RsaSecurityKey key = CreateKey("key1");
            bool nextCalled = false;
            ClientCredentialsAuthorizationMiddleware middleware = CreateMiddleware(
                new IdentityServerDocuments(key),
                _ =>
                {
                    nextCalled = true;
                    return Task.CompletedTask;
                });

            await middleware.Invoke(CreateHttpContext("Bearer " + CreateToken(key)));

            Assert.True(nextCalled);
        }

        [Fact]
        public async Task DownloadDiscoveryDocumentOnceForMoreRequests()
        {
            RsaSecurityKey key = CreateKey("key1");
            IdentityServerDocuments documents = new(key);
            ClientCredentialsAuthorizationMiddleware middleware = CreateMiddleware(documents);

            await middleware.Invoke(CreateHttpContext("Bearer " + CreateToken(key)));
            await middleware.Invoke(CreateHttpContext("Bearer " + CreateToken(key)));

            Assert.Equal(1, documents.DiscoveryDownloads);
            Assert.Equal(1, documents.SigningKeysDownloads);
        }

        [Fact]
        public async Task AcceptTokenSignedWithNewKeyAfterRejectingItOnce()
        {
            RsaSecurityKey oldKey = CreateKey("key1");
            RsaSecurityKey newKey = CreateKey("key2");
            IdentityServerDocuments documents = new(oldKey);
            ClientCredentialsAuthorizationMiddleware middleware = CreateMiddleware(documents);
            await middleware.Invoke(CreateHttpContext("Bearer " + CreateToken(oldKey)));
            documents.SigningKey = newKey;
            Func<Task> funcInvoke = async ()
                => await middleware.Invoke(CreateHttpContext("Bearer " + CreateToken(newKey)));

            await Assert.ThrowsAsync<UnauthorizedAccessException>(funcInvoke);
            await documents.SigningKeysDownloaded(2, TestContext.Current.CancellationToken);
            await InvokeUntilAccepted(funcInvoke, TestContext.Current.CancellationToken);
        }

        private static async Task InvokeUntilAccepted(Func<Task> funcInvoke, CancellationToken cancellationToken)
        {
            while (true)
            {
                try
                {
                    await funcInvoke();

                    return;
                }
                catch (UnauthorizedAccessException)
                {
                    await Task.Delay(20, cancellationToken);
                }
            }
        }

        private static ClientCredentialsAuthorizationMiddleware CreateMiddleware()
           => new(
               (c) => Task.CompletedTask,
               new ClientCredentialsAuthorizationOptions { AuthorityUrl = AuthorityUrl, Scope = Scope });

        private static ClientCredentialsAuthorizationMiddleware CreateMiddleware(
            IdentityServerDocuments documents,
            RequestDelegate next = null)
            => new(
                next ?? (_ => Task.CompletedTask),
                new ClientCredentialsAuthorizationOptions { AuthorityUrl = AuthorityUrl, Scope = Scope },
                documents);

        private static RsaSecurityKey CreateKey(string keyId)
            => new(RSA.Create(2048)) { KeyId = keyId };

        private static string CreateToken(RsaSecurityKey key)
            => new JwtSecurityTokenHandler().CreateEncodedJwt(
                AuthorityUrl,
                Scope,
                null,
                DateTime.UtcNow.AddMinutes(-1),
                DateTime.UtcNow.AddMinutes(5),
                DateTime.UtcNow.AddMinutes(-1),
                new SigningCredentials(key, SecurityAlgorithms.RsaSha256));

        private static HttpContext CreateHttpContext(string authHeader = null)
        {
            HttpContext context = new DefaultHttpContext();
            if (authHeader != null)
            {
                context.Request.Headers[HeaderNames.Authorization] = authHeader;
            }
            return context;
        }

        private sealed class IdentityServerDocuments(RsaSecurityKey signingKey) : IDocumentRetriever
        {
            public RsaSecurityKey SigningKey { get; set; } = signingKey;

            public int DiscoveryDownloads { get; private set; }

            public int SigningKeysDownloads { get; private set; }

            public async Task SigningKeysDownloaded(int times, CancellationToken cancellationToken)
            {
                while (SigningKeysDownloads < times)
                {
                    await Task.Delay(20, cancellationToken);
                }
            }

            public Task<string> GetDocumentAsync(string address, CancellationToken cancel)
            {
                if (address == JwksUri)
                {
                    SigningKeysDownloads++;
                    JsonWebKey key = JsonWebKeyConverter.ConvertFromRSASecurityKey(
                        new RsaSecurityKey(SigningKey.Rsa.ExportParameters(false)) { KeyId = SigningKey.KeyId });

                    return Task.FromResult(JsonSerializer.Serialize(
                        new { keys = new[] { new { kty = key.Kty, kid = key.Kid, n = key.N, e = key.E } } }));
                }

                DiscoveryDownloads++;

                return Task.FromResult(JsonSerializer.Serialize(new { issuer = AuthorityUrl, jwks_uri = JwksUri }));
            }
        }
    }
}
