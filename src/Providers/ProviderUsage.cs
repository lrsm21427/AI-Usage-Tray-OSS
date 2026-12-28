using System;
using System.Collections.Generic;

namespace CodexTray;

internal sealed record ProviderSnapshot(string Name, string Status, IReadOnlyList<ProviderUsage> Usage);

// Input includes cache hits and cache writes. CostUsd is the source's own figure, when available.
internal sealed record ProviderUsage(DateTimeOffset At, string Project, string Model, long Input, long Cached,
    long Output, decimal? CostUsd, string Session, long CacheWrite = 0);
