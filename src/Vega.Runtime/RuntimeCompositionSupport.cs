using static Vega.Contracts.Localization.VegaText;
using System.Reflection;
using Vega.Backups;
using Vega.Cluster.Transport;
using Vega.Contracts.Localization;
using Vega.Contracts.Modules;
using Vega.Contracts.Operations;
using Vega.Core.Commands;
using Vega.Modules.Administration;
using Vega.Modules.Navigation;
using Vega.Modules.Restrictions;
using Vega.Operations.Logging;
using Vega.Operations.ReadModels;
using Vega.Persistence;
using Vega.Regions;
using Vega.Sandboxes;
using Vega.TerminalUI;
using Vega.Terraria;

namespace Vega.Runtime;

internal static class RuntimeCompositionSupport
{
    internal static void RegisterBuiltInCatalogs(ILocalizationService localization, RuntimeResourceScope resources)
    {
        void Load(Type owner, string domain) => Vega.Core.Localization.EmbeddedMessageCatalogs.Load(owner.Assembly,
            (culture, messages) => resources.Own(localization.RegisterResourceCatalog(domain, culture, messages)),
            $"i18n/{domain}/");
        Load(typeof(RuntimeHost), "vega");
        Load(typeof(RuntimeHost), VegaText.Domain);
        Load(typeof(RuntimeHost), "vega.errors");
        Load(typeof(PlatformCommand), "vega.platform");
        Load(typeof(UserInfoCommand), "vega.userinfo");
        Load(typeof(Vega.Core.Commands.Players.PlaytimeCommand), "vega.playtime");
    }

    internal static JsonFileOperationsLogSink? TryCreateFileSink(SandboxBackendLaunchOptions backendLaunch)
    {
        try
        {
            string path = backendLaunch.IsBackend
                ? Path.Combine(AppContext.BaseDirectory, "logs", "sandboxes", backendLaunch.WorldId.Value, "vega-operations.jsonl")
                : Path.Combine(AppContext.BaseDirectory, "logs", "vega-operations.jsonl");
            return new JsonFileOperationsLogSink(path);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ServerText($"Vega file logging is unavailable; startup continues: {ex.Message}"));
            return null;
        }
    }

    internal static IReadOnlyList<ModuleOperationsSnapshot> CreateModuleSnapshots(IModuleOperationsCatalog moduleHost) =>
    [
        Module(
            "Vega.Runtime",
            Assembly.GetExecutingAssembly(),
            ["Vega.Backups", "Vega.Cluster", "Vega.Core", "Vega.Modules.Administration", "Vega.Modules.AutoWorldCleaner", "Vega.Modules.Navigation", "Vega.Modules.Pvp", "Vega.Modules.Restrictions", "Vega.Operations", "Vega.Persistence", "Vega.Regions", "Vega.Sandboxes", "Vega.Terraria", "Vega.TerminalUI"]),
        Module("Vega.Backups", typeof(DeploymentBackupService).Assembly, ["Vega.Contracts"]),
        Module("Vega.Core", typeof(CommandDispatcher).Assembly, ["Vega.Contracts"]),
        Module("Vega.Modules.Administration", typeof(AccountCommand).Assembly, ["Vega.Contracts"]),
        Module("Vega.Modules.Navigation", typeof(NavigationModule).Assembly, ["Vega.Contracts"]),
        Module("Vega.Modules.Restrictions", typeof(RestrictionStore).Assembly, ["Vega.Contracts", "Multiplicity"]),
        Module("Vega.Cluster", typeof(UnavailableClusterClient).Assembly, ["Vega.Contracts"]),
        Module("Vega.Operations", typeof(OperationsSnapshotProvider).Assembly, ["Vega.Contracts"]),
        Module("Vega.Persistence", typeof(IVegaDatabase).Assembly, ["Vega.Contracts", "System.Data.Common"]),
        Module("Vega.Regions", typeof(RegionCommand).Assembly, ["Vega.Contracts", "Multiplicity"]),
        Module("Vega.Sandboxes", typeof(SandboxControlService).Assembly, ["Vega.Contracts"]),
        Module("Vega.Terraria", typeof(TerrariaServerHost).Assembly, ["Vega.Contracts", "TerrariaRuntime", "Multiplicity"]),
        Module("Vega.TerminalUI", typeof(TerminalUiHost).Assembly, ["Vega.Contracts", "XenoAtom.Terminal.UI"]),
        .. moduleHost.SnapshotModules()
    ];

    private static ModuleOperationsSnapshot Module(string name, Assembly assembly, IReadOnlyList<string> dependencies) =>
        new(
            name,
            assembly.GetName().Version?.ToString() ?? "unknown",
            ModuleLoadState.Loaded,
            dependencies,
            TimeSpan.Zero);
}

internal sealed class HotReloadableModuleOperationsCatalog(IModuleOperationsCatalog inner) : IModuleOperationsCatalog
{
    public IReadOnlyList<ModuleOperationsSnapshot> SnapshotModules() => Array.AsReadOnly(inner
        .SnapshotModules()
        .Select(static module => module with { IsHotReloadable = true })
        .ToArray());
}
