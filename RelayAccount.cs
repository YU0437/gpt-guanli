using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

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
    }
    public class Reply {
        public string id {get;set;}
        public Result result {get;set;}
        public object error {get;set;}
    }
    readonly string user,email;
    internal readonly Quota quota;
    RelayAccount(Result identity,Result usage){
        if(identity?.account?.type!="chatgpt")throw new IOException("未确认登录。");
        user=identity.userId;
        email=identity.account.email?.Trim();
        if(string.IsNullOrWhiteSpace(user) && string.IsNullOrWhiteSpace(email))throw new IOException("无法核实账号。");
        if(usage==null || usage.ordinaryUsageAllowed==false)return;
        var limits=usage.rateLimits;
        if(usage.rateLimitsByLimitId!=null && usage.rateLimitsByLimitId.TryGetValue("codex",out var codex))limits=codex;
        if(limits==null || (limits.limitId!=null && limits.limitId!="codex") ||
            limits.spendControlReached==true || !string.IsNullOrEmpty(limits.rateLimitReachedType))return;
        var slots=new[]{limits.primary,limits.secondary};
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
    internal static async Task<RelayAccount> Query(TextReader input,TextWriter output,bool usage,CancellationToken token){
        var json=new JavaScriptSerializer();
        async Task<Result> Request(int id,string method,object args){
            token.ThrowIfCancellationRequested();
            output.WriteLine(json.Serialize(new{id,method,@params=args}));
            while(true){
                var read=input.ReadLineAsync();
                var done=new TaskCompletionSource<bool>();
                using(token.Register(()=>done.TrySetResult(true))){
                    await Task.WhenAny(read,done.Task).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                }
                var line=await read.ConfigureAwait(false);
                if(line==null)throw new EndOfStreamException();
                var msg=json.Deserialize<Reply>(line);
                if(msg?.id!=id.ToString())continue;
                if(msg.error!=null || msg.result==null)throw new IOException("无法核实账号或额度。");
                return msg.result;
            }
        }
        await Request(1,"initialize",new{clientInfo=new{name="gptwheel",version="3.0"}}).ConfigureAwait(false);
        output.WriteLine(@"{""method"":""initialized""}");
        var identity=await Request(2,"account/read",new{refreshToken=false}).ConfigureAwait(false);
        Result limits=null;
        if(usage && identity.account?.type=="chatgpt")
            limits=await Request(3,"account/rateLimits/read",new{excludeResetCreditDetails=true}).ConfigureAwait(false);
        return new RelayAccount(identity,limits);
    }
    internal static async Task<RelayAccount> Read(int profile,bool usage,CancellationToken token){
        token.ThrowIfCancellationRequested();
        if(!Directory.Exists(Profiles.Homes[profile]) || profile==Profiles.LoginTarget)
            throw new IOException("账号不可用。");
        var info=Profiles.ServerInfo(profile,Profiles.FindCodex());
        using(var timeout=CancellationTokenSource.CreateLinkedTokenSource(token))
        using(var process=Process.Start(info)){
            try{
                timeout.CancelAfter(9000);
                process.ErrorDataReceived+=(s,e)=>{};
                process.BeginErrorReadLine();
                process.StandardInput.AutoFlush=true;
                return await Query(process.StandardOutput,process.StandardInput,usage,timeout.Token).ConfigureAwait(false);
            }finally{
                try{process.StandardInput.Close();}catch(IOException){}catch(InvalidOperationException){}
                if(!process.WaitForExit(1000) && !process.HasExited){
                    try{process.Kill();}catch(InvalidOperationException){}
                }
            }
        }
    }
}
