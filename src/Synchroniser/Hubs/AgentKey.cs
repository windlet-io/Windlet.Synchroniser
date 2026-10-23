using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Contracts;
using Elastic.Clients.Elasticsearch;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using Synchroniser.Platform.Model;

namespace Synchroniser.Hubs;

/// <summary>Whether a key (by its SHA-256 hex) opens this account now.</summary>
public interface IAgentKeys
{
    Task<bool> OpensAsync(string accountId, string apiKeyHash);
}

/// <summary>
/// ONE read by id, as the BaaS checks a key on a route: the account's own profile, in its own partition. Real-time (a key issued a
/// second ago opens), and cheap whatever key a stranger sends: no search across the partitions. A closed account's profile opens to
/// no key, and a shared workspace's never does (a workspace takes no key: its members' agents use their own).
/// </summary>
public sealed class ElasticAgentKeys(Settings settings, ILogger<ElasticAgentKeys> logger) : IAgentKeys
{
    private readonly ElasticsearchClient _client = global::Synchroniser.WorkerGrpc.CreateElasticClient(settings);

    /// <summary>The rule: a person's open account whose current key it is. Never a closed account's, never a workspace's.</summary>
    public static bool Opens(PlatformDoc? profile, string apiKeyHash) =>
        profile is { DocType: DocTypes.UserProfile, ClosedAt: null } doc && doc.Kind != "workspace"
        && !string.IsNullOrEmpty(doc.Hash) && string.Equals(doc.Hash, apiKeyHash, StringComparison.Ordinal);

    public async Task<bool> OpensAsync(string accountId, string apiKeyHash)
    {
        try
        {
            var profile = await _client.GetAsync<PlatformDoc>(accountId, g => g.Index($"{accountId}-{settings.PlatformElasticSearchIndex}"));
            return Opens(profile.Found ? profile.Source : null, apiKeyHash);
        }
        catch (Exception ex)
        {
            logger.LogWarning("Hub key check failed: {Error}", ex.GetBaseException().Message);
            return false;
        }
    }
}

/// <summary>
/// An AGENT on the hub (2026-10-14, Synion.Docs#94): agent-first means an agent hears what changed as a page does, instead of
/// asking again and again. Its account's own key in the <c>X-Api-Key</c> HEADER and the account it opens in <c>X-Tenant-Id</c>
/// (what a BEST route names) — never on the query string, where every proxy would log them. The identity is the account, as a
/// session's subject is: the same groups open to it (its own, and the workspaces its person is a member of), the same ids and
/// event names, never the data. A key revoked or replaced, or its account closed, ends the connections it opened.
/// </summary>
public sealed class AgentKeyHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder, IAgentKeys keys)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "AgentKey";
    public const string Header = "X-Api-Key";
    public const string AccountHeader = "X-Tenant-Id";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue(Header, out var key) || string.IsNullOrWhiteSpace(key))
            return AuthenticateResult.NoResult();
        var account = Request.Headers[AccountHeader].ToString().Trim().ToLowerInvariant();
        if (account.Length is 0 or > 64 || !account.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))
            return AuthenticateResult.Fail($"Name the account the key opens in the {AccountHeader} header.");
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key.ToString()))).ToLowerInvariant();
        if (!await keys.OpensAsync(account, hash))
            return AuthenticateResult.Fail("This key does not open that account.");
        var identity = new ClaimsIdentity([new Claim("sub", account), new Claim("AuthType", SchemeName)], SchemeName);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName));
    }
}
