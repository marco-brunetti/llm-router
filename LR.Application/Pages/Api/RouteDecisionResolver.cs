using LR.Core.Interfaces;
using LR.Core.Models;

namespace LR.Application.Pages.Api;

/// <summary>
/// Routes immediately when a slot is available, otherwise waits for the queue to reserve a slot.
/// The returned decision owns the slot lease; handlers must dispose it around the provider call.
/// </summary>
public static class RouteDecisionResolver
{
    public static async Task<RouteDecision> ResolveAsync(
        IRoutingEngine routing,
        IRequestQueueService queue,
        RouteRequest request,
        CancellationToken cancellationToken)
    {
        var decision = await routing.RouteAsync(request, cancellationToken);
        if (decision is not null)
        {
            // The routing engine may have picked a different replica of the same model than the
            // handler's name hint. Attribute the request to the preset that actually serves it.
            request.PresetId = decision.Server.ActivePresetId ?? request.PresetId;
            return decision;
        }

        var lease = await queue.EnqueueAsync(request, cancellationToken);
        request.PresetId = lease.PresetId ?? request.PresetId;
        return new RouteDecision
        {
            Server = lease.Server,
            Lease = lease.SlotLease,
            Queued = true,
            QueueWaitMs = lease.QueueWaitMs,
        };
    }
}
