namespace Vega.Terraria.Worlds;

public sealed record NativeTileStorageOptions(bool Enabled, IReadOnlyList<string> ServerArguments)
{
    public bool Packed { get; init; }

    public static NativeTileStorageOptions Parse(IEnumerable<string> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        string[] input = arguments.ToArray();
        var nativeArguments = new List<string>(input.Length);
        bool enabled = true;
        bool packed = false;
        for (int index = 0; index < input.Length; index++)
        {
            string argument = input[index];
            int separator = argument.IndexOf('=');
            string option = separator < 0 ? argument : argument[..separator];
            bool isPacked = option.Equals("--vega-packed-tiles", StringComparison.OrdinalIgnoreCase);
            if (!isPacked && !option.Equals("--vega-paged-tiles", StringComparison.OrdinalIgnoreCase))
            {
                nativeArguments.Add(argument);
                continue;
            }
            if (separator < 0 && ++index >= input.Length)
                throw new ArgumentException($"{option} requires 'on' or 'off'.");
            bool selected = ParseValue(separator >= 0 ? argument[(separator + 1)..] : input[index]);
            if (isPacked) packed = selected;
            else enabled = selected;
        }
        return new NativeTileStorageOptions(enabled || packed, Array.AsReadOnly(nativeArguments.ToArray())) { Packed = packed };
    }

    private static bool ParseValue(string value) => value.Trim().ToLowerInvariant() switch
    {
        "on" or "true" or "1" or "yes" => true,
        "off" or "false" or "0" or "no" => false,
        _ => throw new ArgumentException("Tile storage switch must be 'on' or 'off'.")
    };
}
