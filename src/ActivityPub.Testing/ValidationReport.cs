namespace ActivityPub.Testing;

/// <summary>Identifies the compact ActivityStreams document profile to check.</summary>
public enum DocumentKind
{
    /// <summary>An ActivityPub actor.</summary>
    Actor,
    /// <summary>An outbox OrderedCollection or OrderedCollectionPage.</summary>
    Outbox,
    /// <summary>A federated activity.</summary>
    Activity
}

/// <summary>Distinguishes failed requirements from recommendations and coverage limits.</summary>
public enum IssueSeverity
{
    /// <summary>A checked requirement failed.</summary>
    Error,
    /// <summary>A recommendation or coverage limitation needs attention.</summary>
    Warning
}

/// <summary>A diagnostic suitable for tests, command lines, and future user interfaces.</summary>
/// <param name="Code">Stable rule identifier.</param>
/// <param name="Severity">Diagnostic severity.</param>
/// <param name="Path">JSON path, optionally prefixed by the fetched document URI.</param>
/// <param name="Message">Actionable explanation.</param>
/// <param name="Specification">Rule reference.</param>
public sealed record ValidationIssue(
    string Code, IssueSeverity Severity, string Path, string Message, string Specification);

/// <summary>The outcome of the checks performed, not a full conformance certification.</summary>
/// <param name="Issues">Failures, recommendations, and coverage limits.</param>
/// <param name="DocumentsChecked">Number of documents inspected.</param>
public sealed record ValidationReport(IReadOnlyList<ValidationIssue> Issues, int DocumentsChecked = 1)
{
    /// <summary>Whether all checked requirements passed. Warnings do not fail this property.</summary>
    public bool IsValid => Issues.All(issue => issue.Severity != IssueSeverity.Error);

    /// <summary>Whether recommendations or coverage limitations were reported.</summary>
    public bool HasWarnings => Issues.Any(issue => issue.Severity == IssueSeverity.Warning);
}
