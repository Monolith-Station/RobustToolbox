// Mono Start
using System.Text;
using Robust.Shared.Audio.AudioLoading;
using Robust.Shared.Resources;
using Robust.Shared.Serialization.TypeSerializers.Implementations;

namespace Robust.Packaging.AssetProcessing.Passes;

internal sealed class AssetPassResourcePaths : AssetPass
{
    private HashSet<string> _paths = new(StringComparer.Ordinal);
    private HashSet<string> _states = new(StringComparer.Ordinal);

    protected override AssetFileAcceptResult AcceptFile(AssetFile file)
    {
        var path = file.Path;
        var audio = AudioLoader.IsLoadableAudioFile(path);
        if (audio)
        {
            var slash = path.IndexOf('/');
            if (slash > 0 && RobustClientPackaging.ClientIgnoredResources.Contains(path[..slash]))
                return AssetFileAcceptResult.Pass;
        }
        else if (!path.StartsWith("Textures/", StringComparison.Ordinal))
        {
            return AssetFileAcceptResult.Pass;
        }

        if (path.Contains('\r') || path.Contains('\n'))
            throw new InvalidDataException($"Invalid resource path: {path}");

        if (path.EndsWith(".rsi/meta.json", StringComparison.Ordinal))
        {
            using var stream = file.Open();
            var metadata = RsiLoading.LoadRsiMetadata(stream);
            var directory = path[..^"meta.json".Length];
            lock (_states)
            {
                foreach (var state in metadata.States)
                    _states.Add($"/{directory}{state.StateId}.png");
            }
        }

        if (!path.EndsWith(".svg", StringComparison.Ordinal))
        {
            lock (_paths)
                _paths.Add("/" + path);
        }

        return audio ? AssetFileAcceptResult.Pass : AssetFileAcceptResult.Consumed;
    }

    protected override void AcceptFinished()
    {
        foreach (var state in _states)
        {
            if (!_paths.Contains(state))
                throw new InvalidDataException($"Missing RSI state file: {state}");
        }

        _paths.RemoveWhere(path => path.Contains(".rsi/", StringComparison.Ordinal) &&
                                   path.EndsWith(".png", StringComparison.Ordinal) && !_states.Contains(path));
        if (_paths.Count == 0)
            return;

        var paths = string.Join('\n', _paths.Order(StringComparer.Ordinal));
        SendFileFromMemory(ResPathSerializer.PackagedPathsFile, Encoding.UTF8.GetBytes(paths));
    }
}
// Mono End
