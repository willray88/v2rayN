namespace ServiceLib.Services.CoreConfig;

public partial class CoreConfigV2rayService
{
    private const string PrimaryFirstInternalTagPrefix = "v2rayn-primary-first-";
    private const string HealthCheckedBalancerTagPrefix = "v2rayn-health-checked-balancer-";
    internal const string HealthCheckedBalancerBlockTag = HealthCheckedBalancerTagPrefix + "block";
    private const string FastProbeInterval = "15s";
    private const string FastProbeTimeout = "5s";

    private bool HasHealthCheckedBalancer => _coreConfig.outbounds.Any(outbound => outbound.tag == HealthCheckedBalancerBlockTag);

    private void GenObservatory(EMultipleLoad multipleLoad, string baseTagName = Global.ProxyTag)
    {
        // Collect all existing subject selectors from both observatories
        var subjectSelectors = new List<string>();
        subjectSelectors.AddRange(_coreConfig.burstObservatory?.subjectSelector ?? []);
        subjectSelectors.AddRange(_coreConfig.observatory?.subjectSelector ?? []);

        // Case 1: exact match already exists -> nothing to do
        if (subjectSelectors.Any(baseTagName.StartsWith))
        {
            return;
        }

        // Case 2: prefix match exists -> reuse it and move to the first position
        var matched = subjectSelectors.FirstOrDefault(s => s.StartsWith(baseTagName));
        if (matched is not null)
        {
            baseTagName = matched;

            if (_coreConfig.burstObservatory?.subjectSelector?.Contains(baseTagName) == true)
            {
                _coreConfig.burstObservatory.subjectSelector.Remove(baseTagName);
                _coreConfig.burstObservatory.subjectSelector.Insert(0, baseTagName);
            }

            if (_coreConfig.observatory?.subjectSelector?.Contains(baseTagName) == true)
            {
                _coreConfig.observatory.subjectSelector.Remove(baseTagName);
                _coreConfig.observatory.subjectSelector.Insert(0, baseTagName);
            }

            return;
        }

        // Case 3: need to create or insert based on multipleLoad type
        if (multipleLoad is EMultipleLoad.LeastLoad or EMultipleLoad.Fallback)
        {
            if (_coreConfig.burstObservatory is null)
            {
                // Create new burst observatory with default ping config
                _coreConfig.burstObservatory = new BurstObservatory4Ray
                {
                    subjectSelector = [baseTagName],
                    pingConfig = new()
                    {
                        destination = AppManager.Instance.Config.SpeedTestItem.SpeedPingTestUrl,
                        interval = "5m",
                        timeout = "30s",
                        sampling = 2,
                    }
                };
            }
            else
            {
                _coreConfig.burstObservatory.subjectSelector ??= [];
                _coreConfig.burstObservatory.subjectSelector.Add(baseTagName);
            }
        }
        else if (multipleLoad is EMultipleLoad.LeastPing)
        {
            if (_coreConfig.observatory is null)
            {
                // Create new observatory with default probe config
                _coreConfig.observatory = new Observatory4Ray
                {
                    subjectSelector = [baseTagName],
                    probeUrl = AppManager.Instance.Config.SpeedTestItem.SpeedPingTestUrl,
                    probeInterval = "3m",
                    enableConcurrency = true,
                };
            }
            else
            {
                _coreConfig.observatory.subjectSelector ??= [];
                _coreConfig.observatory.subjectSelector.Add(baseTagName);
            }
        }
    }

    private void GenBalancer(EMultipleLoad multipleLoad, string tag, string? selector = null, string? fallbackTag = null)
    {
        var strategyType = multipleLoad switch
        {
            EMultipleLoad.Random => "random",
            EMultipleLoad.RoundRobin => "roundRobin",
            EMultipleLoad.LeastPing => "leastPing",
            EMultipleLoad.LeastLoad => "leastLoad",
            EMultipleLoad.Fallback => "leastLoad",
            _ => "roundRobin",
        };
        AddBalancer(new BalancersItem4Ray
        {
            selector = [selector ?? tag],
            strategy = new()
            {
                type = strategyType,
                settings = strategyType == "leastLoad"
                    ? new()
                    {
                        expected = 1,
                        tolerance = multipleLoad == EMultipleLoad.Fallback ? 0.2 : null,
                        maxRTT = multipleLoad == EMultipleLoad.Fallback ? "5000ms" : null,
                    }
                    : null,
            },
            tag = tag + Global.BalancerTagSuffix,
            fallbackTag = fallbackTag,
        });
    }

    private void AddBalancer(BalancersItem4Ray balancer)
    {
        _coreConfig.routing.balancers ??= [];
        _coreConfig.routing.balancers.Add(balancer);
    }

    private List<Outbounds4Ray> BuildProxyOutboundsAndBalancers(ProfileItem node, string tag)
    {
        if (GroupProfileManager.IsPrimaryFirstGroup(node))
        {
            return BuildPrimaryFirstOutbounds(node, tag);
        }

        var outbounds = new CoreConfigV2rayService(context with { Node = node }).BuildAllProxyOutbounds(tag);
        if (!node.ConfigType.IsGroupType())
        {
            return outbounds;
        }

        var candidates = outbounds.Select(outbound => outbound.tag)
            .Where(outboundTag => outboundTag.StartsWith(tag, StringComparison.Ordinal))
            .ToList();
        var multipleLoad = node.GetProtocolExtra().MultipleLoad ?? EMultipleLoad.LeastPing;
        if (context.RunCoreType == ECoreType.Xray && multipleLoad == EMultipleLoad.RoundRobin && candidates.Count > 0)
        {
            AddHealthCheckedBalancer(tag, candidates, outbounds);
        }
        else if (candidates.Count > 1)
        {
            GenObservatory(multipleLoad, tag);
            GenBalancer(multipleLoad, tag);
        }
        return outbounds;
    }

