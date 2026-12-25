using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

// Scan only the enabled desktop instances. A quota failure may land between
// two polls, but a failure from before monitoring started must never replay.
sealed class RelayDiscovery {
    internal static readonly string OffFile=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"auto-relay-off.mode");
    readonly HashSet<string> dismissed=new HashSet<string>(StringComparer.Ordinal);
    static string Key(int profile,string id,string turn)=>profile+"/"+id+"/"+turn;
    internal void Dismiss(AutoRelay job)=>dismissed.Add(Key(job.Profile,job.Id,job.Turn));
    internal void Dismiss(Relay.Chat c)=>dismissed.Add(Key(c.profile,c.id,c.turn));
    internal bool Allowed(Relay.Chat c)=>!dismissed.Contains(Key(c.profile,c.id,c.turn));
    internal static bool Candidate(Relay.Chat c,Quota q,long launched,long since){
        if(!AutoRelay.Low(q) || string.IsNullOrEmpty(c?.turn) || c.started<=0 || c.started<launched)return false;
        return AutoRelay.Running(c) || (c.idle && c.status=="failed" && c.ended>since);
    }
    internal static async Task<List<Relay.Chat>> Scan(long since){
        var map=await Profiles.ProcessesAsync().ConfigureAwait(false);
        return Scan(map.Values,map.StartSeconds(),since);
    }
    internal static List<Relay.Chat> Scan(IEnumerable<int> profiles,long[] starts,long since){
        var candidates=new List<Relay.Chat>();
        foreach(int i in profiles.Concat(RelayWorker.RecentProfiles()).Distinct()){
            if(i>=Profiles.EnabledCount || i==Profiles.LoginTarget)continue;
            try{
                var q=Quota.Read(Profiles.Homes[i],true);
                if(!AutoRelay.Low(q))continue;
                foreach(var chat in RunningTasks.Chats(i)){
                    long launched=RelayWorker.Track(chat)?0:starts[i];
                    if(Candidate(chat,q,launched,since))candidates.Add(chat);
                }
            }catch(Exception){/* A locked profile must not stall other accounts. */}
        }
        return candidates;
    }
}
