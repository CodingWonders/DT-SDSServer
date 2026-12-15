using Sds.Data.Entities;

namespace Sds.Core.Util;

/// <summary>
/// Value comparison shared by driver group filters and install image filters (WDS
/// "Equal;AtLeastOneOf" rules).
/// </summary>
public static class FilterMatching
{
    /// <summary>
    /// Include: the client value must equal one of the values. Exclude: it must equal none of
    /// them. Comparison is case insensitive and ignores surrounding blanks. A missing client
    /// value fails an Include filter and passes an Exclude filter.
    /// </summary>
    public static bool Matches(DriverFilterPolicy policy, IEnumerable<string> values, string? value) =>
        Apply(policy, value is not null && values.Any(v => string.Equals(v.Trim(), value.Trim(), StringComparison.OrdinalIgnoreCase)));

    /// <summary>Turns "the value is in the list" into the filter result for a policy.</summary>
    public static bool Apply(DriverFilterPolicy policy, bool hit) => policy == DriverFilterPolicy.Include ? hit : !hit;
}
