// Explicit test fixture helper of local-alliance-member-cap-v1 (docs/local-rules/alliance-member-cap.md): completes alliance
// technique levels and all their original prerequisites (alliancetechnique_technique PreType/PreLevel of every level) only
// through the regular store paths: LocalAllianceStore.Donate (members' own resources, else gems), StartResearch (an officer,
// warehouse costs) and CompleteDueTechniques after the research time. No direct writes. Used by the prepared client fixture
// (Test-LocalArk.ps1 -Fixture team3) and by the component checks; both pass the explicit test aids testPointFactor /
// testCostFactor (and testDurationFactor or a manual clock), otherwise the original grind takes weeks.
public static class LocalAllianceTechniqueFixture
{
    // Levels to research in a valid order: every level after the prerequisites of exactly that level.
    public static List<(int Type,int Level)> Plan(LocalAllianceExtRules ext,IReadOnlyDictionary<int,int> current,IEnumerable<(int Type,int Level)> targets)
    {
        var levels=new Dictionary<int,int>(current);var order=new List<(int Type,int Level)>();
        void Need(int type,int level,int depth)
        {
            if(depth>64)throw new InvalidDataException("Alliance technique prerequisite chain too deep at "+type);
            while(levels.GetValueOrDefault(type)<level)
            {
                var next=levels.GetValueOrDefault(type)+1;
                var row=ext.Row(type,next)??throw new InvalidDataException($"Alliance technique {type} has no level {next}");
                foreach(var p in row.Pre)Need(p.Type,p.Level,depth+1);
                levels[type]=next;order.Add((type,next));
            }
        }
        foreach(var t in targets)Need(t.Type,t.Level,0);
        return order;
    }

    // waitUntil(ms): returns once the store clock reached ms (sleep for the real clock, advance for a manual clock).
    public static (int Levels,int Donations) Complete(LocalAllianceStore store,Func<long,long> accountOf,long alliance,long researcher,long[] donors,
        IEnumerable<(int Type,int Level)> targets,Action<long> waitUntil,Action<string>? log=null)
    {
        var ext=store.Rules.Ext??throw new InvalidDataException("Alliance technique (local-alliance-ext-v1) required");
        var plan=Plan(ext,store.TechNodes(alliance).ToDictionary(n=>n.Type,n=>n.Level),targets);
        var donations=0;var guard=0;
        foreach(var (type,level) in plan)
        {
            var row=ext.Row(type,level)!;
            while(true)
            {
                if(++guard>100_000)throw new InvalidOperationException("Alliance technique fixture does not progress");
                var nodes=store.TechNodes(alliance);
                var node=nodes.FirstOrDefault(n=>n.Type==type)??new LocalAllianceTechNode(type,0,0,0,0);
                if(node.Level>=level)break;
                // One research per alliance: wait for a running one (also from an interrupted earlier run).
                if(nodes.FirstOrDefault(n=>n.End>0) is {} running){waitUntil(running.End);store.CompleteDueTechniques();continue;}
                if(node.Points<row.TechniquePoint)
                {
                    var codes=new List<string>();var done=false;
                    foreach(var donor in donors)
                    {
                        foreach(var kind in new[]{1,2})
                        {
                            var d=store.Donate(accountOf(donor),donor,type,node.Level,kind);
                            if(d.Code==LocalAllianceCodes.Ok){donations++;done=true;break;}
                            codes.Add($"{donor}/{kind}:{d.Code}");
                        }
                        if(done)break;
                    }
                    if(!done)throw new InvalidDataException($"No donor can donate to technique {type} level {level}: "+string.Join(",",codes));
                    continue;
                }
                var started=store.StartResearch(accountOf(researcher),researcher,type);
                if(started.Code!=LocalAllianceCodes.Ok)throw new InvalidDataException($"Research {type} level {level} not started: code {started.Code}");
                log?.Invoke($"technique {type} level {level} started");
            }
        }
        return(plan.Count,donations);
    }
}
