using LR.Core.Models;

namespace LR.Application.Agents;

public enum AgentAvailability
{
    Online,
    Offline,
    Moving,
    Standby,
}

/// <summary>Effective UI/health state for a node derived from its connection and handoff fields.</summary>
public sealed record AgentUiState(
    AgentAvailability State,
    string? TargetName,
    string? TargetUrl,
    DateTime? Since,
    string? Summary,
    string? Note)
{
    public bool Available => State == AgentAvailability.Online;

    public static AgentUiState From(RemoteAgent agent, bool online)
    {
        if (agent.HandoffCompletedAt is { } completed)
            return new AgentUiState(AgentAvailability.Standby, agent.HandoffTargetName, agent.HandoffTargetUrl,
                completed, agent.HandoffSummary, agent.HandoffNote);
        if (agent.HandoffStartedAt is { } started)
            return new AgentUiState(AgentAvailability.Moving, agent.HandoffTargetName, agent.HandoffTargetUrl,
                started, agent.HandoffSummary, agent.HandoffNote);
        if (online)
            return new AgentUiState(AgentAvailability.Online, null, null, null, null, null);
        return new AgentUiState(AgentAvailability.Offline, null, null, null, null, agent.HandoffNote);
    }

    public string TargetLabel => TargetName ?? TargetUrl ?? "another router";

    public string Label => State switch
    {
        AgentAvailability.Online => "Online",
        AgentAvailability.Moving => $"Moving to {TargetLabel}",
        AgentAvailability.Standby => $"Standby — moved to {TargetLabel}",
        _ => "Offline",
    };

    public string? ServerLabel => State switch
    {
        AgentAvailability.Moving => "Node moving",
        AgentAvailability.Standby => "Node standby",
        AgentAvailability.Offline => "Node offline",
        _ => null,
    };

    public string? ServerReason => State switch
    {
        AgentAvailability.Moving => $"Node is moving to {TargetLabel}.",
        AgentAvailability.Standby => $"Node is on standby (moved to {TargetLabel}).",
        AgentAvailability.Offline => "Node is offline.",
        _ => null,
    };
}