    private void AddHealthCheckedBalancer(string tag, List<string> candidates, List<Outbounds4Ray> outbounds)
    {
        if (!HasHealthCheckedBalancer)
        {
            _coreConfig.outbounds.Add(new() { tag = HealthCheckedBalancerBlockTag, protocol = "blackhole" });
        }

        var balancerTag = tag + Global.BalancerTagSuffix;
        var orderedTags = new List<string>(candidates.Count);
        for (var index = 0; index < candidates.Count; index++)
        {
            // Xray sorts outbound tags lexically before rotating over them.
            var orderedTag = $"{HealthCheckedBalancerTagPrefix}{tag}-member-{index:D10}";
            outbounds.Add(BuildLoopback(orderedTag, outboundTag: candidates[index]));
            orderedTags.Add(orderedTag);
        }

        AddFastObservation([.. orderedTags]);
        AddBalancer(new()
        {
            tag = balancerTag,
            selector = orderedTags,
            strategy = new() { type = "roundRobin" },
            fallbackTag = HealthCheckedBalancerBlockTag,
        });
        if (tag == Global.ProxyTag)
        {
            outbounds.Insert(0, BuildLoopback(HealthCheckedBalancerTagPrefix + "default", balancerTag: balancerTag));
        }
    }

    private List<Outbounds4Ray> BuildPrimaryFirstOutbounds(ProfileItem node, string tag)
    {
        var members = context.PrimaryFirstGroups[node.IndexId];
        var primaryTag = $"{tag}-primary-first-primary";
        var backupSelector = $"{tag}-primary-first-backup-";
        var internalTag = PrimaryFirstInternalTagPrefix + tag;
        var loopbackTag = $"{internalTag}-loopback";
        var blockTag = $"{internalTag}-block";
        var backupBalancer = $"{internalTag}-backup";

        var primary = context.AllProxiesMap[members.PrimaryId];
        var outbounds = new List<Outbounds4Ray>
        {
            new CoreConfigV2rayService(context with { Node = primary }).BuildProxyOutbound(primaryTag),
        };
        for (var index = 0; index < members.BackupIds.Count; index++)
        {
            var backup = context.AllProxiesMap[members.BackupIds[index]];
            var backupTag = $"{backupSelector}{index + 1}-{backup.Remarks}";
            outbounds.Add(new CoreConfigV2rayService(context with { Node = backup }).BuildProxyOutbound(backupTag));
        }
        outbounds.Add(BuildLoopback(loopbackTag, balancerTag: backupBalancer + Global.BalancerTagSuffix));
        outbounds.Add(new() { tag = blockTag, protocol = "blackhole" });
        if (tag == Global.ProxyTag)
        {
            // The default handler also needs to obey the policy if Xray finds no matching rule.
            outbounds.Insert(0, BuildLoopback($"{internalTag}-default", balancerTag: tag + Global.BalancerTagSuffix));
        }

        AddFastObservation(primaryTag, backupSelector);
        GenBalancer(EMultipleLoad.RoundRobin, tag, primaryTag, loopbackTag);
        GenBalancer(EMultipleLoad.LeastPing, backupBalancer, backupSelector, blockTag);
        return outbounds;
    }

    private Outbounds4Ray BuildLoopback(string tag, string? balancerTag = null, string? outboundTag = null)
    {
        var inboundTag = $"{tag}-in";
        _coreConfig.routing.rules.Insert(0, new()
        {
            type = "field",
            inboundTag = [inboundTag],
            balancerTag = balancerTag,
            outboundTag = outboundTag,
        });
        return new()
        {
            tag = tag,
            protocol = "loopback",
            settings = new() { inboundTag = inboundTag },
        };
    }

    private void AddFastObservation(params string[] selectors)
    {
        _coreConfig.observatory ??= new() { probeUrl = _config.SpeedTestItem.SpeedPingTestUrl };
        _coreConfig.observatory.probeInterval = FastProbeInterval;
        _coreConfig.observatory.enableConcurrency = true;
        _coreConfig.observatory.subjectSelector ??= [];
        _coreConfig.observatory.subjectSelector.AddRange(selectors);
    }

    private void FinalizeFastObservatory()
    {
        if (_coreConfig.burstObservatory is not { } burst || _coreConfig.observatory is not { } observatory
            || observatory.probeInterval != FastProbeInterval)
        {
            return;
        }

        // Xray resolves a single observatory. Share its health results across the active balancers.
        burst.subjectSelector = [.. (burst.subjectSelector ?? []).Concat(observatory.subjectSelector ?? []).Distinct()];
        if (burst.pingConfig is { } pingConfig)
        {
            pingConfig.interval = FastProbeInterval;
            if (HasHealthCheckedBalancer)
            {
                pingConfig.sampling = 1;
                pingConfig.timeout = FastProbeTimeout;
            }
        }
        _coreConfig.observatory = null;
    }
}
