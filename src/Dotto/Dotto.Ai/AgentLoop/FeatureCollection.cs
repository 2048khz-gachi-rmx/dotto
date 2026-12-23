using System.Diagnostics.CodeAnalysis;

namespace Dotto.Ai.AgentLoop;

/// <summary>
/// Typed slots shared by everything that touches one run: the invoker sets a feature up before the
/// run starts, a tool looks it up through its closure over the run, and a hook reads the same
/// instance. This is the channel between tools and hooks that the loop itself deliberately does not
/// model — it never inspects a feature.
/// <para>
/// Register and read under the same type. To share a feature by its interface, register it as that
/// interface: <c>features.Set&lt;ISessionForkFeature&gt;(fork)</c> is found by
/// <c>Get&lt;ISessionForkFeature&gt;()</c>, but not by <c>Get&lt;SessionFork&gt;()</c>.
/// </para>
/// <para>
/// Not thread-safe, and does not need to be: features are set while the run is being built, read in
/// hook bodies and in tool calls, and written in steps — all of which the loop runs one at a time on
/// one thread, because tool calls in a batch are executed serially (the same default as
/// <c>FunctionInvokingChatClient</c>, whose <c>AllowConcurrentInvocation</c> is false). If tool
/// execution is ever made concurrent, a tool that writes a feature must be the only writer of that
/// slot in the turn: two tools writing one slot from parallel tasks would race.
/// </para>
/// </summary>
public sealed class FeatureCollection : IFeatureCollection
{
    private readonly Dictionary<Type, object> _features = [];

    public T? Get<T>() where T : class =>
        _features.TryGetValue(typeof(T), out var feature) ? (T)feature : null;

    public bool TryGet<T>([NotNullWhen(true)] out T? feature) where T : class
    {
        if (_features.TryGetValue(typeof(T), out var found))
        {
            feature = (T)found;
            return true;
        }

        feature = null;
        return false;
    }

    /// <summary>Adds or replaces the feature registered under <typeparamref name="T"/>.</summary>
    public void Set<T>(T feature) where T : class => _features[typeof(T)] = feature;

    public bool Remove<T>() where T : class => _features.Remove(typeof(T));
}
