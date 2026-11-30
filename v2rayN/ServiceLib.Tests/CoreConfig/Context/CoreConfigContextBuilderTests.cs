namespace ServiceLib.Tests.CoreConfig.Context;

public class CoreConfigContextBuilderTests
{
    [Test]
    public async Task ResolveNodeAsync_PrimaryFirst_KeepsPrimaryAndRefreshesFilteredSubscription()
    {
        var config = CoreConfigTestFactory.CreateConfig();
        var subscriptionId = NewId("subscription");
        var primary = CoreConfigTestFactory.CreateSocksNode(ECoreType.Xray, NewId("primary"), "DE primary");
        var backup = CoreConfigTestFactory.CreateSocksNode(ECoreType.Xray, NewId("backup"), "DE backup");
        var excluded = CoreConfigTestFactory.CreateSocksNode(ECoreType.Xray, NewId("excluded"), "US backup");
        primary.Subid = backup.Subid = excluded.Subid = subscriptionId;
        var group = CoreConfigTestFactory.CreatePolicyGroupNode(ECoreType.Xray, NewId("group"), "Primary First", [primary.IndexId]);
        group.SetProtocolExtra(group.GetProtocolExtra() with
        {
            MultipleLoad = EMultipleLoad.PrimaryFirst,
            SubChildItems = subscriptionId,
            Filter = "^DE ",
        });
        await UpsertProfilesAsync(primary, backup, excluded, group);

        var reloaded = await AppManager.Instance.GetProfileItem(group.IndexId);
        await reloaded!.GetProtocolExtra().MultipleLoad.Should().BeEqualTo(EMultipleLoad.PrimaryFirst);
        var (preview, _) = await GroupProfileManager.GetChildProfileItems(reloaded);
        await preview.Select(item => item.IndexId).SequenceEqual([primary.IndexId, backup.IndexId]).Should().BeTrue();

        var context = CoreConfigTestFactory.CreateContext(config, reloaded, ECoreType.Xray);
        var (_, result) = await CoreConfigContextBuilder.ResolveNodeAsync(context, reloaded, false);
        await result.Success.Should().BeTrue();
        var generated = new CoreConfigV2rayService(context).GenerateClientConfigContent();
        await generated.Success.Should().BeTrue();
        var firstConfig = JsonUtils.Deserialize<V2rayConfig>(generated.Data!.ToString())!;
        await firstConfig.outbounds.Should().Contain(o => o.tag.EndsWith("-DE backup", StringComparison.Ordinal));
        await firstConfig.outbounds.Any(o => o.tag.EndsWith("-DE primary", StringComparison.Ordinal)).Should().BeFalse();
        await firstConfig.observatory!.probeInterval.Should().BeEqualTo("15s");
        await reloaded.GetProtocolExtra().ChildItems.Should().BeEqualTo(primary.IndexId);

        backup.Remarks = "US moved";
        excluded.Remarks = "DE added";
        await UpsertProfilesAsync(backup, excluded);
        var (_, refreshResult) = await CoreConfigContextBuilder.ResolveNodeAsync(context, reloaded, false);
        await refreshResult.Success.Should().BeTrue();
        var refreshed = new CoreConfigV2rayService(context).GenerateClientConfigContent();
        await refreshed.Success.Should().BeTrue();
        var refreshedConfig = JsonUtils.Deserialize<V2rayConfig>(refreshed.Data!.ToString())!;
        await refreshedConfig.outbounds.Should().Contain(o => o.tag.EndsWith("-DE added", StringComparison.Ordinal));
        await refreshedConfig.outbounds.Any(o => o.tag.EndsWith("-DE backup", StringComparison.Ordinal)).Should().BeFalse();
    }

    [Test]
    public async Task ResolveNodeAsync_PrimaryFirst_DoesNotPromoteSubscriptionMemberWhenPrimaryIsMissing()
    {
        var config = CoreConfigTestFactory.CreateConfig();
        var backup = CoreConfigTestFactory.CreateSocksNode(ECoreType.Xray, NewId("backup"), "backup");
        backup.Subid = NewId("subscription");
        var group = CoreConfigTestFactory.CreatePolicyGroupNode(ECoreType.Xray, NewId("group"), "Primary First", [NewId("missing")]);
        group.SetProtocolExtra(group.GetProtocolExtra() with
        {
            MultipleLoad = EMultipleLoad.PrimaryFirst,
            SubChildItems = backup.Subid,
        });
        await UpsertProfilesAsync(backup);
        var context = CoreConfigTestFactory.CreateContext(config, group, ECoreType.Xray);

        var (_, result) = await CoreConfigContextBuilder.ResolveNodeAsync(context, group, false);

        await result.Success.Should().BeFalse();
    }

