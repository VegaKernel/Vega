using Vega.Contracts.Players;
using Vega.Contracts.Scenes;
using Vega.Contracts.Worlds;

namespace Vega.Core.Scenes;

// Mutated under SceneRuntime's lock alongside the visible overlay and its exact observer session.
internal sealed class SceneSignSessions
{
    internal readonly Dictionary<(WorldId World, PlayerId Player), SceneVirtualSignReadRequest> Reads = [];
    internal readonly Dictionary<(WorldId World, PlayerId Player), SceneVirtualSignReadRequest> Editors = [];
    internal readonly Dictionary<(WorldId World, PlayerId Player), SceneVirtualSignEditRequest> Edits = [];
    internal readonly Dictionary<(WorldId World, PlayerId Player), Presentation> Presentations = [];

    internal sealed class Presentation
    {
        // Keep assigned client indices reserved for interception after a provider moves or
        // unloads. An actual canonical read/response can reclaim one, or session closure clears them.
        public HashSet<short> Indices { get; } = [];
        public short ActiveIndex = -1;
        public SceneVirtualSignReadRequest? Active;
        public (int X, int Y, DateTimeOffset Time)? CanonicalRead;
    }

    internal void ForgetPlayer(WorldId world, PlayerId player)
    {
        var key = (world, player);
        Reads.Remove(key);
        Editors.Remove(key);
        Edits.Remove(key);
        Presentations.Remove(key);
    }

    internal void ForgetOverlay(SceneId scene, OverlayId? overlay = null)
    {
        bool Matches(SceneVirtualSignSnapshot sign) => sign.SceneId == scene &&
            (overlay is null || sign.OverlayId == overlay.Value);

        foreach (var (key, read) in Reads)
            if (Matches(read.Sign)) Reads.Remove(key);
        foreach (var (key, editor) in Editors)
            if (Matches(editor.Sign)) Editors.Remove(key);
        foreach (var (key, edit) in Edits)
            if (Matches(edit.Sign)) Edits.Remove(key);
        foreach (var presentation in Presentations.Values)
        {
            if (presentation.Active is not { } active || !Matches(active.Sign)) continue;
            presentation.Active = null;
            presentation.ActiveIndex = -1;
        }
    }
}
