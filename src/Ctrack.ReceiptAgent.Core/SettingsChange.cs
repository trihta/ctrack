namespace Ctrack.ReceiptAgent;

/// <summary>
/// Pairing and unpairing write agent.json. Both only while no agent runs in the folder: it would go on with the old token.
/// </summary>
public static class SettingsChange
{
    public const string StopFirst = "Stop the agent first.";
    public const string CannotSave = "agent.json in the agent's folder cannot be read or changed, so the pairing could not be kept.";

    /// <summary>
    /// Holds the folder until disposed, or null with what to tell the person. Asked before a pairing code is used: a code
    /// works once, and would be lost if the token couldn't be saved.
    /// </summary>
    public static InstanceLock? Begin(AgentConfig config, out string? problem)
    {
        var held = InstanceLock.TryAcquire(config.BaseDirectory);
        problem = held is null ? StopFirst : config.CanSave() ? null : CannotSave;
        if (problem is null) return held;
        held?.Dispose();
        return null;
    }
}
