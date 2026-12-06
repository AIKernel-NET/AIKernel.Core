using System.Collections.Immutable;
using AIKernel.Contracts.SceneControl;
using AIKernel.Core.SceneControl;

namespace Samples.Capabilities.Scenes;

/// <summary>In-process example with an immutable set of installed asset versions.</summary>
public sealed class ReferenceScene(string sceneId, IEnumerable<SceneAssetReference> assets, Func<string?> authorizedCaller,
    Func<SceneControlValue, bool> validateControl, TimeProvider? clock = null)
    : LocalScene(sceneId, assets.ToImmutableHashSet().Contains, authorizedCaller, validateControl, clock);
