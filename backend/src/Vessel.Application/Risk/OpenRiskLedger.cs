using Vessel.Application.Plays.Execution;
using Vessel.Domain.Monitoring;
using Vessel.Domain.Numerics;
using Vessel.Domain.Plays;

namespace Vessel.Application.Risk;

/// <summary>What open risk reads of a Play's executions: its linked ledger or its manual ledger, as <see cref="OpenRiskFacts"/>.</summary>
public static class OpenRiskLedger
{
    /// <summary>
    /// A Play's linked executions from its ledger (<see cref="PlayLedgerBuilder"/>). Executions not all known (a linked order
    /// not stored or missing executions) leave risk unknown, and so does a split order's unallocated execution. Whether a
    /// fill contradicts its role depends on the plan measured, saved or edited: the service decides.
    /// </summary>
    public static OpenRiskFacts Linked(Play play, PlayLedgerResult ledger, MonitorCoverage? coverage)
    {
        var problem = ledger.UnallocatedOrders.Count > 0 ? OpenRiskCalculator.UnallocatedExecution
            : !ledger.Complete ? OpenRiskCalculator.MissingExecutions : null;
        var executions = ledger.Ledger.Own.Select(fill => new RiskExecution(fill.Role, fill.Role == OrderLinkRole.Exit ? null : fill.EntryId,
            fill.LevelId, fill.Fill.Quantity, fill.Fill.Price) { Fill = fill.Fill }).ToList();
        // What an executed stop still rests for comes from its orders as the venue reported them (#117). An order that is not
        // stored has no such facts; it already left the result incomplete.
        var stopOrders = ledger.Orders.Where(l => l.Order is not null && l.Link is { Role: OrderLinkRole.Stop, EntryId: not null, LevelId: not null })
            .Select(l => new RiskOrder(l.Link.EntryId!, l.Link.LevelId!, l.Order!.Status, l.Order.OriginalSize, l.Order.RemainingSize,
                l.Order.IsPositionTpsl, l.Fills.Sum(f => f.Quantity))).ToList();
        return new(play, executions, coverage, false, problem, stopOrders);
    }

    /// <summary>Owner-entered facts: entries name their entry; exits belong to the position.</summary>
    public static OpenRiskFacts Manual(Play play, IEnumerable<ManualExecution> rows)
    {
        var executions = new List<RiskExecution>();
        foreach (var row in rows)
        {
            if (ExactDecimal.ParseManualFact(row.Quantity, true, out var quantity) != ManualFactError.None ||
                ExactDecimal.ParseManualFact(row.Price, true, out var price) != ManualFactError.None || row.Role is not ("entry" or "exit"))
                return new(play, [], null, true, "A manual execution cannot be read.");
            executions.Add(new(row.Role == "entry" ? OrderLinkRole.Entry : OrderLinkRole.Exit, row.Role == "entry" ? row.EntryId : null, null,
                quantity, price));
        }
        return new(play, executions, null, true);
    }
}
