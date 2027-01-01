using NUnit.Framework;
using Vega.PluginSdk;

namespace Vega.Architecture.Tests;

[TestFixture]
public sealed class PluginCallbackBoundaryTests
{
    [Test]
    public void PluginSdkDoesNotShareJsonAssemblyTypesAndAnnotatedContractsAreReviewed()
    {
        static bool IsJson(Type type) => type.Namespace?.StartsWith("System.Text.Json", StringComparison.Ordinal) == true ||
            (type.HasElementType && IsJson(type.GetElementType()!)) ||
            (type.IsGenericType && type.GetGenericArguments().Any(IsJson));
        var publicMethods = typeof(VegaPlugin).Assembly.GetExportedTypes()
            .SelectMany(type => type.GetMethods().SelectMany(method =>
                method.GetParameters().Select(parameter => parameter.ParameterType).Append(method.ReturnType))
                .Concat(type.GetConstructors().SelectMany(ctor => ctor.GetParameters().Select(parameter => parameter.ParameterType))));
        Assert.That(publicMethods.Any(IsJson), Is.False, "Serializer types cannot cross the collectible assembly boundary.");

        static bool HasJsonAttribute(System.Reflection.MemberInfo member) => member.GetCustomAttributesData().Any(attribute =>
            attribute.AttributeType.Namespace == "System.Text.Json.Serialization");
        var annotated = typeof(Vega.Contracts.Cluster.ServerId).Assembly.GetTypes()
            .Where(type => HasJsonAttribute(type) || type.GetMembers(
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.DeclaredOnly).Any(HasJsonAttribute))
            .Select(type => type.FullName);
        Assert.That(annotated, Is.EquivalentTo(new[] {
            "Vega.Contracts.Cluster.ServerId",
            "Vega.Contracts.Cluster.ClusterServerRole",
            "Vega.Contracts.Cluster.PluginClusterNotification",
            "Vega.Contracts.Accounts.AccountSnapshot",
            "Vega.Contracts.Moderation.MuteSnapshot",
            "Vega.Contracts.Cluster.Events.GlobalBanCreated"
        }), "A new host-owned JSON attribute needs an isolation converter review.");
    }

