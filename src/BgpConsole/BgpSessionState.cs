namespace BgpConsole;

/// <summary>
/// Observable phases of one BGP connection attempt. Passive is a configuration option, not a phase.
/// </summary>
public enum BgpSessionState
{
    Idle,
    Connect,
    Active,
    OpenSent,
    OpenConfirm,
    Established,
}
