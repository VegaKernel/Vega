namespace Vega.Contracts.Sandboxes;

[Flags]
public enum SandboxPersistenceChange : byte
{
    None = 0,
    Authorization = 1,
    Regions = 2,
    Bans = 4
}
