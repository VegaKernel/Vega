using System.Globalization;
using Vega.Contracts.Accounts;

namespace Vega.Sandboxes;

/// <summary>
/// Coordinates primary SSC with its local sandbox processes. Both ends of a handoff can be
/// live briefly. Only an offline edit needs exclusive access. Process termination closes the handles.
/// </summary>
public sealed class SscAccountAccess(string directory)
{
    internal IDisposable? TryEnterSession(AccountId account) => TryOpen(account, FileShare.ReadWrite);
    public IDisposable? TryEnterOffline(AccountId account) => TryOpen(account, FileShare.None);

    private FileStream? TryOpen(AccountId account, FileShare share)
    {
        // Imported account IDs are signed. Keep -n and n under distinct locks.
        ArgumentOutOfRangeException.ThrowIfZero(account.Value);
        // Never delete a lock path while another process could still hold the old file open.
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, account.Value.ToString(CultureInfo.InvariantCulture) + ".lock");
        try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, share, bufferSize: 1); }
        catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33 || !OperatingSystem.IsWindows() && ex.HResult == 11)
        {
            return null;
        }
    }
}