    [Test]
    public void OrdinarySdkCallbackSurfacesRequireAnExplicitGuardReview()
    {
        string[] callbackMethods = typeof(IPluginTasks).Assembly.GetExportedTypes()
            .Where(type => (type.IsInterface && type.Name.StartsWith("IPlugin", StringComparison.Ordinal)) ||
                type == typeof(PluginClusterTopic<>) || type == typeof(TileUiLayout) || type == typeof(TileUiContainer))
            .SelectMany(type => type.GetMethods().Where(method => method.GetParameters()
                .Any(parameter => typeof(Delegate).IsAssignableFrom(parameter.ParameterType)))
                .Select(method => $"{type.Name}.{method.Name}"))
            .ToArray();
        Assert.That(callbackMethods, Is.EquivalentTo(new[]
        {
            "IPluginPlayers.OnJoined", "IPluginPlayers.OnLeft", "IPluginPlayers.OnEnteredWorld", "IPluginPlayers.OnEnteredWorldAsync", "IPluginPlayers.OnClosing",
            "IPluginAuthentication.OnAuthenticationEstablished", "IPluginAuthentication.OnAuthenticationEnded",
            "IPluginCommandEvents.OnUserInfo", "IPluginAuthentication.BeforeAuthentication", "IPluginAuthentication.BeforeCharacterName",
            "IPluginCommandEvents.BeforeUserCommand", "IPluginCommandEvents.OnUserCommandCompleted",
            "IPluginChat.OnPublicChatAccepted", "IPluginCommandEvents.OnCommandCompleted",
            "IPluginCommandEvents.BeforePlayerCommand", "IPluginChat.BeforePublicChat", "IPluginChat.BeforeChatMessage", "IPluginChat.OnChatPresentation",
            "IPluginIdentity.OnAccountChanged", "IPluginIdentity.OnGroupChanged", "IPluginIdentity.OnTemporaryGroupChanged",
            "IPluginResources.OnCleanup", "IPluginTasks.Post", "IPluginTasks.Every", "IPluginTasks.WhenReady", "IPluginTasks.EveryAsync",
            "IPluginCommands.Register", "IPluginTasks.TryRunIo", "IPluginTasks.TryRunCpu", "IPluginTasks.RunIoAsync", "IPluginTasks.RunIoAsync", "IPluginTasks.TryRunIo", "IPluginTasks.RunCpuAsync", "IPluginConfiguration.Use", "IPluginConfiguration.Use", "IPluginStorage.LoadJson",
            "IPluginServices.Register", "IPluginServices.RegisterAuthorized",
            "IPluginPackets.AllowInbound", "IPluginPackets.AllowInbound", "IPluginPackets.AllowBroadcast",
            "PluginClusterTopic`1.Subscribe",
            "TileUiLayout.Button", "TileUiLayout.Drag", "TileUiLayout.Container",
            "TileUiContainer.Button", "TileUiContainer.Drag", "TileUiContainer.Container",
            "IPluginRest.RegisterQuery", "IPluginRest.RegisterAction",
            "IPluginWorldEvents.AllowProjectileSync", "IPluginPlayerEvents.AllowPlayerStateSync",
            "IPluginWorldEvents.OnTickCompleted", "IPluginWorldEvents.OnSaveCompleted",
            "IPluginWorldEvents.OnHardmodeChanged",
            "IPluginPlayerEvents.OnPlayerVitalsChanged", "IPluginPlayerEvents.OnPlayerDeathObserved",
            "IPluginPlayerEvents.OnPlayerRespawnObserved", "IPluginPlayerEvents.OnPlayerDeathCountersChanged",
            "IPluginPlayerEvents.OnPlayerPvpChanged", "IPluginPlayerEvents.OnPlayerBuffsChanged",
            "IPluginPlayerEvents.OnPlayerHurtCompleted",
            "IPluginTileEvents.OnTileInteractionRequested", "IPluginTileEvents.AllowTileInteraction", "IPluginTileEvents.SelectNextTile",
            "IPluginTileEvents.ConfigureIceRod",
            "IPluginPlayerEvents.AllowPlayerItemChange",
            "IPluginTileEvents.OnPlayerTileChangesCommitted",
            "IPluginTileEvents.OnFallingBlockLanded",
            "IPluginTileEvents.OnProjectileTerrainChanged",
            "IPluginTileEvents.AllowBuildPermissionWarning",
            "IPluginPlayerEvents.OnPlayerPvpChangeRequested", "IPluginPlayerEvents.AllowPlayerPvpChange",
            "IPluginRegionEvents.ResolveInspectionName", "IPluginRegionEvents.OnRegionEntered", "IPluginRegionEvents.OnRegionLeft", "IPluginRegionEvents.OnRegionChanged",
            "IPluginNpcEvents.OnNpcCreating", "IPluginNpcEvents.OnNpcKilled", "IPluginNpcEvents.OnNpcTransforming",
            "IPluginNpcEvents.AllowNpcSpawn", "IPluginNpcEvents.OnNpcKillCredited", "IPluginNpcEvents.SetNpcScalingPlayerCount",
            "IPluginNpcEvents.OnNpcStrikeCompleted", "IPluginNpcEvents.OnNpcStrikeCompletedWithSource",
            "IPluginNpcEvents.OnNpcLootDropped", "IPluginWorldEvents.OnProjectileSynchronized", "IPluginWorldEvents.OnProjectileRemoved", "IPluginWorldEvents.OnBotHurtCompleted",
            "IPluginNpcEvents.AllowNpcTransform", "IPluginNpcEvents.AllowNpcLoot", "IPluginNpcEvents.OnNpcActorInteracted",
            "IPluginNpcEvents.OnNpcActorPurchased", "IPluginNpcEvents.OnNpcActorDialogueChoice",
            "IPluginNpcEvents.OnNpcActorQuest", "IPluginNpcEvents.OnNpcActorThink"
        }), "A new ordinary SDK delegate surface requires a fault-boundary audit and regression.");
        // Container builders are immediate composition callbacks; panel input callbacks are bound
        // to the guarded world-tick event, never invoked by packet hooks.
        // Storage defaults/validation run synchronously at the direct plugin call site and are
        // not retained as host callbacks. Managed configuration diagnostics are retained and guarded below.

        DirectoryInfo? root = new(TestContext.CurrentContext.TestDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "src", "Vega.sln"))) root = root.Parent;
        Assert.That(root, Is.Not.Null);
        string scope = string.Join("\n", Directory.EnumerateFiles(Path.Combine(root!.FullName, "src", "Vega.Core", "Modules"), "HotModuleRegistrationScope*.cs")
            .Select(File.ReadAllText));
        string activity = File.ReadAllText(Path.Combine(root.FullName, "src", "Vega.Core", "Modules", "HotModuleRegistrationScope.Activity.cs"));
        string identity = File.ReadAllText(Path.Combine(root.FullName, "src", "Vega.Core", "Modules", "HotModuleRegistrationScope.Identity.cs"));
        string cluster = File.ReadAllText(Path.Combine(root.FullName, "src", "Vega.Core", "Modules", "HotModuleRegistrationScope.Cluster.cs"));
        string fakeProvider = File.ReadAllText(Path.Combine(root.FullName, "src", "Vega.PluginSdk", "FakeProviderContext.cs"));
        Assert.Multiple(() =>
        {
            Assert.That(fakeProvider, Does.Contain("context.WorldEvents.OnTickCompleted(_ => DispatchPanels())"));
            Assert.That(scope, Does.Contain("var guarded = new GuardedCommandHandler(owner, handler);"));
            Assert.That(scope, Does.Contain("owner.RegisterOwned(() => commands.Register(guarded))"));
            Assert.That(scope, Does.Contain("owner.executionGuard.InvokeCommandAsync("));
            Assert.That(scope, Does.Contain("owner.executionGuard.TryInvoke(\"players.joined\""));
            Assert.That(scope, Does.Contain("owner.executionGuard.TryInvoke(\"players.left\""));
            Assert.That(scope, Does.Contain("owner.executionGuard.TryInvoke(\"players.entered-world\""));
            Assert.That(scope, Does.Contain("owner.executionGuard.TryInvoke(\"players.closing\""));
            // Cleanup callbacks run after guard drain; their failures must surface as failed retirement, not be swallowed by the closed guard.
            Assert.That(scope, Does.Contain("resources.RegisterCleanup(cleanup)"));
            Assert.That(scope, Does.Contain("owner.executionGuard.TryInvoke($\"task:{name}\""));
            Assert.That(scope, Does.Contain("owner.executionGuard.Record($\"io:{name}\""));
            Assert.That(scope, Does.Contain("InvokeDiagnostic($\"config:{logicalName}:validate\""));
            Assert.That(scope, Does.Contain("owner.executionGuard.TryInvoke(operation, handler, value)"));
            Assert.That(scope, Does.Contain("owner.executionGuard.Allows(operation, allow, value)"));
            Assert.That(scope, Does.Contain("owner.RegisterOwned(() => events.SubscribePolicy<T>"));
            Assert.That(activity, Does.Contain("owner.executionGuard.TryInvoke(operation, liveHandler, value)"));
            Assert.That(activity, Does.Contain("owner.executionGuard.InvokePolicy(operation, live, value)"));
            Assert.That(activity, Does.Contain("Interlocked.Exchange(ref activeHandler, null)"));
            Assert.That(identity, Does.Contain("owner.executionGuard.TryInvoke(operation, current, snapshot)"));
            Assert.That(identity, Does.Contain("Interlocked.Exchange(ref active, null)"));
            Assert.That(cluster, Does.Contain("owner.RegisterOwned(() => registry.Register("));
            Assert.That(cluster, Does.Contain("owner.executionGuard.InvokeServiceAsync("));
            Assert.That(cluster, Does.Contain("owner.work.RunScopedAsync("));
        });
    }
}
