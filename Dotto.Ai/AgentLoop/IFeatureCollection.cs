using System.Diagnostics.CodeAnalysis;

namespace Dotto.Ai.AgentLoop;

/// <summary>
/// Read-only view of the per-run features, for a hook body that wants to look before its step runs.
/// Writing goes through <see cref="FeatureCollection"/>, which only the mutable <see cref="AgentRun"/>
/// exposes.
/// </summary>
public interface IFeatureCollection
{
    T? Get<T>() where T : class;

    bool TryGet<T>([NotNullWhen(true)] out T? feature) where T : class;
}