    [Test]
    public async Task GenerateClientConfigContent_PrimaryFirstRouting_KeepsExplicitNodeRouteWithNoBackups()
    {
        var config = CoreConfigTestFactory.CreateConfig();
        var primary = CoreConfigTestFactory.CreateSocksNode(ECoreType.Xray, NewId("primary"), "Primary");
        var group = CoreConfigTestFactory.CreatePolicyGroupNode(ECoreType.Xray, NewId("group"), "Primary First", [primary.IndexId]);
        group.SetProtocolExtra(group.GetProtocolExtra() with { MultipleLoad = EMultipleLoad.PrimaryFirst });
        await UpsertProfilesAsync(primary, group);
        var defaultNode = CoreConfigTestFactory.CreateSocksNode(ECoreType.Xray, NewId("default"), "Default");
        var context = CoreConfigTestFactory.CreateContext(config, defaultNode, ECoreType.Xray);
        context.AllProxiesMap[$"remark:{group.Remarks}"] = group;
        context.AllProxiesMap[$"remark:{primary.Remarks}"] = primary;
        context.RoutingItem!.RuleSet = JsonUtils.Serialize(new List<RulesItem>
        {
            new() { Enabled = true, Domain = ["full:fixed.example"], OutboundTag = primary.Remarks },
            new() { Enabled = true, Domain = ["full:group.example"], OutboundTag = group.Remarks },
        });
        var (_, validation) = await CoreConfigContextBuilder.ResolveNodeAsync(context, group, false);
        await validation.Success.Should().BeTrue();

        var generated = new CoreConfigV2rayService(context).GenerateClientConfigContent();
        await generated.Success.Should().BeTrue();
        var output = JsonUtils.Deserialize<V2rayConfig>(generated.Data!.ToString())!;
        var fixedRoute = output.routing.rules.Single(rule => rule.domain?.Contains("full:fixed.example") == true);
        var routedGroup = output.routing.rules.Single(rule => rule.domain?.Contains("full:group.example") == true);
        await fixedRoute.outboundTag.Should().StartWith($"{primary.IndexId}-");
        await output.outbounds.Should().Contain(outbound => outbound.tag == fixedRoute.outboundTag && outbound.protocol == "socks");
        await fixedRoute.balancerTag.Should().BeNull();

        var main = output.routing.balancers!.Single(balancer => balancer.tag == routedGroup.balancerTag);
        var fallback = output.outbounds.Single(outbound => outbound.tag == main.fallbackTag);
        var fallbackRule = output.routing.rules[0];
        var backup = output.routing.balancers!.Single(balancer => balancer.tag == fallbackRule.balancerTag);
        await main.strategy!.type.Should().BeEqualTo("roundRobin");
        await main.selector!.Count.Should().BeEqualTo(1);
        await output.outbounds.Count(outbound => outbound.tag.StartsWith(main.selector[0], StringComparison.Ordinal))
            .Should().BeEqualTo(1);
        await fallback.protocol.Should().BeEqualTo("loopback");
        await fallbackRule.inboundTag!.Single().Should().BeEqualTo(fallback.settings.inboundTag);
        await backup.strategy!.type.Should().BeEqualTo("leastPing");
        await output.outbounds.Should().Contain(outbound => outbound.tag == backup.fallbackTag && outbound.protocol == "blackhole");
        await output.observatory!.subjectSelector!.Should().Contain(main.selector[0]);
    }

    [Test]
    public async Task ResolveNodeAsync_DirectCycleDependency_ShouldFailWithCycleError()
    {
        var config = CoreConfigTestFactory.CreateConfig();
        CoreConfigTestFactory.BindAppManagerConfig(config);

        var groupAId = NewId("group-a");
        var groupBId = NewId("group-b");
        var groupA = CoreConfigTestFactory.CreatePolicyGroupNode(ECoreType.Xray, groupAId, "group-a", [groupBId]);
        var groupB = CoreConfigTestFactory.CreatePolicyGroupNode(ECoreType.Xray, groupBId, "group-b", [groupAId]);

        await UpsertProfilesAsync(groupA, groupB);

        var context = CoreConfigTestFactory.CreateContext(config, groupA, ECoreType.Xray);
        context.AllProxiesMap.Clear();

        var (_, validatorResult) = await CoreConfigContextBuilder.ResolveNodeAsync(context, groupA, false);

        await validatorResult.Success.Should().BeFalse();
        await validatorResult.Errors.Should().Contain(ContainsCycleDependencyMessage);
        await context.AllProxiesMap.Should().NotContainKey(groupA.IndexId);
        await context.AllProxiesMap.Should().NotContainKey(groupB.IndexId);
    }

