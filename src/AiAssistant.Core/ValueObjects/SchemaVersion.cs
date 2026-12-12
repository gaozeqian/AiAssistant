namespace AiAssistant.Core.ValueObjects;

/// <summary>
/// Schema version value object. 0.2.0 introduces a single redesigned baseline (<see cref="Current"/>);
/// databases without <c>schema_info</c> are treated as pre-0.2 and refused rather than migrated.
/// Downgrade writes are strictly prohibited.
/// </summary>
public readonly record struct SchemaVersion(int Number, string Name) : IComparable<SchemaVersion>
{
    public static readonly SchemaVersion Empty = new(0, "Uninitialized");
    public static readonly SchemaVersion Current = new(20, "S20_Baseline");

    public int CompareTo(SchemaVersion other) => Number.CompareTo(other.Number);

    public bool IsNewerThan(SchemaVersion other) => Number > other.Number;

    public static bool operator <(SchemaVersion left, SchemaVersion right) => left.CompareTo(right) < 0;
    public static bool operator <=(SchemaVersion left, SchemaVersion right) => left.CompareTo(right) <= 0;
    public static bool operator >(SchemaVersion left, SchemaVersion right) => left.CompareTo(right) > 0;
    public static bool operator >=(SchemaVersion left, SchemaVersion right) => left.CompareTo(right) >= 0;
}
