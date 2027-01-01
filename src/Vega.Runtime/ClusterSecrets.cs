using System.Security.Cryptography;
using System.Text.Json;

namespace Vega.Runtime;

internal static class ClusterSecrets
{
    // Resolve only the peer tokens requested by the primary transport. No child inherits them.
    internal static Func<string, string?>? Load(string path)
    {
        if (!OperatingSystem.IsWindows() || !File.Exists(path)) return null;
        if (new FileInfo(path).Length > 65536) throw new InvalidDataException("Cluster key file is too large.");
        byte[] json = ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser);
        try
        {
            var keys = JsonSerializer.Deserialize<Dictionary<string, string>>(json)
                ?? throw new InvalidDataException("Missing cluster keys.");
            return name => keys.TryGetValue(name, out var token) ? token : Environment.GetEnvironmentVariable(name);
        }
        finally { CryptographicOperations.ZeroMemory(json); }
    }
}