    [Test]
    public async Task ResolveNodeAsync_IndirectCycleDependency_ShouldFailWithCycleError()
    {
        var config = CoreConfigTestFactory.CreateConfig();
        CoreConfigTestFactory.BindAppManagerConfig(config);

        var groupAId = NewId("group-a");
        var groupBId = NewId("group-b");
        var groupCId = NewId("group-c");
        var groupA = CoreConfigTestFactory.CreatePolicyGroupNode(ECoreType.Xray, groupAId, "group-a", [groupBId]);
        var groupB = CoreConfigTestFactory.CreatePolicyGroupNode(ECoreType.Xray, groupBId, "group-b", [groupCId]);
        var groupC = CoreConfigTestFactory.CreatePolicyGroupNode(ECoreType.Xray, groupCId, "group-c", [groupAId]);

        await UpsertProfilesAsync(groupA, groupB, groupC);

        var context = CoreConfigTestFactory.CreateContext(config, groupA, ECoreType.Xray);
        context.AllProxiesMap.Clear();

        var (_, validatorResult) = await CoreConfigContextBuilder.ResolveNodeAsync(context, groupA, false);

        await validatorResult.Success.Should().BeFalse();
        await validatorResult.Errors.Should().Contain(ContainsCycleDependencyMessage);
        await context.AllProxiesMap.Should().NotContainKey(groupA.IndexId);
        await context.AllProxiesMap.Should().NotContainKey(groupB.IndexId);
        await context.AllProxiesMap.Should().NotContainKey(groupC.IndexId);
    }

    [Test]
    public async Task ResolveNodeAsync_CycleWithValidBranch_ShouldSkipCycleAndKeepValidChild()
    {
        var config = CoreConfigTestFactory.CreateConfig();
        CoreConfigTestFactory.BindAppManagerConfig(config);

        var groupAId = NewId("group-a");
        var groupBId = NewId("group-b");
        var leafId = NewId("leaf");
        var groupA = CoreConfigTestFactory.CreatePolicyGroupNode(ECoreType.Xray, groupAId, "group-a", [groupBId, leafId]);
        var groupB = CoreConfigTestFactory.CreatePolicyGroupNode(ECoreType.Xray, groupBId, "group-b", [groupAId]);
        var leaf = CoreConfigTestFactory.CreateSocksNode(ECoreType.Xray, leafId, "leaf");

        await UpsertProfilesAsync(groupA, groupB, leaf);

        var context = CoreConfigTestFactory.CreateContext(config, groupA, ECoreType.Xray);
        context.AllProxiesMap.Clear();

        var (_, validatorResult) = await CoreConfigContextBuilder.ResolveNodeAsync(context, groupA, false);

        await validatorResult.Success.Should().BeTrue();
        await validatorResult.Errors.Should().BeEmpty();
        await validatorResult.Warnings.Should().Contain(ContainsCycleDependencyMessage);

        await context.AllProxiesMap.Should().ContainKey(leaf.IndexId);
        await context.AllProxiesMap.Should().ContainKey(groupA.IndexId);
        await context.AllProxiesMap.Should().NotContainKey(groupB.IndexId);
        await groupA.GetProtocolExtra().ChildItems.Should().BeEqualTo(leaf.IndexId);
    }

    private static string NewId(string prefix)
    {
        return $"{prefix}-{Guid.NewGuid():N}";
    }

    private static bool ContainsCycleDependencyMessage(string message)
    {
        return message.Contains("cycle dependency", StringComparison.OrdinalIgnoreCase)
               || message.Contains("循环依赖", StringComparison.Ordinal)
               || message.Contains("循環依賴", StringComparison.Ordinal)
               || message.Contains("циклическую зависимость", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task UpsertProfilesAsync(params ProfileItem[] profiles)
    {
        SQLiteHelper.Instance.CreateTable<ProfileItem>();
        foreach (var profile in profiles)
        {
            await SQLiteHelper.Instance.ReplaceAsync(profile);
        }
    }
}
