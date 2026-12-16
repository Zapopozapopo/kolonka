namespace Kolonka.Core.Discovery;

/// <summary>
/// Hook for AirPlay 2 receiver groups (HomePod stereo pairs / rooms), based on the mDNS TXT fields <c>pgid</c> (parent group id),
/// <c>igl</c> (is group leader) and <c>gcgl</c> (group contains group leader). UNVERIFIED on hardware (the owner has a single HomePod):
/// the assumption is that a sender streams to the leader only and the leader relays to the other members.
/// </summary>
public static class DeviceGrouping
{
    /// <summary>
    /// Devices that share a <c>pgid</c> are one logical target: keeps only the leader (<c>igl=1</c>, else the first by name). Devices without
    /// a group are returned unchanged. Order is preserved.
    /// </summary>
    public static IReadOnlyList<AirPlayDevice> CollapseGroups(IEnumerable<AirPlayDevice> devices)
    {
        var list = devices.ToList();
        var keep = new HashSet<AirPlayDevice>(list);
        foreach (var g in list.Where(d => d.ParentGroupId != null).GroupBy(d => d.ParentGroupId!).Where(g => g.Count() > 1))
        {
            var leader = g.FirstOrDefault(d => d.IsGroupLeader) ?? g.OrderBy(d => d.Name, StringComparer.Ordinal).First();
            foreach (var d in g) if (d != leader) keep.Remove(d);
        }
        return list.Where(keep.Contains).ToList();
    }
}
