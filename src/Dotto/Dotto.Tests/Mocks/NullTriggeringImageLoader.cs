using Dotto.Ai.Images;
using Dotto.Ai.Tools;

namespace Dotto.Tests.Mocks;

/// <summary>Loads no images: for tests whose subject is everything after the prompt is built.</summary>
public sealed class NullTriggeringImageLoader : ITriggeringImageLoader
{
    public Task<TriggeringImageBatch> LoadAsync(
        IReadOnlyList<TriggeringImage> images, CancellationToken cancellationToken) =>
        Task.FromResult(new TriggeringImageBatch([], []));
}
