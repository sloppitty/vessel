using Vessel.Domain.Workspace;

namespace Vessel.Application.Activity;

/// <summary>
/// Issue #183: the part of one account's facts that one operation's partition can depend on, so expanding an Activity row
/// aggregates that part instead of the account's whole history. Partitions key on a native market or a canonical contract,
/// and the identity rule pairs them through every fact naming both (fills, funding settlements, leverage observations and
/// snapshot positions), so the slice is the connected set of contracts and native markets reached from the operation's
/// contract. Omission markers and the account's observations are read whole (they are few). The caller still checks the
/// operation it finds against the stored list row and falls back to the account's aggregate when they differ.
/// </summary>
public static class ActivitySlice
{
    /// <summary>The canonical contracts and native markets connected to <paramref name="contractId"/> through these pairs.</summary>
    public static (HashSet<string> Contracts, HashSet<string> Natives) Component(IEnumerable<(string ContractId, string? VenueContractId)> pairs,
        string contractId)
    {
        var all = pairs.Distinct().ToList();
        var contracts = new HashSet<string>(StringComparer.Ordinal) { contractId };
        var natives = new HashSet<string>(StringComparer.Ordinal);
        for (var grown = true; grown;)
        {
            grown = false;
            foreach (var (contract, native) in all)
            {
                if (!contracts.Contains(contract) && (native is null || !natives.Contains(native))) continue;
                grown |= contracts.Add(contract);
                if (native is not null) grown |= natives.Add(native);
            }
        }
        return (contracts, natives);
    }

    /// <summary>Whether a fact on this market lies in the component.</summary>
    public static bool Contains(HashSet<string> contracts, HashSet<string> natives, string contractId, string? venueContractId) =>
        contracts.Contains(contractId) || venueContractId is not null && natives.Contains(venueContractId);

    /// <summary>The slice of in-memory facts (for stores that hold their facts in memory), by the same rule as the database read.</summary>
    public static ActivityFacts Of(ActivityFacts facts, Guid accountId, string contractId)
    {
        var accounts = facts.Accounts.Where(a => a.Id == accountId).ToList();
        var snapshots = facts.Snapshots.Where(s => s.AccountId == accountId).ToList();
        var (contracts, natives) = Component(facts.Fills.Where(f => f.AccountId == accountId).Select(f => (f.ContractId, f.VenueContractId))
            .Concat(facts.FundingPayments.Where(p => p.AccountId == accountId).Select(p => (p.ContractId, p.VenueContractId)))
            .Concat(facts.LeverageObservations.Where(o => o.AccountId == accountId).Select(o => (o.ContractId, o.VenueContractId)))
            .Concat(snapshots.SelectMany(s => s.Positions).Select(p => (p.ContractId, p.VenueContractId))), contractId);
        bool In(Guid account, string contract, string? native) => account == accountId && Contains(contracts, natives, contract, native);
        var fills = facts.Fills.Where(f => In(f.AccountId, f.ContractId, f.VenueContractId)).ToList();
        var ids = fills.Select(f => f.Id).ToHashSet();
        return new ActivityFacts(accounts, fills, snapshots, facts.FillPlayIds.Where(p => ids.Contains(p.Key)).ToDictionary(p => p.Key, p => p.Value))
        {
            FundingPayments = facts.FundingPayments.Where(p => In(p.AccountId, p.ContractId, p.VenueContractId)).ToList(),
            FundingStates = facts.FundingStates.Where(s => s.AccountId == accountId).ToList(),
            LeverageObservations = facts.LeverageObservations.Where(o => In(o.AccountId, o.ContractId, o.VenueContractId)).ToList(),
            Omissions = facts.Omissions.Where(m => m.AccountId == accountId).ToList(),
            Revision = facts.Revision
        };
    }
}
