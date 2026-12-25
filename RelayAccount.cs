using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

// Use the bundled client with the same profile isolation as browser login.
// No credential files, RPC bodies or account identifiers are logged or saved.
sealed class RelayAccount {
    public class Account {
        public string type {get;set;}
        public string email {get;set;}
    }
    public class Window {
        public double usedPercent {get;set;}=double.NaN;
        public int windowDurationMins {get;set;}
        public long? resetsAt {get;set;}
        internal Quota.Slot Slot()=>new Quota.Slot{window_minutes=windowDurationMins,used_percent=usedPercent,resets_at=resetsAt};
    }
    public class Limits {
        public string limitId {get;set;}
        public string rateLimitReachedType {get;set;}
        public bool? spendControlReached {get;set;}
        public Window primary {get;set;}
        public Window secondary {get;set;}
    }
    public class Result {
        public string userId {get;set;}
        public Account account {get;set;}
        public bool? ordinaryUsageAllowed {get;set;}
        public Limits rateLimits {get;set;}
        public Dictionary<string,Limits> rateLimitsByLimitId {get;set;}
        public RelayModel.Entry[] data {get;set;}
        public string nextCursor {get;set;}
        public string model {get;set;}
        public string modelProvider {get;set;}
        public string reasoningEffort {get;set;}
        public string cwd {get;set;}
        public ThreadInfo thread {get;set;}
        public TurnInfo turn {get;set;}
    }
    public class ThreadInfo {
        public string id {get;set;}
        public bool? ephemeral {get;set;}
        public string model {get;set;}
        public string modelProvider {get;set;}
        public string reasoningEffort {get;set;}
    }
    public class TurnInfo {
        public string id {get;set;}
        public string status {get;set;}
    }
    readonly string user,email;
    internal readonly Quota quota;
    internal readonly DateTimeOffset? reset;
    RelayAccount(Result identity,Result usage){
        if(identity?.account?.type!="chatgpt")throw new IOException("未确认登录。");
        user=identity.userId;
        email=identity.account.email?.Trim();
        if(string.IsNullOrWhiteSpace(user) && string.IsNullOrWhiteSpace(email))throw new IOException("无法核实账号。");
        if(usage==null)return;
        var limits=usage.rateLimits;
        if(usage.rateLimitsByLimitId!=null && usage.rateLimitsByLimitId.TryGetValue("codex",out var codex))limits=codex;
        if(limits==null || (limits.limitId!=null && limits.limitId!="codex"))return;
        var slots=new[]{limits.primary,limits.secondary};
        bool blocked=usage.ordinaryUsageAllowed==false || limits.spendControlReached==true ||
            !string.IsNullOrEmpty(limits.rateLimitReachedType);
        reset=slots.Where(s=>s!=null && (blocked || s.usedPercent>=100))
            .Select(s=>s.Slot().Reset).Where(t=>t>DateTimeOffset.UtcNow).Min();
        if(blocked)return;
        quota=new Quota{stamp=DateTimeOffset.UtcNow,
            shortTerm=slots.FirstOrDefault(s=>s?.windowDurationMins==300)?.Slot(),
            week=slots.FirstOrDefault(s=>s?.windowDurationMins==10080)?.Slot()};
    }
    internal bool Different(RelayAccount other){
        if(other==null)return false;
        bool ids=!string.IsNullOrWhiteSpace(user) && !string.IsNullOrWhiteSpace(other.user);
        bool emails=!string.IsNullOrWhiteSpace(email) && !string.IsNullOrWhiteSpace(other.email);
        return (ids || emails) && (!ids || user!=other.user) &&
            (!emails || !string.Equals(email,other.email,StringComparison.OrdinalIgnoreCase));
    }
    internal bool Same(RelayAccount other)=>other!=null &&
        (string.IsNullOrWhiteSpace(user)?!string.IsNullOrWhiteSpace(email):user==other.user) &&
        (string.IsNullOrWhiteSpace(email) || string.Equals(email,other.email,StringComparison.OrdinalIgnoreCase));
    internal static Task<RelayAccount> Query(TextReader input,TextWriter output,bool usage,CancellationToken token)=>
        Query(new RelayChannel(input,output),usage,token);
    internal static async Task<RelayAccount> Query(RelayChannel rpc,bool usage,CancellationToken token){
        await rpc.Request("initialize",new{clientInfo=new{name="gptwheel",version="4.0"},
            capabilities=new{experimentalApi=true}},token).ConfigureAwait(false);
        rpc.Write(new{method="initialized"});
        var identity=await rpc.Request("account/read",new{refreshToken=false},token).ConfigureAwait(false);
        Result limits=null;
        if(usage && identity.account?.type=="chatgpt")
            limits=await rpc.Request("account/rateLimits/read",new{excludeResetCreditDetails=true},token).ConfigureAwait(false);
        return new RelayAccount(identity,limits);
    }
    internal static async Task<RelayAccount> Read(int profile,bool usage,CancellationToken token){
        token.ThrowIfCancellationRequested();
        using(var timeout=CancellationTokenSource.CreateLinkedTokenSource(token))
        using(var rpc=RelayChannel.Open(profile)){
            timeout.CancelAfter(9000);
            return await Query(rpc,usage,timeout.Token).ConfigureAwait(false);
        }
    }
}
