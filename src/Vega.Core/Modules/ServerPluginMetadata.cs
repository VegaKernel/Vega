using static Vega.Contracts.Localization.VegaText;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.Versioning;
using Vega.Contracts.Modules;
using Vega.PluginSdk;

namespace Vega.Core.Modules;

internal static class ServerPluginMetadata
{
    // Returns false for a dependency DLL. Invalid plugin declarations are reported to the operator.
    internal static bool ValidateIfPlugin(byte[] image, string path)
    {
        using var stream = new MemoryStream(image, writable: false);
        using var pe = new PEReader(stream);
        if (!pe.HasMetadata)
        {
            return false;
        }

        MetadataReader metadata = pe.GetMetadataReader();
        if (!ReferencesPluginContract(metadata)) return false;
        ValidateCompatibility(metadata, Path.GetFileName(path));
        return true;
    }

    private static bool ReferencesPluginContract(MetadataReader metadata)
    {
        foreach (TypeReferenceHandle handle in metadata.TypeReferences)
        {
            TypeReference reference = metadata.GetTypeReference(handle);
            bool referencesModuleContract =
                metadata.StringComparer.Equals(reference.Namespace, "Vega.Contracts.Modules") &&
                metadata.StringComparer.Equals(reference.Name, nameof(IHotReloadableVegaModule));
            bool referencesPluginSdk =
                metadata.StringComparer.Equals(reference.Namespace, "Vega.PluginSdk") &&
                metadata.StringComparer.Equals(reference.Name, nameof(VegaPlugin));
            if (referencesModuleContract || referencesPluginSdk)
            {
                return true;
            }
        }

        return false;
    }

    private static void ValidateCompatibility(MetadataReader metadata, string fileName)
    {
        string? targetFramework = null;
        int? declaredGeneration = null;

        foreach (CustomAttributeHandle handle in metadata.GetAssemblyDefinition().GetCustomAttributes())
        {
            CustomAttribute attribute = metadata.GetCustomAttribute(handle);
            if (IsAttribute(metadata, attribute.Constructor, "Vega.PluginSdk", nameof(VegaPluginApiGenerationAttribute)))
            {
                BlobReader sdk = metadata.GetBlobReader(attribute.Value);
                if (declaredGeneration.HasValue || sdk.RemainingBytes != 8 || sdk.ReadUInt16() != 1)
                    throw new InvalidOperationException(GetText($"Server plugin '{fileName}' has an invalid or duplicate SDK API generation declaration."));
                declaredGeneration = sdk.ReadInt32();
                if (declaredGeneration <= 0 || sdk.ReadUInt16() != 0)
                    throw new InvalidOperationException(GetText($"Server plugin '{fileName}' has an invalid SDK API generation declaration."));
                continue;
            }

            if (targetFramework is not null || !IsAttribute(metadata, attribute.Constructor, "System.Runtime.Versioning", nameof(TargetFrameworkAttribute)))
                continue;

            BlobReader value = metadata.GetBlobReader(attribute.Value);
            if (value.ReadUInt16() == 1)
            {
                targetFramework = value.ReadSerializedString();
            }
        }

        if (declaredGeneration is { } generation && generation != VegaPluginApiGenerationAttribute.Current)
            throw new InvalidOperationException(GetText($"Server plugin '{fileName}' declares SDK API generation {generation}, ") +
                GetText($"but this Vega host supports generation {VegaPluginApiGenerationAttribute.Current}. Rebuild and qualify the plugin against the deployed Vega PluginSdk."));

        ValidateTargetFramework(targetFramework, fileName);
    }

    private static void ValidateTargetFramework(string? targetFramework, string fileName)
    {
        string? hostTargetFramework = typeof(ServerPluginMetadata).Assembly
            .GetCustomAttribute<TargetFrameworkAttribute>()?
            .FrameworkName;
        if (string.IsNullOrWhiteSpace(targetFramework) || string.IsNullOrWhiteSpace(hostTargetFramework))
        {
            throw new InvalidOperationException(
                GetText($"Server plugin '{fileName}' does not declare a target framework that Vega can validate."));
        }

        FrameworkName pluginFramework;
        FrameworkName hostFramework;
        try
        {
            pluginFramework = new FrameworkName(targetFramework);
            hostFramework = new FrameworkName(hostTargetFramework);
        }
        catch (ArgumentException ex)
        {
            throw new InvalidOperationException(
                GetText($"Server plugin '{fileName}' declares invalid target framework '{targetFramework}'."),
                ex);
        }

        if (!string.Equals(pluginFramework.Identifier, hostFramework.Identifier, StringComparison.OrdinalIgnoreCase) ||
            pluginFramework.Version > hostFramework.Version)
        {
            throw new InvalidOperationException(
                GetText($"Server plugin '{fileName}' targets '{targetFramework}', but this Vega host targets ") +
                GetText($"'net{hostFramework.Version.Major}.{hostFramework.Version.Minor}'. Rebuild the plugin for the host ") +
                GetText("framework or an earlier compatible .NETCoreApp target."));
        }
    }

    private static bool IsAttribute(MetadataReader metadata, EntityHandle constructor, string expectedNamespace, string expectedName)
    {
        EntityHandle declaringType = constructor.Kind switch
        {
            HandleKind.MemberReference => metadata.GetMemberReference((MemberReferenceHandle)constructor).Parent,
            HandleKind.MethodDefinition => metadata.GetMethodDefinition((MethodDefinitionHandle)constructor).GetDeclaringType(),
            _ => default
        };

        return declaringType.Kind switch
        {
            HandleKind.TypeReference => AttributeTypeMatches(metadata, metadata.GetTypeReference((TypeReferenceHandle)declaringType), expectedNamespace, expectedName),
            HandleKind.TypeDefinition => AttributeTypeMatches(metadata, metadata.GetTypeDefinition((TypeDefinitionHandle)declaringType), expectedNamespace, expectedName),
            _ => false
        };
    }

    private static bool AttributeTypeMatches(MetadataReader metadata, TypeReference type, string expectedNamespace, string expectedName) =>
        metadata.StringComparer.Equals(type.Namespace, expectedNamespace) && metadata.StringComparer.Equals(type.Name, expectedName);

    private static bool AttributeTypeMatches(MetadataReader metadata, TypeDefinition type, string expectedNamespace, string expectedName) =>
        metadata.StringComparer.Equals(type.Namespace, expectedNamespace) && metadata.StringComparer.Equals(type.Name, expectedName);
}
