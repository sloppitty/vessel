using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Vessel.Tests;

public sealed class OwnerScopeArchitectureTests
{
    [Fact]
    public void Background_work_never_creates_an_unassigned_scope()
    {
        foreach (var path in Sources().Where(p => p.Contains("/Vessel.Worker/", StringComparison.Ordinal) ||
                     p.Contains("/Vessel.Messaging/", StringComparison.Ordinal) ||
                     Path.GetFileName(p).StartsWith("Monitor", StringComparison.Ordinal)))
        {
            var source = File.ReadAllText(path);
            Assert.DoesNotMatch(@"\b(IServiceScopeFactory|CreateScope|CreateAsyncScope)\b", source);
        }
    }

    [Fact]
    public void Query_filters_are_never_bypassed()
    {
        foreach (var path in Sources()) Assert.DoesNotContain("IgnoreQueryFilters", File.ReadAllText(path));
    }

    [Fact]
    public void Ownerless_sql_is_an_explicit_reviewed_inventory()
    {
        // SQL text hashes make an added statement (even in an approved file) require an inventory review.
        // Schema migrations are separately reviewed DDL, not runtime owner-scope bypasses.
        // Advisory locks on owner-derived or previously owner-validated entity keys are inventoried too.
        // OwnerlessSqlClassifier decides which literals are SQL and which fall inside its small owner-safe subset.
        // To add an entry, review the statement's scope, then copy its path|hash from this assertion's message.
        string[] reviewed =
        [
            // Revision-only read: exact assigned owner parameter inside a repeatable-read snapshot; absent means revision zero. One
            // statement keys the Activity cache, records the facts' revision and fences the funding evidence (Phase 2, item 9b).
            "Vessel.Persistence/ActivityStore.cs|08a1101a79e200d777d5e4522b439ba98b623fbb041a53711f81903b421df984",
            // Issue #107: the same row's facts and execution revisions for the exact assigned owner parameter, inside the cache
            // reader's repeatable-read snapshot; an absent row reads both as zero.
            "Vessel.Persistence/ActivityStore.cs|afdb817bb704ceedd3cd9a7edd70502741a83e177c4806fefad3f27b9dda4ccf",
            "Vessel.Api/EvidenceCopyCommand.cs|c9b34ee7f02a2f083c971b5bcfd2b6dfb239af4970d91d8e56dc616d55a3d9c4",
            // Offline evidence copy: read-only transaction mode for its metadata read; touches no rows.
            "Vessel.Api/EvidenceCopyCommand.cs|6c20e5345ee8028f61cc0541aeb60699e5cffa99c8f79ff7f8c62b0a8dad1837",
            // Server-wide identity invitations: atomic use consumption by code hash, expiry and remaining uses.
            "Vessel.Identity/IdentityService.cs|c26ffac165c6420b5dab892b98bdc6fffed4d9b01eb5f98c3e15838abdc753aa",
            // Identity-schema advisory lock only; the raw literal keeps its quoted suffix inside the SQL hash.
            "Vessel.Identity/IdentityTransaction.cs|412856c9009c100267bcaed2ee98f7bd0fadcb134bbb68fd42b5070d64427a34",
            // Identity-schema user row lock by parameterized user ID; no journal tables are accessed.
            "Vessel.Identity/IdentityTransaction.cs|e4012de46b9a1236d2044f1cb200566ccf1334562c5e9f4aecdf08440632800b",
            // Issue #99: the listening connection names its channels from current_schema(), LISTENs on them and pings
            // with SELECT 1; the outbox's pg_notify carries IDs and a type only. None of them reads or writes a row.
            "Vessel.Messaging/PostgresNotificationListener.cs|42b6ac98a192cffe0d1cb81a15b69c40cf518b94c75d58b43ebaf6628d82b990",
            "Vessel.Messaging/PostgresNotificationListener.cs|d665803d10e6551a5bbad585806cd484e51be212f7b725a99320d192c143b216",
            "Vessel.Messaging/PostgresNotificationListener.cs|e004ebd5b5532a4b85984a62f8ad48a81aa3460c1ca07701f386135d72cdecf5",
            "Vessel.Persistence/Events/VesselNotifications.cs|42e668dabd3932eff7ae6cd00f7feded6c34f7f4c491eb942203ccc7bb85cdd3",
            "Vessel.Persistence/DiaryStore.cs|c020f566091297d43f5450ac02e794b1ea045d677575f85160310daa91b8fe9b",
            "Vessel.Persistence/Events/EventRetention.cs|05f8fdd414fdbae35682179a42f93c4155253edbfa66a0cbc539f9699a93bc96",
            "Vessel.Persistence/Events/EventStreamEpoch.cs|6b5c6a08e6efcc41d3867d722197a1f8c7afed5900c702f3305cd90c32078937",
            "Vessel.Persistence/Events/Subscriptions/EventCatchUp.cs|7225f3f3ae3c860c6e54be3ec2ae2d6512c0728b4ac7d97355722ffff8a5fed6",
            "Vessel.Persistence/Events/Subscriptions/EventDispatcher.cs|7225f3f3ae3c860c6e54be3ec2ae2d6512c0728b4ac7d97355722ffff8a5fed6",
            "Vessel.Persistence/Events/Subscriptions/EventReceiptAdmin.cs|7225f3f3ae3c860c6e54be3ec2ae2d6512c0728b4ac7d97355722ffff8a5fed6",
            "Vessel.Persistence/Events/Subscriptions/SubscriptionProgress.cs|29f0701052dbb3611ea20ace64fc9d2907dbdaedc4d05debf78bdb149406d60c",
            "Vessel.Persistence/Events/Subscriptions/SystemEventSubscriptionStore.cs|29f0701052dbb3611ea20ace64fc9d2907dbdaedc4d05debf78bdb149406d60c",
            "Vessel.Persistence/Events/Subscriptions/SystemEventSubscriptionStore.cs|33eb5f4699ea96d9ad88233bdce435edf6aac8de7ad25117b6e0983e0b899441",
            "Vessel.Persistence/Events/Subscriptions/SystemEventSubscriptionStore.cs|3cee12e62179e1aadd9bfcb5c7637482f84fa2b9659157b483e1643147ede685",
            "Vessel.Persistence/Events/Subscriptions/SystemEventSubscriptionStore.cs|c208652efd5fa6ecf778cf7f9cad719648b4c8377d222db0aba9bb202854a90f",
            "Vessel.Persistence/Events/Subscriptions/SystemEventSubscriptionStore.cs|d861bf11b70ccc91d89b833f9d76ac9e59c6ce1b5ec881e11eaa6b15fe07ba1a",
            "Vessel.Persistence/EvidenceStore.cs|c020f566091297d43f5450ac02e794b1ea045d677575f85160310daa91b8fe9b",
            // Phase 2, item 13: the per-Play projection lock; its key carries the scope's owner and a Play ID that the owner-
            // filtered read just found. It accesses no rows.
            "Vessel.Persistence/Search/PlaySearchProjection.cs|c020f566091297d43f5450ac02e794b1ea045d677575f85160310daa91b8fe9b",
            // Sol round 1 on item 13: key-share locks on the Plays being projected; "OwnerId" = the scope's owner is a top-level
            // conjunct beside "Id" = ANY(an ID array parameter), which the classifier does not parse. Single table, no writes.
            "Vessel.Persistence/Search/PlaySearchProjection.cs|3c3df6d32a88e97cc2fa98dee330ad891f6c72327dddf8979b87c119ed052c41",
            // Paper settings serialize by the assigned journal owner's advisory key; no owner rows are bypassed.
            "Vessel.Persistence/PaperStore.cs|ca35ce83e5046ca71b824a5e1463e632f7a8a1da5a1d567b9cbd4c62cf33a4d3",
            // Exact capital aggregates explicitly bind owner+account; suspended exposure correlates that owner's Play facts.
            "Vessel.Persistence/PaperStore.cs|03709fdf8f9f4ee1c8ac2bc0eff423494c13010ee2d3d8f01038e080312b4737",
            "Vessel.Persistence/PaperStore.cs|08d7fae2990f586cb97eda7d7b88003197c70bfdbcc6cea9c4e121d2ae85e800",
            // One snapshot of paper balances: outer account is assigned-owner filtered; every lateral aggregate correlates owner+account.
            "Vessel.Persistence/WorkspaceStore.Paper.cs|d536769e0d360a5190b0e2a654164db45c584b6035d845183f94a9538cccfb7e",
            // Paper schema probe returns no rows; the scheduler's sole global acquire/release protects shared public reads.
            "Vessel.Worker/PaperScheduler.cs|836ebdb2b79c67541fb7174785661d0bb001697ceeee2ce7e06a2a15ca0b2f5b",
            "Vessel.Worker/PaperScheduler.cs|5553fefce46ca5daf07aa5e90a20bae242e0cf92c34cbaec98217b8b48a581d1",
            "Vessel.Worker/PaperScheduler.cs|977d0760f4aac902b870946f7815ec72dd13e5590886281f3dbf0dc207acf752",
            // Shared venue admission (trk #187: keyed by the account's venue): the same server-wide advisory keys as the real
            // monitor, try-locked and released by a venue-ID parameter with no rows; only a global lease count per venue is read.
            "Vessel.Worker/PaperScheduler.cs|49036c57010a11d2f48763d7135bce0faaff29e47238303883074844cddf1664",
            "Vessel.Worker/PaperScheduler.cs|3e48c1aee4dff395c2739669872090d4d0d5951f1f3a28a4a36d04f86177b10d",
            "Vessel.Worker/PaperScheduler.cs|8568711d4ad98425fd25254d37c0559825c18611ac08a51404071d286dc1cf70",
            // System discovery returns owner IDs only, including every notification table and suspended owners.
            "Vessel.Persistence/JournalOwnerInventory.cs|5b331c2e2976398122197f9609eb633e348703851c0d1c70e635bb2a344a75cd",
            // Notification paging assembles both statements with the constant `visible` fragment, which
            // includes n.owner_id=@owner; parameters always bind the current scope's owner.
            "Vessel.Persistence/Notifications/NotificationStore.cs|d03c88d4e53ec73a5f089f774c05085e0223717c18d88d256fe7b673ca4ec6c7",
            "Vessel.Persistence/Notifications/NotificationStore.cs|d30491db273f29ecb15d7b278b9db3d849a3e75af4d2d5cbad9aef0e1a5807c8",
            // Advisory key is prefixed with the scope's owner GUID; it accesses no owner rows.
            "Vessel.Persistence/Notifications/NotificationStore.cs|24e428e35918edb014abb289e0a62af4270d36e3b2494a023e892e5068fb1ed2",
            // System-only notification health: the newest deployment heartbeat, no owner rows or owner transaction.
            "Vessel.Persistence/Notifications/NotificationWorkerState.cs|1de4c20687c6f17e228a027102024d6cb522c0cff2fe392a9120a36590538e07",
            "Vessel.Persistence/Notifications/NotificationWorkerState.cs|f75cf6a3ee0394344375a8242df94a8756058aa8f107353fef28663d45c69553",
            // Retention discovery returns only notification cursor/source owner IDs in bounded index-keyset pages.
            // No journal facts, owner directory or status filter: suspended owners' derived alerts still expire.
            "Vessel.Persistence/Notifications/SystemNotificationStore.cs|4cf27d1a1a94c5bc022ecda2a317013fd1e76b1f37682a7ed6550510acd42dc7",
            // Not SQL: server-authored notification title beginning with the word "Update".
            "Vessel.Application/Notifications/NotificationComposer.cs|fb59481d31b3a452f939961f54a0da2ba0ebfb1c04c24b7cd273dcf14f79c639",
            "Vessel.Persistence/PlayStore.cs|c020f566091297d43f5450ac02e794b1ea045d677575f85160310daa91b8fe9b",
            "Vessel.Persistence/WorkspaceStore.cs|c020f566091297d43f5450ac02e794b1ea045d677575f85160310daa91b8fe9b",
            // B2: reviewed system discovery/state, transactional venue count and budget-lock statements.
            "Vessel.Persistence/MonitorStore.cs|11fb326c24d434a2b59624a7e4a796561d98ef3e2291f2682033d47b113996e3",
            "Vessel.Persistence/MonitorStore.cs|5d0a1ed4c9cf1315a1cb064478718b843e28efcb64c8bb63578411302ca9e1be",
            "Vessel.Persistence/MonitorStore.cs|2b6dd27282cdf69a0bfa64cbc1a4de96621d46d16d63d39f96373947271daf1d",
            // Shared try-lock on the server-wide paper read key (venue ID parameter) to count that read; it accesses no rows.
            "Vessel.Persistence/MonitorStore.cs|5f5e27450a2a91d56a93a03e774180c19bad8fdeec64b5f88ed09381e16d09ac",
            // System due-candidate discovery (§9.1): keys only, every owner in (due, owner, account) order with no per-owner
            // cut; each claim then rechecks status, deadlines and budgets inside that owner's scope. These three also skip a
            // venue the shared request budget holds (trk #185, server_venue_budgets by venue ID, no owner rows).
            "Vessel.Persistence/SystemMonitorStore.cs|994220143309a9c13f7d500ad58e604f8c3847662ee4358ff21af01ec031f4b4",
            // Phase 2, item 6b: due backfill discovery, keys only in (due, owner, account) order after the scheduler's
            // continuation (item 9c, Sol round 1); each claim rechecks the owner's status, the account's run, pacing,
            // deadlines and budgets inside that owner's scope.
            "Vessel.Persistence/SystemMonitorStore.cs|276095ab87cb60f28ae677c86386fecb25b08cd4f17272263a6d5ce2cc6bd1fc",
            // Phase 2, item 9c: due scheduled-funding discovery, keys only in (due, owner, account) order after the
            // scheduler's continuation, joined on the composite owner keys; each claim rechecks the owner's status,
            // eligibility, the account's run and due check, pacing, deadlines and budgets inside that owner's scope.
            "Vessel.Persistence/SystemMonitorStore.cs|8427e01a265cf2d801be3057dcd39f4b83f2572477a4559869cb6d9b29ae558c",
            "Vessel.Persistence/ServerStateStore.cs|40c74c937dd0eb512282090d98087bea4726000d71185d726dbbdd89e80b5b51",
            "Vessel.Persistence/ServerStateStore.cs|4de6036152e376cb02952ca7410a4db74f2a434f16091e168cf64995f90293f8",
            "Vessel.Persistence/ServerStateStore.cs|ee73f5478e13936ed833caed3737b495efb924b2d70cbf4c9d46ca0f8ff1593a",
            "Vessel.Persistence/ServerStateStore.cs|c477ef386b9f9cae29887d69c0d3e2337b17906460cae10fdc8d2e989fd4b5dd",
            "Vessel.Persistence/ServerStateStore.cs|e6dc41ee45eddfeaad9785f33c42534223f79ae4627170351a604402d4b9f9fb",
            // trk #185: the server-wide budget hold of a venue (venue-ID parameter), read and raised on the server-state pool.
            "Vessel.Persistence/ServerStateStore.cs|1db6fbe27b6a9ceea8015943e71096bfabe3d7b6eca85ce2c2f23facbafa5284",
            "Vessel.Persistence/ServerStateStore.cs|45496447d5058fc18af287b7e912f43f23839e3e54e3b3a7ca5b53d5e4de4e85",
            // trk #185: the server-wide venue budget bucket, by a venue-ID parameter, and that venue's server deadline. No
            // owner table or owner row; autocommit on the server-state pool, never an owner's transaction.
            "Vessel.Persistence/VenueBudgetStore.cs|56459f542cf5ae555d33f8225468a11817374ca4123691fba392404f410150de",
            // Reviewed outside the classifier's owner-safe subset (joins, subqueries, CTEs, OR inside AND-ed groups):
            // Run grouping: e.owner_id=@owner; cursor, subscription and sources join on e.owner_id (by run_id since #178).
            "Vessel.Persistence/Notifications/NotificationStore.cs|b3012ae18f7a50c1131baee4f1f15be7c20321a6014cd5271ed57965343bbb47",
            // Subject sources: CTE and s are owner-filtered; deliveries join on s.owner_id; the OR is inside an AND.
            "Vessel.Persistence/Notifications/NotificationStore.cs|09e99dedd0ebc3ed0fd43879379b208412b3bb5c3cf6847ded4ae49ed30c57e6",
            // Feed head: every scalar subquery filters owner_id=@owner.
            "Vessel.Persistence/Notifications/NotificationStore.cs|2773ae6d4cdb7845facddffd5856a71263426fdc752a68e1bd4f44fa7f46d1c6",
            // Feed page: the owner-scoped head plus a lateral d.owner_id=@owner page; Delivery is a constant column list.
            "Vessel.Persistence/Notifications/NotificationStore.cs|0447aee1702f9d12a32335189601f64e98c4cba9ea5e12d3aad8e11cc451b74c",
            // Popup claim: d.owner_id=@owner, n joins on d.owner_id, the account check on n.owner_id; OR is inside an AND.
            "Vessel.Persistence/Notifications/NotificationStore.cs|701bb1eb0d25c2ba12c391c67efa2f996f33f1a9c440ef6dea56fdd9847c6d2f",
            // One notification: n.owner_id=@owner; deliveries join on n.owner_id.
            "Vessel.Persistence/Notifications/NotificationStore.cs|b3a64abaf89b3ff014c7a7db36171e5ce8a1adb2feda5106539f507b1f59dc20",
            // Source pruning: the outer DELETE and its IN subquery both filter owner_id=@owner.
            "Vessel.Persistence/Notifications/NotificationStore.cs|2f165406dc9dd09ccca2c08e50ea368150c79d3efea3bc9cf216b3a5ac64f5ed",
            // Hub status: s.owner_id=@owner; the failed-receipt count is tied to s.owner_id.
            "Vessel.Persistence/Notifications/NotificationStore.cs|4b9c27cf5cada1fb1df64cd2b3590b64506baea367f0555f1a45116767585964",
            // State transition: every CTE and UPDATE filters @owner; callers pass constant predicates without OR.
            "Vessel.Persistence/Notifications/NotificationStore.cs|812e4f088a8cc88b291dc898a7ec138bd582ce4568a2579665d21c5fa1820900",
            // Notification deletion: every CTE, the DELETE and the cursor UPDATE filter @owner; constant predicates.
            "Vessel.Persistence/Notifications/NotificationStore.cs|d9cf24a27ca571ff67c90187a6f9ac0512de8b83c3b162e873b8fc2df51d352e",
            // Retention window: the CTE filters owner_id=@owner; the outer SELECT reads only that CTE.
            "Vessel.Persistence/Events/EventRetention.cs|08fe953a5aedb2f335f11e49a1484ed16e06953c61bf3e16b299d98429aa429f",
            // Lagging mark: UPDATE filters owner_id=@owner; the OR is inside a CASE in SET.
            "Vessel.Persistence/Events/EventRetention.cs|baa2742c79784d8c8358bae309148a6a222739eedec5632d01cbb6ab86ae1b7a",
            // Retention delete: the DELETE and its IN subquery filter owner_id=@owner; the cursor joins on e.owner_id.
            "Vessel.Persistence/Events/EventRetention.cs|07afcada101f2d867340f052fda079475f56d49cc4e9a936ea79990cc6d464c8",
            // History page: cursor CTE and lateral events both filter owner_id=@owner; the OR is inside an AND.
            "Vessel.Persistence/Events/VesselEventHistory.cs|b5665061b04cde94495b8ab29722016ac1f25809c2f51a7f0d664d0a128d67b2",
            // Baseline: inserts @owner, then copies fills filtered f."OwnerId"=@owner with their own owner ID.
            "Vessel.Persistence/Events/VesselEventStore.cs|bbd78e67366c7700f8a49fab2a2c49dd16e4575d8df18f138c55aaa8259e5a57",
            // Catch-up scan: e.owner_id=@owner; subscription, cursor and receipts are tied to e.owner_id.
            "Vessel.Persistence/Events/Subscriptions/EventCatchUp.cs|951e3b3f0227f410c60234b5f6e650f3fde160d4782b5ed176f7e2dac488c60e",
            // Retry scan: r.owner_id=@owner; events and cursor join on r.owner_id.
            "Vessel.Persistence/Events/Subscriptions/EventCatchUp.cs|84dc3ad7952f911dc1079b72f343a76c32a154378a8959a11f78676f5c066e66",
            // Progress lock: s.owner_id=@owner; the cursor left-joins on s.owner_id.
            "Vessel.Persistence/Events/Subscriptions/EventCatchUp.cs|9518a2aa6c8732ff7d3ca41b587e42fd5ae8d5f74b76c3202f5e0b9a340e95fe",
            // Next unsettled event: e.owner_id=@owner; the receipt check is tied to e.owner_id.
            "Vessel.Persistence/Events/Subscriptions/EventCatchUp.cs|8ddd536c65505a48351e71b2df4f0160a0cd00256bc87d5d242bc2978d17719b",
            // Event lookup: e.owner_id=@owner; the cursor joins on e.owner_id.
            "Vessel.Persistence/Events/Subscriptions/EventDispatcher.cs|4d51b73db92ca8222bb6e5c31c9068de49820feac9cf1b469b3b9a1176b585d2",
            // Receipt lock: owner_id=@owner; the hole is the constant " SKIP LOCKED" suffix or empty.
            "Vessel.Persistence/Events/Subscriptions/EventDispatcher.cs|d5040693d4d45e4d8a3f3f26a8773b607a8ac68738ff73c5de06e6c0ed14ad97",
            // Receipt retry: rows match (owner, subscription, event) tuples selected with f.owner_id=@owner.
            "Vessel.Persistence/Events/Subscriptions/EventReceiptAdmin.cs|4fbcf294925800f60955937ecc536ad840bed216eb1a48435abfaee39d2f3402",
            // Subscription list: s.owner_id=@owner; receipt counts are tied to s.owner_id.
            "Vessel.Persistence/Events/Subscriptions/EventSubscriptionRegistry.cs|f028bd9900a04eb2f5dba91ffb25a20286a61cb7cec2ae79ceb140cfbfb7c10e",
            // Progress row: inserts @owner from the server-wide registration and the owner's own retention floor.
            "Vessel.Persistence/Events/Subscriptions/SubscriptionProgress.cs|6a6e7519684ffb58f2e2cf0a0af6c1baf38c72a25cd1c8174919b0c641bd0b3c",
            // Fail-closed rule (quoted identifiers are never exempt); each is single-table with "OwnerId" = the scope owner:
            // Open-play lock: plays by "AccountId" and "OwnerId" = db.CurrentOwnerId, real mode and a constant status list (Unresolved when settling).
            "Vessel.Persistence/ExecutionStore.cs|95a972ad76be70f47e94ff36bb33b3663f8b466b0c0e8a0de0fa503ba9cd944e",
            // Account row lock: "Id" and "OwnerId" = db.CurrentOwnerId.
            "Vessel.Persistence/ExecutionStore.cs|f893e1f76d22fb36ed9f16200cec96625e462cf6930d1e287e08257755036a55",
            "Vessel.Persistence/MonitorDiscrepancyStore.cs|f893e1f76d22fb36ed9f16200cec96625e462cf6930d1e287e08257755036a55",
            "Vessel.Persistence/WorkspaceStore.cs|72ddfb9d33e8a6c0834c1302db460ca114f05c0e3b1259f90146155ed31066aa",
            "Vessel.Persistence/MonitorStore.cs|20cbcb1a165df294219c574b593603de1429eb3b2ab39759ffa060fe820bcae0",
            // Monitor row creation after the owner-scoped account lock: inserts db.CurrentOwnerId; DO NOTHING.
            "Vessel.Persistence/MonitorStore.cs|586395464b82f79dcac1bbfd6571b1768bf9197512283ea27f8c445c917a08dc",
            // Monitor row lock: "AccountId" and "OwnerId" = db.CurrentOwnerId.
            "Vessel.Persistence/MonitorStore.cs|72f44c2fc895a9aac9af3b69284c3867a3c709d0ec01af43510b9184f19d203c",
            // Background claim lock: "Id" and "OwnerId" = db.CurrentOwnerId, FOR UPDATE SKIP LOCKED.
            "Vessel.Persistence/MonitorStore.cs|9e75433b5e6d7481a5eefd45c2235b5eb7866254bf98b31b55fca9d4cfb384e5",
            // Account enabled recheck: "OwnerId"=@owner (db.CurrentOwnerId) and "Id"=@account.
            "Vessel.Persistence/Notifications/NotificationStore.cs|9c7e4f9996ff9f771794a22d8ef4a53be2aa1826be74fb2d5a4524b050a3832b",
            // Play row lock: "Id" and "OwnerId" = db.CurrentOwnerId.
            "Vessel.Persistence/PlayStore.cs|92f5878e0e7c1be5bfd533b89b1af2f1d7c245edb9c8fc3f6981d2b3541b3f7d",
            // First sizing row: initial.OwnerId is checked equal to db.CurrentOwnerId just before; DO NOTHING.
            "Vessel.Persistence/SizingStore.cs|a9ceddf772233bbe66f61445850ce916446ce6f3013950049716c2e75596eaf5",
            // Risk settings first write: the current owner's row only, inserted then locked FOR UPDATE, like sizing settings.
            "Vessel.Persistence/RiskStore.cs|24f46de69ab4d3902c2b6df44d48bd4fe30691666e6e9fe239bfd3b5bd21f7cb",
            // Reporting settings first write (Phase 2, item 2): initial.OwnerId is checked equal to db.CurrentOwnerId just before;
            // DO NOTHING, then the current owner's row is locked FOR UPDATE, like risk settings.
            // Market source toggle: both statements bind the owner, checked against the current owner just before.
            "Vessel.Persistence/MarketSourceStore.cs|66c09d4ae89fff1f3bf0dd14ef42135fa27e28069ba68d0eee67d014e5322c77",
            "Vessel.Persistence/MarketSourceStore.cs|aaa97194d2fc5012bcd0e87f528e642c8c47eef367a91dc2d6440c1a09be4b41",
            "Vessel.Persistence/ReportingStore.cs|1bae790ca809f53b6019e15a5181d427f9f8b144aaf89687de2f686e8ae90e79",
            // Portfolio row lock and its member accounts: "Id"/"PortfolioId" and "OwnerId" = db.CurrentOwnerId.
            "Vessel.Persistence/WorkspaceStore.cs|0c09a808bbe318f68eea1bda7d6dae1ac6ae5f56b4e988575a2787a457df5d2a",
            "Vessel.Persistence/WorkspaceStore.cs|029e4ce40dd7db519f675a99000b2f0e8cde631a8dd888f38f14cfd2f9e09a80",
            // Fail-closed false positives (prose that starts with a command word or holds "--" and one):
            // Not SQL: evidence-copy usage text (its "--source" option and the word "copy").
            "Vessel.Api/EvidenceCopyCommand.cs|cc48784ef9d9c5cdefe99d0627f044cd8a55dde3de8798853acabe2e8d60b024",
            // Not SQL: evidence-copy console messages beginning with "Copy".
            "Vessel.Api/EvidenceCopyCommand.cs|1fa96c1ca5ae47fff04b7b5ed6fdd6877aeb6ffaa19a7a232f7fe75f1f80643b",
            "Vessel.Api/EvidenceCopyCommand.cs|8b086bac7175c730c31e07567d55a49b05eab5ca83438af19bf3dd9fa8fe784f",
            "Vessel.Api/EvidenceCopyCommand.cs|cbc5c851f0dc70798f98079151240ea7ac2441729b0d45a86a994572a735efd6",
            // Not SQL: messaging command usage text ("--owner", "--all-owners" and the word "retry").
            "Vessel.Messaging/MessagingCommands.cs|59faf7254cba15bcf6ffb43169eedd7b5f9831dd50fe066f3da8ac0c13b47c94",
            // Not SQL: "reset" stream status value and feed cursor parameter name.
            "Vessel.Api/VesselEventEndpoints.cs|01be30bb4a27765c37462e6bf2a0bf8b6c109f9be9d81e6fd56455db1a736a43",
            "Vessel.Persistence/Notifications/NotificationStore.cs|01be30bb4a27765c37462e6bf2a0bf8b6c109f9be9d81e6fd56455db1a736a43",
            // Not SQL: candle query validation message.
            "Vessel.Application/MarketData/CandleService.cs|08cce1536657c12e9fa66fbf50b9df30e9dffdfd13bb6c5c22d81f4dbc0701c0",
            // Not SQL: "refresh" monitor trigger value.
            "Vessel.Application/Monitoring/MonitorCoordinator.cs|d6cc0a088c07683c65cd266860cab8d94b3a1937b17420d9da30ca299c09fb77",
            "Vessel.Domain/Monitoring/MonitorAccount.cs|d6cc0a088c07683c65cd266860cab8d94b3a1937b17420d9da30ca299c09fb77",
            // Not SQL: "close" position-effect constant and RISEx candle field name.
            "Vessel.Domain/Workspace/AccountFacts.cs|310ff200149b44a32f124023d7caba19a1a890763a980606813d3a3d4a085d36",
            "Vessel.Infrastructure/Venues/Risex/RisexReader.cs|310ff200149b44a32f124023d7caba19a1a890763a980606813d3a3d4a085d36",
            // Not SQL: venue fill direction strings "Close Long" and "Close Short".
            "Vessel.Infrastructure/Venues/Hyperliquid/HyperliquidPerpetualReader.cs|980f257a57d5846f41e59e1d79fafb13929ea348e0eae3a28daf7132f4fe286d",
            "Vessel.Infrastructure/Venues/Hyperliquid/HyperliquidPerpetualReader.cs|f074918f528ce6faa19ada092244639377c9eb3603e338a3cb8057b9a2ba2913",
            "Vessel.Infrastructure/Venues/Lighter/LighterReader.Account.cs|980f257a57d5846f41e59e1d79fafb13929ea348e0eae3a28daf7132f4fe286d",
            "Vessel.Infrastructure/Venues/Lighter/LighterReader.Account.cs|f074918f528ce6faa19ada092244639377c9eb3603e338a3cb8057b9a2ba2913",
            "Vessel.Infrastructure/Venues/Risex/RisexReader.cs|980f257a57d5846f41e59e1d79fafb13929ea348e0eae3a28daf7132f4fe286d",
            "Vessel.Infrastructure/Venues/Risex/RisexReader.cs|f074918f528ce6faa19ada092244639377c9eb3603e338a3cb8057b9a2ba2913",
            // Not SQL: design-time DbContext factory error messages.
            "Vessel.Identity/IdentityDbContext.cs|e1b7a668a5e3ab1cf3318d78321688ad059827b7d660f00bda0ac249e2afee69",
            "Vessel.Persistence/VesselDbContextFactory.cs|e1b7a668a5e3ab1cf3318d78321688ad059827b7d660f00bda0ac249e2afee69",
            // Not SQL: check-config usage text ("--Vessel:Key=value" and the word "do").
            "Vessel.Api/ConfigurationCheckCommand.cs|6f6e358b92bc3270c459537fd7bbde77629d8578bedc74d61b2c32eac7bcd8c9",
            // Issue #106: session settings only (lock_timeout/statement_timeout lifted for one transaction, statement or session,
            // and restored); they read and write no rows.
            "Vessel.Persistence/DatabaseLimits.cs|356dcdca767da41cf842c7c389614cc17ed3d6ab3d743c7e15d7b188a4a2ff0f",
            "Vessel.Persistence/DatabaseLimits.cs|a90032ef553cc437ed6894ebdfa82d60cb6a08f03c8e96a0eac47f1d05b95d0d",
            "Vessel.Persistence/DatabaseLimits.cs|b8159ffebcfd73323056211d32d1c29757a6201c0f4db4de61e9d4906f09a0a2",
            "Vessel.Persistence/DatabaseLimits.cs|e06f3c7d027e0dbbbf87e8ee03ee9fd9cfa2633dfb6814e24bbe872c783ef37b",
            "Vessel.Persistence/Events/VesselEventSql.cs|e06f3c7d027e0dbbbf87e8ee03ee9fd9cfa2633dfb6814e24bbe872c783ef37b",
            // Not SQL: paper report coverage prose and the account-move instruction.
            "Vessel.Application/Review/ReviewService.cs|e540123a645048886c64b77cd996b33b11ba772faa86cca3911968a0a364ffde",
            "Vessel.Application/Workspace/WorkspaceService.cs|a1c0bc9961d3e38f15fd9b7b59072f141e41a0ba20319ee201057cfa365c4a81",
            "Vessel.Persistence/WorkspaceStore.cs|a1c0bc9961d3e38f15fd9b7b59072f141e41a0ba20319ee201057cfa365c4a81",
            // Not SQL: identity command names "reset-after-restore" and "revoke-sessions".
            "Vessel.Identity/IdentityAdministration.cs|de972956ff71edac782269c6c600a1fd82dc90c14f4363d70e3287828933c5db",
            "Vessel.Identity/IdentityAdministration.cs|d0a010615ff67a2fdcaabb9a9ea71fda1e68f0cb866d887bd960e2daac2ce4e2",
            "Vessel.Identity/IdentityCommands.cs|de972956ff71edac782269c6c600a1fd82dc90c14f4363d70e3287828933c5db",
            "Vessel.Identity/IdentityCommands.cs|d0a010615ff67a2fdcaabb9a9ea71fda1e68f0cb866d887bd960e2daac2ce4e2",
            // Not SQL: reset-after-restore completion message.
            "Vessel.Identity/IdentityAdministration.cs|05bcbd54e5313ea9342913bae8c9ca458edd7ac36a0dfdcf0493ff7afc0aab60",
            // Not SQL: identity command usage text ("--user", "--address" … and words such as "revoke").
            "Vessel.Identity/IdentityCommands.cs|077a1423296023055128d9ed1c94d99ecfbd28849c50709809d3ca8d2d47489b",
            // Not SQL: the "refresh" source of a fill coverage record (Phase 2, item 6).
            "Vessel.Domain/Monitoring/HistoryCoverage.cs|d6cc0a088c07683c65cd266860cab8d94b3a1937b17420d9da30ca299c09fb77",
            // Issue #108/#182, Activity read model. Refresh claim only: a non-waiting transaction advisory lock keyed by the
            // account, no rows; the account is then read through the owner-filtered context before anything is written.
            "Vessel.Persistence/ActivityReadModel.cs|9b025a9891f5102144ae1fffe865eae7412ee4d71c23ae625cfb2171e0878e62",
            // Issue #182: the payload-less activity.rebuild wake-up a read sends; it reads and writes no rows.
            "Vessel.Persistence/ActivityReadModel.cs|e646911e578a7caeba4d7064645b69486df0b66da918dc07f5146d7a7b4f33da",
            // Issue #182: incremental upserts of a part's changed operations: every row's owner_id is bound to db.CurrentOwnerId,
            // and they run only after the part was read as this owner's (owner_id = @owner AND account_id = @account).
            "Vessel.Persistence/ActivityReadModel.cs|c9c42aee7d5ff4889e9360323798210e64907e8bc79fae88ca69b4a90fa60973",
            "Vessel.Persistence/ActivityReadModel.cs|e4f9ff9e458bcecf30825bcc6bc09d11f29aa18debaed549d173900a74885ab3",
            // Part replacement by account alone: the account was just checked to be the current owner's through the
            // owner-filtered context; a part another owner left before the account moved is replaced, never read.
            "Vessel.Persistence/ActivityReadModel.cs|a146b9131d7b05a14fd76570fa666edf54aff55a7fcb433c0746eb5027063a4b",
            // Binary COPY of the part's operations and their list rows: every row's owner_id is written as db.CurrentOwnerId.
            "Vessel.Persistence/ActivityReadModel.cs|99f3fa6ed8dd4bcb96ff3544355e95135e916b3ed64bd605569c01f75c2a11ea",
            "Vessel.Persistence/ActivityReadModel.cs|f1ea32be2b53a3afe589abbb2d2e198987205a110562c3fc0d34433da0626c01",
            // Issue #183: the stored rows an incremental rebuild compares with, filtered by owner_id = @owner; the spliced text
            // is the constant FactsKeySql (a hash expression over the row's own arrays), never a value.
            "Vessel.Persistence/ActivityReadModel.cs|fd623663a7b5abfd88b4ffee8e8583634369aca0b17b971838065b620f352104",
            // Issue #183: Overview's per-account results and the closed operations sizing and Review score. Every table they
            // read (activity_operations, activity_operation_rows and, in the spliced constant MissingSql, imported_orders) is
            // filtered by owner_id or "OwnerId" = @owner, bound to db.CurrentOwnerId, and the account set comes from the
            // owner-filtered observation read.
            "Vessel.Persistence/ActivityReadModel.cs|d5b965685d07f468ac824b03623e22a92b890281bc59e449e70836a7b90015f3",
            "Vessel.Persistence/ActivityReadModel.cs|362a9427546378c83eba0c57348b63f4d9f88714bb4d1dd8959de5958648d025",
            // Issue #183: one stored operation by key for an expanded row; both joined tables are filtered by owner_id = @owner.
            "Vessel.Persistence/ActivityReadModel.cs|e0e57917838c2db397d54c2057a156d29813f0da400eece9d8949901b64f655c",
            // Not SQL: activity-rebuild/activity-verify usage text ("--apply" and words such as "Reads").
            "Vessel.Api/ActivityReadModelCommand.cs|cd718b2ecc53f3e3e81e58eee5392eaec8e4d20a67df50c5c643afe64497a729",
        ];
        // One entry per distinct path and statement text: repeating an already reviewed literal needs no new review.
        Assert.Equal(reviewed.Length, reviewed.Distinct().Count());
        var actual = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var path in Sources().Where(p => !p.Contains("/Migrations/", StringComparison.Ordinal)))
        foreach (Match literal in OwnerlessSqlClassifier.SourceLiteral.Matches(File.ReadAllText(path)))
        {
            if (!OwnerlessSqlClassifier.LiteralRequiresReview(literal.Value)) continue;
            var sql = literal.Value.TrimStart('$', '@', '"').TrimEnd('"').Trim();
            var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Regex.Replace(sql, @"\s+", " "))));
            actual.Add(Path.GetRelativePath(SourceRoot(), path).Replace('\\', '/') + "|" + hash);
        }
        Assert.True(actual.SetEquals(reviewed),
            "Unreviewed: " + string.Join(", ", actual.Except(reviewed)) + "; stale: " + string.Join(", ", reviewed.Except(actual)));
    }

    private static IEnumerable<string> Sources() => Directory.EnumerateFiles(SourceRoot(), "*.cs", SearchOption.AllDirectories)
        .Where(p => !p.Contains("/obj/", StringComparison.Ordinal) && !p.Contains("/bin/", StringComparison.Ordinal));

    private static string SourceRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Vessel.slnx"))) directory = directory.Parent;
        Assert.NotNull(directory);
        return Path.Combine(directory.FullName, "src");
    }
}
