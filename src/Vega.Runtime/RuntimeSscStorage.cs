using static Vega.Contracts.Localization.VegaText;
using Vega.Contracts.Sandboxes;
using Vega.Persistence;
using Vega.Sandboxes;

namespace Vega.Runtime;

internal static class RuntimeSscStorage
{
    internal static ISandboxSscStore Open(SandboxOptions options, IVegaDatabase database, string jsonPath)
    {
        if (!options.UseDatabaseForSsc)
        {
            if (SandboxSscStore.HasDatabaseMigrationBackup(jsonPath))
                throw new InvalidDataException(GetText("SSC characters were migrated to the database. Set useDatabaseForSsc to true in sandboxes.json."));
            return new SandboxSscStore(jsonPath);
        }
        if (File.Exists(jsonPath))
            throw new InvalidDataException(GetText("An existing SSC JSON store was found. Set useDatabaseForSsc to false in sandboxes.json to keep using those characters."));
        return database.SandboxCharacters;
    }
}
