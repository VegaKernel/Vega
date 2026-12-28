using System.Text.Json;
using static Vega.Contracts.Localization.VegaText;
using Vega.Contracts.Authorization;

namespace Vega.Core.Authorization;

public sealed record AuthenticationOptions(string GuestGroup = "guest", string RegistrationGroup = "default",
    int MaximumLoginAttempts = 3, int LoginCooldownSeconds = 60,
    bool AllowRegisterAnyUsername = false, bool AllowLoginAnyUsername = true)
{
    /// <summary>Optional exact plugin name. New account bindings require its live pre-authentication callback.</summary>
    public string? RequiredPolicyPlugin { get; init; }

    public static AuthenticationOptions Load(string path)
    {
        var options = File.Exists(path)
            ? JsonSerializer.Deserialize<AuthenticationOptions>(File.ReadAllText(path), new JsonSerializerOptions(JsonSerializerDefaults.Web))
                ?? throw new InvalidDataException(GetText("Empty authentication configuration."))
            : new AuthenticationOptions();
        if (options.MaximumLoginAttempts is < 1 or > 100 || options.LoginCooldownSeconds is < 1 or > 3600)
            throw new InvalidDataException(GetText("Invalid login attempt limit or cooldown in authentication.json."));
        if (options.RequiredPolicyPlugin is { } name &&
            (string.IsNullOrWhiteSpace(name) || name != name.Trim() || name.Length > 255 || name.Contains('*') || name.Any(char.IsControl)))
            throw new InvalidDataException(GetText("Invalid requiredPolicyPlugin in authentication.json."));
        return options;
    }

    internal void ValidateGroups(IAuthorizationService groups)
    {
        // Loading the world can outlast a live snapshot. Validate configuration against the database once.
        var rules = groups is IPlayerPermissionSnapshotSource source ? source.ReadStartupGroups() : groups;
        foreach (string name in new[] { GuestGroup, RegistrationGroup })
            if (string.IsNullOrWhiteSpace(name) || !rules.TryGetGroup(name, out _))
                throw new InvalidDataException(GetText($"Unknown authentication group '{name}'."));
    }
}
