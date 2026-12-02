namespace ActivityPub.Testing;

/// <summary>Bounds network work. Reaching a bound is reported as a coverage warning.</summary>
public sealed record ProbeOptions
{
    /// <summary>Maximum collection pages inspected, including the root. Defaults to three.</summary>
    public int MaxPages { get; init; } = 3;

    /// <summary>Maximum linked activities fetched across the outbox. Defaults to twenty.</summary>
    public int MaxItems { get; init; } = 20;

    /// <summary>Maximum bytes read per response. Defaults to one MiB.</summary>
    public int MaxResponseBytes { get; init; } = 1024 * 1024;

    /// <summary>Per-request timeout, including reading the body. Defaults to ten seconds.</summary>
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(10);

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxPages, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(MaxItems);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxResponseBytes, 1);
        if (RequestTimeout <= TimeSpan.Zero || RequestTimeout.TotalMilliseconds > uint.MaxValue - 1)
            throw new ArgumentOutOfRangeException(nameof(RequestTimeout));
    }
}
