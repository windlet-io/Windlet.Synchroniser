using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Contracts;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IdentityModel.Tokens;
using NUnit.Framework;
using Synchroniser.Hubs;

namespace Tests;

/// <summary>Hanko's keys on the hub (2026-09-25): a handshake with no keys yet waits for the read in flight.</summary>
public class HankoKeysTests
{
    [Test]
    public void A_handshake_during_the_read_at_start_waits_for_it_rather_than_joining_nothing()
    {
        var key = new RsaSecurityKey(RSA.Create(2048)) { KeyId = "hanko-test" };
        var jwk = JsonWebKeyConverter.ConvertFromRSASecurityKey(key);
        var jwks = JsonSerializer.Serialize(new { keys = new[] { new { kty = jwk.Kty, n = jwk.N, e = jwk.E, kid = jwk.Kid, use = "sig", alg = "RS256" } } });
        var keys = new HankoKeys(new Settings { HankoJwksEndpoint = "http://hanko.test/.well-known/jwks.json" }, new OneClient(new Slow(jwks, TimeSpan.FromMilliseconds(300))),
            NullLogger<HankoKeys>.Instance);

        keys.Refresh();   // what the host does as it starts
        var found = keys.Get("hanko-test").ToList();

        Assert.That(found.Select(k => k.KeyId), Is.EqualTo(new[] { "hanko-test" }), "the pages reconnecting after a deploy are not refused during the read");
    }

    private sealed class Slow(string body, TimeSpan delay) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(delay, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
        }
    }

    private sealed class OneClient(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}
