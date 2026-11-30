namespace ServiceLib.Manager;

public class GroupProfileManager
{
    public static async Task<bool> HasCycle(ProfileItem item)
    {
        return await HasCycle(item.IndexId, item.GetProtocolExtra());
    }

    public static async Task<bool> HasCycle(string? indexId, ProtocolExtraItem? extraInfo)
    {
        return await HasCycle(indexId, extraInfo, [], []);
    }

    private static async Task<bool> HasCycle(string? indexId, ProtocolExtraItem? extraInfo, HashSet<string> visited, HashSet<string> stack)
    {
        if (indexId.IsNullOrEmpty() || extraInfo == null)
        {
            return false;
        }

        if (stack.Contains(indexId))
        {
            return true;
        }

        if (visited.Contains(indexId))
        {
            return false;
        }

        visited.Add(indexId);
        stack.Add(indexId);

        try
        {
            if (extraInfo.GroupType.IsNullOrEmpty())
            {
                return false;
            }

            if (extraInfo.ChildItems.IsNullOrEmpty())
            {
                return false;
            }

            var childIds = Utils.String2List(extraInfo.ChildItems)
                ?.Where(p => !string.IsNullOrEmpty(p))
                .ToList();
            if (childIds == null)
            {
                return false;
            }

            var childItems = await AppManager.Instance.GetProfileItemsByIndexIds(childIds);
            foreach (var childItem in childItems)
            {
                if (await HasCycle(childItem.IndexId, childItem.GetProtocolExtra(), visited, stack))
                {
                    return true;
                }
            }

            return false;
        }
        finally
        {
            stack.Remove(indexId);
        }
    }

    public static async Task<(List<ProfileItem> Items, ProtocolExtraItem? Extra)> GetChildProfileItems(ProfileItem profileItem)
    {
        var protocolExtra = profileItem.GetProtocolExtra();
        return (await GetChildProfileItemsByProtocolExtra(protocolExtra), protocolExtra);
    }

    public static async Task<List<ProfileItem>> GetChildProfileItemsByProtocolExtra(ProtocolExtraItem? protocolExtra)
    {
        if (protocolExtra == null)
        {
            return [];
        }

        var subscriptionItems = await GetSubChildProfileItems(protocolExtra);
        var selectedItems = await GetSelectedChildProfileItems(protocolExtra);
        return protocolExtra.MultipleLoad == EMultipleLoad.PrimaryFirst
            ? [.. selectedItems.Concat(subscriptionItems).DistinctBy(item => item.IndexId)]
            : [.. subscriptionItems, .. selectedItems];
    }

    internal static bool IsPrimaryFirstGroup(ProfileItem item) =>
        item.ConfigType == EConfigType.PolicyGroup && item.GetProtocolExtra().MultipleLoad == EMultipleLoad.PrimaryFirst;

    internal static bool IsValidPrimaryNode(ProfileItem item) =>
        !item.IndexId.IsNullOrEmpty()
        && (Global.XraySupportConfigType.Contains(item.ConfigType) || item.ConfigType == EConfigType.Outbound)
        && NodeValidator.Validate(item, ECoreType.Xray).Success
        && (item.ConfigType != EConfigType.Outbound
            || File.Exists(item.Address)
            || (!item.Address.IsNullOrEmpty() && File.Exists(Utils.GetConfigPath(item.Address))));

    internal static async Task<bool> UsesUpdatedPrimaryFirstSubscription(Config config, ProfileItem? activeProfile,
        IReadOnlySet<string> updatedSubscriptions)
    {
        if (activeProfile == null || AppManager.Instance.GetCoreType(activeProfile, activeProfile.ConfigType) != ECoreType.Xray)
        {
            return false;
        }
        bool HasUpdatedSubscription(ProfileItem item) =>
            IsPrimaryFirstGroup(item) && item.GetProtocolExtra().SubChildItems is { } subId && updatedSubscriptions.Contains(subId);

        if (HasUpdatedSubscription(activeProfile))
        {
            return true;
        }

        var routing = await ConfigHandler.GetDefaultRouting(config);
        var rules = JsonUtils.Deserialize<List<RulesItem>>(routing?.RuleSet) ?? [];
        foreach (var target in rules.Where(rule => rule.Enabled && rule.RuleType != ERuleType.DNS
                     && !rule.OutboundTag.IsNullOrEmpty() && !Global.OutboundTags.Contains(rule.OutboundTag))
                     .Select(rule => rule.OutboundTag).Distinct())
        {
            var profile = await AppManager.Instance.GetProfileItemViaRemarks(target);
            if (profile != null && HasUpdatedSubscription(profile))
            {
                return true;
            }
        }
        return false;
    }

    internal static async Task<List<ProfileItem>> GetSelectedChildProfileItems(ProtocolExtraItem? extra)
    {
        if (extra == null || extra.ChildItems.IsNullOrEmpty())
        {
            return [];
        }
        var childProfileIds = Utils.String2List(extra.ChildItems)
            ?.Where(p => !string.IsNullOrEmpty(p))
            .ToList() ?? [];
        if (childProfileIds.Count == 0)
        {
            return [];
        }

        var ordered = await AppManager.Instance.GetProfileItemsOrderedByIndexIds(childProfileIds);
        return ordered;
    }

    internal static async Task<List<ProfileItem>> GetSubChildProfileItems(ProtocolExtraItem? extra)
    {
        if (extra == null || extra.SubChildItems.IsNullOrEmpty())
        {
            return [];
        }
        var childProfiles = await AppManager.Instance.ProfileItems(extra.SubChildItems ?? string.Empty);

        return childProfiles?.Where(p =>
                p != null &&
                p.IsValid() &&
                (!p.ConfigType.IsComplexType() || p.ConfigType == EConfigType.Outbound) &&
                Utils.IsRegexMatch(p.Remarks, extra.Filter)
            )
            .ToList() ?? [];
    }

    public static async Task<Dictionary<string, ProfileItem>> GetAllChildProfileItems(ProfileItem profileItem)
    {
        var itemMap = new Dictionary<string, ProfileItem>();
        var visited = new HashSet<string>();

        await CollectChildItems(profileItem, itemMap, visited);

        return itemMap;
    }

    private static async Task CollectChildItems(ProfileItem profileItem, Dictionary<string, ProfileItem> itemMap,
        HashSet<string> visited)
    {
        var (childItems, _) = await GetChildProfileItems(profileItem);
        foreach (var child in childItems.Where(child => visited.Add(child.IndexId)))
        {
            itemMap[child.IndexId] = child;

            if (child.ConfigType.IsGroupType())
            {
                await CollectChildItems(child, itemMap, visited);
            }
        }
    }
}
