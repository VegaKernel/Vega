using static Vega.Contracts.Localization.VegaText;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Vega.Contracts.Modules;

namespace Vega.Core.Modules;

internal sealed class StagedPlugin
{
    private StagedPlugin(string path, ServerPluginLoadContext context, IHotReloadableVegaModule module)
    {
        AssemblyPath = Path.GetFullPath(path);
        Context = context;
        Module = module;
        var descriptor = module.Descriptor;
        Name = descriptor.Name;
        Version = descriptor.Version;
        Dependencies = Array.AsReadOnly(descriptor.Dependencies.ToArray());
    }

    internal TimeSpan RemainingStartupTime { get; set; }
    public string AssemblyPath { get; }
    public string Name { get; }
    public string Version { get; }
    public IReadOnlyList<string> Dependencies { get; }
    public ServerPluginLoadContext? Context { get; private set; }
    public IHotReloadableVegaModule? Module { get; private set; }

    public void Detach()
    {
        Context = null;
        Module = null;
    }

    internal async Task DiscardAsync()
    {
        IHotReloadableVegaModule? module = Module;
        ServerPluginLoadContext? context = Context;
        Detach();
        try
        {
            if (module is not null) await module.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            context?.Unload();
        }
    }

    internal static async Task<StagedPlugin?> TryLoadAsync(string path, CancellationToken cancellationToken)
    {
        byte[] image = await ReadAssemblyAsync(path, cancellationToken).ConfigureAwait(false);
        using var pe = new PEReader(new MemoryStream(image, writable: false));
        if (!pe.HasMetadata) return null;
        var metadata = pe.GetMetadataReader();
        if (!ServerPluginMetadata.ValidateIfPlugin(metadata, path)) return null;

        cancellationToken.ThrowIfCancellationRequested();
        var context = new ServerPluginLoadContext(path);
        IHotReloadableVegaModule? module = null;
        try
        {
            using var stream = new MemoryStream(image, writable: false);
            Assembly assembly = context.LoadFromStream(stream);
            context.UseSharedDependencies(assembly);
            Type[] moduleTypes = assembly.GetTypes()
                .Where(static type =>
                    !type.IsAbstract &&
                    !type.IsInterface &&
                    typeof(IHotReloadableVegaModule).IsAssignableFrom(type))
                .ToArray();
            if (moduleTypes.Length == 0)
            {
                context.Unload();
                return null;
            }

            if (moduleTypes.Length != 1)
            {
                throw new InvalidOperationException(
                    GetText($"Assembly '{Path.GetFileName(path)}' must export exactly one IHotReloadableVegaModule."));
            }

            cancellationToken.ThrowIfCancellationRequested();
            ServerPluginMetadata.ValidateApiVersion(metadata, moduleTypes[0], Path.GetFileName(path));
            module = Activator.CreateInstance(moduleTypes[0]) as IHotReloadableVegaModule;
            if (module is null)
            {
                throw new InvalidOperationException(
                    GetText($"Hot module '{moduleTypes[0].FullName}' requires a public parameterless constructor."));
            }

            cancellationToken.ThrowIfCancellationRequested();
            return new StagedPlugin(path, context, module);
        }
        catch
        {
            try { if (module is not null) await module.DisposeAsync().ConfigureAwait(false); }
            finally { context.Unload(); }
            throw;
        }
    }


    private static async Task<byte[]> ReadAssemblyAsync(string path, CancellationToken cancellationToken)
    {
        for (int attempt = 1; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
            }
            catch (IOException) when (attempt < 5)
            {
                await Task.Delay(100 * attempt, cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
