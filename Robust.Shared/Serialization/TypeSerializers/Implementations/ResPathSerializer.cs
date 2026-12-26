using System;
using System.IO; // Mono
using System.Linq;
using Robust.Shared.ContentPack;
using Robust.Shared.GameObjects;
using Robust.Shared.IoC;
using Robust.Shared.Serialization.Manager;
using Robust.Shared.Serialization.Manager.Attributes;
using Robust.Shared.Serialization.Markdown;
using Robust.Shared.Serialization.Markdown.Validation;
using Robust.Shared.Serialization.Markdown.Value;
using Robust.Shared.Serialization.TypeSerializers.Interfaces;
using Robust.Shared.Utility;

namespace Robust.Shared.Serialization.TypeSerializers.Implementations;

[TypeSerializer]
public sealed partial class ResPathSerializer : ITypeSerializer<ResPath, ValueDataNode>, ITypeCopyCreator<ResPath>
{
    [Dependency] private IResourceManager _resMan = default!;

    // Mono Start
    internal const string PackagedPathsFile = "server-resource-paths.txt";
    private Lazy<string[]> _packagedPaths;

    public ResPathSerializer()
    {
        _packagedPaths = new(LoadPackagedPaths);
    }

    private string[] LoadPackagedPaths()
    {
        if (!_resMan.TryContentFileRead("/" + PackagedPathsFile, out var stream))
            return [];

        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Split('\n');
    }

    private bool IsPackagedPath(string path, bool directory)
    {
        var paths = _packagedPaths.Value;
        var index = Array.BinarySearch(paths, path, StringComparer.Ordinal);
        if (!directory)
            return index >= 0;

        var first = ~index;
        return index < 0 && first < paths.Length && paths[first].StartsWith(path, StringComparison.Ordinal);
    }
    // Mono End

    public ValidationNode Validate(ISerializationManager serializationManager, ValueDataNode node,
        IDependencyCollection dependencies, ISerializationContext? context = null)
    {
        var path = ResPath.FromRelativeSystemPath(node.Value);

        if (path.Extension.Equals("rsi"))
        {
            path /= "meta.json";
        }

        if (!path.CanonPath.Split('/').First().Equals("Textures", StringComparison.InvariantCultureIgnoreCase))
        {
            path = SpriteSpecifierSerializer.TextureRoot / path;
        }

        path = path.ToRootedPath();

        try
        {
            // Mono Start
            var directory = node.Value.EndsWith(ResPath.Separator);
            var exists = directory ? _resMan.ContentGetDirectoryEntries(path).Any() : _resMan.ContentFileExists(path);
            if (exists || serializationManager.IsServer && IsPackagedPath(path.CanonPath, directory))
                return new ValidatedValueNode(node);

            return new ErrorNode(node, directory ? $"Folder not found. ({path})" : $"File not found. ({path})");
            // Mono End
        }
        catch (Exception e)
        {
            return new ErrorNode(node, $"Failed parsing filepath. ({path}) ({e.Message})");
        }
    }

    public ResPath Read(ISerializationManager serializationManager, ValueDataNode node,
        IDependencyCollection dependencies,
        SerializationHookContext hookCtx, ISerializationContext? context = null,
        ISerializationManager.InstantiationDelegate<ResPath>? instanceProvider = null)
    {
        return new ResPath(node.Value);
    }

    public DataNode Write(ISerializationManager serializationManager, ResPath value, IDependencyCollection dependencies,
        bool alwaysWrite = false, ISerializationContext? context = null)
    {
        return new ValueDataNode(value.ToString());
    }

    public ResPath CreateCopy(ISerializationManager serializationManager, ResPath source,
        IDependencyCollection dependencies, SerializationHookContext hookCtx, ISerializationContext? context = null)
    {
        return new ResPath(source.ToString());
    }
}
