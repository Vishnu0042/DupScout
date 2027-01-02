namespace DupScout.Tests;

/// <summary>
/// Tests touching the static EmbeddingConfig also measure process-wide numbers (allocations), so this collection runs
/// alone: never in parallel with other test collections.
/// </summary>
[CollectionDefinition("EmbeddingConfig", DisableParallelization = true)]
public sealed class EmbeddingConfigCollection { }

// wall-clock limits mean nothing while hundreds of other tests share the processor
[CollectionDefinition("Timing", DisableParallelization = true)]
public class TimingCollection { }
