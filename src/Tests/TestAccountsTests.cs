using System.Text.Json;
using Windlet.Synchroniser.Core;

namespace Windlet.Synchroniser.Tests;

/// <summary>
/// THE LANES' THROWAWAY ACCOUNTS (2026-10-21): a catch-up never rebuilds a test account's read models; live, or within the day, a lane's
/// account is folded.
/// </summary>
public class TestAccountsTests
{
    private static readonly DateTime Start = new(2026, 10, 21, 8, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime LastWeek = Start.AddDays(-7);
    private static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value);
    private static JsonElement Meta(string? tenant, string? correlation) => Json(new Dictionary<string, string?> { ["tenant-id"] = tenant, ["$correlationId"] = correlation });

    [Test]
    public void A_catch_up_skips_an_old_test_accounts_history_and_folds_it_live_or_within_the_day()
    {
        var gate = new TestAccounts(Start);
        var lane = Meta("e2e1a2b3-0000-4000-8000-000000000001", "e2e1a2b3-0000-4000-8000-000000000001");
        var project = Meta("e2e1a2b3-0000-4000-8000-000000000001", "7c1e2d3f-0000-4000-8000-000000000002");
        Assert.That(gate.Skips(false, LastWeek, "ApiKeyGeneratedV1", project), Is.False, "nothing is known before the account's own onboarding");

        gate.Learn("IndividualOnboardedV1", Json(new { Email = "lane-1@example.com" }), lane);
        Assert.That((gate.Skips(false, LastWeek, "IndividualOnboardedV1", lane), gate.Skips(false, LastWeek, "ApiKeyGeneratedV1", project)), Is.EqualTo((true, true)),
            "an old one is skipped while catching up, its every stream");
        Assert.That((gate.Skips(true, LastWeek, "ApiKeyGeneratedV1", project), gate.Skips(false, Start.AddMinutes(-5), "ApiKeyGeneratedV1", project)), Is.EqualTo((false, false)),
            "folded live, and folded while catching up when recorded within the day: a lane running through a restart keeps its account");
    }

    [Test]
    public void A_real_account_whose_id_starts_e2e_is_never_skipped()
    {
        var gate = new TestAccounts(Start);
        var real = Meta("e2e9f9f9-0000-4000-8000-000000000003", null);
        gate.Learn("IndividualOnboardedV1", Json(new { Email = "someone@company.com" }), real);
        Assert.That(gate.Skips(false, LastWeek, "ApiKeyGeneratedV1", real), Is.False, "one in 4096 ids starts e2e: the address decides");
    }

    [Test]
    public void An_organisation_a_test_account_opened_is_skipped_and_one_a_real_account_opened_is_not()
    {
        var gate = new TestAccounts(Start);
        gate.Learn("IndividualOnboardedV1", Json(new { Email = "lane-1@example.com" }), Meta("e2e1a2b3-0000-4000-8000-000000000001", null));
        var organisation = Meta("f96499af-0000-4000-8000-000000000004", "f96499af-0000-4000-8000-000000000004");
        gate.Learn("OrganisationOnboardedV1", Json(new { OwnerId = "e2e1a2b3-0000-4000-8000-000000000001" }), organisation);
        var theirs = Meta("f1c9a7ed-0000-4000-8000-000000000005", "f1c9a7ed-0000-4000-8000-000000000005");
        gate.Learn("OrganisationOnboardedV1", Json(new { OwnerId = "be9e0176-0000-4000-8000-000000000006" }), theirs);
        var unknownOwner = Meta("a1c9a7ed-0000-4000-8000-000000000009", "a1c9a7ed-0000-4000-8000-000000000009");
        gate.Learn("OrganisationOnboardedV1", Json(new { OwnerId = "e2e99999-0000-4000-8000-000000000010" }), unknownOwner);
        Assert.That((gate.Skips(false, LastWeek, "BillingIdentitySetV1", organisation), gate.Skips(false, LastWeek, "BillingIdentitySetV1", theirs), gate.Skips(false, LastWeek, "BillingIdentitySetV1", unknownOwner)),
            Is.EqualTo((true, false, false)), "only an owner known to be a lane's makes its organisation one: an id alone is not enough");
    }

    [Test]
    public void A_test_persons_own_documents_from_a_real_organisation_are_skipped_by_id()
    {
        var gate = new TestAccounts(Start);
        gate.Learn("IndividualOnboardedV1", Json(new { Email = "lane-1@example.com" }), Meta("e2e1a2b3-0000-4000-8000-000000000001", null));
        Assert.That((gate.Skips(false, LastWeek, "e2e1a2b3-0000-4000-8000-000000000001"), gate.Skips(false, LastWeek, "be9e0176-0000-4000-8000-000000000006")),
            Is.EqualTo((true, false)));
    }

    [Test]
    public void A_registration_is_folded_whole_and_an_admin_lanes_administrator_is_skipped_with_or_without_an_address()
    {
        var gate = new TestAccounts(Start);
        gate.Learn("IndividualOnboardedV1", Json(new { Email = "lane-1@example.com" }), Meta("e2e1a2b3-0000-4000-8000-000000000001", null));
        var claim = Meta("e2e1a2b3-0000-4000-8000-000000000001", "c6aff50d-0000-4000-8000-000000000007");
        Assert.That((gate.Skips(false, LastWeek, "RegistrationApprovedV1", claim), gate.Skips(false, LastWeek, "RegistrationClaimedV1", claim)), Is.EqualTo((false, false)),
            "its request names no tenant and is folded: the rest is too, or it would stay pending");

        gate.Learn("AdminRegistrationApprovedV1", Json(new { AdminId = "e2e-admin-bf78c3a6", AdminEmail = (string?)null }), Meta(null, "c6aff50d-0000-4000-8000-000000000008"));
        Assert.That((gate.Skips(false, LastWeek, "AdministratorEnrolledV1", Meta(null, "e2e-admin-bf78c3a6")),
                     gate.Skips(false, LastWeek, "AdminRegistrationClaimedV1", Meta(null, "e2e-admin-bf78c3a6"))), Is.EqualTo((true, false)));
    }
}
