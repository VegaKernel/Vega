using System.Text.Json;
using static Vega.Contracts.Localization.VegaText;
using Vega.Contracts.Authorization;

namespace Vega.Core.Authorization;

public sealed record AuthenticationOptions(string GuestGroup = "guest", string RegistrationGroup = "default",
    int MaximumLoginAttempts = 3, int LoginCooldownSeconds = 60,
    bool AllowRegisterAnyUsername = false, bool AllowLoginAnyUsername = true)
{
    public static AuthenticationOptions Load(string path)
    {
        var options = File.Exists(path)
            ? JsonSerializer.Deserialize<AuthenticationOptions>(File.ReadAllText(path), new JsonSerializerOptions(JsonSerializerDefaults.Web))
                ?? throw new InvalidDataException(GetText("Empty authentication configuration."))
            : new AuthenticationOptions();
        if (options.MaximumLoginAttempts is < 1 or > 100 || options.LoginCooldownSeconds is < 1 or > 3600)
            throw new InvalidDataException(GetText("Invalid login attempt limit or cooldown in authentication.json."));
        return options;
    }

    internal void ValidateGroups(IAuthorizationService groups)
    {
        foreach (string name in new[] { GuestGroup, RegistrationGroup })
            if (string.IsNullOrWhiteSpace(name) || !groups.TryGetGroup(name, out _))
                throw new InvalidDataException(GetText($"Unknown authentication group '{name}'."));
    }
}
