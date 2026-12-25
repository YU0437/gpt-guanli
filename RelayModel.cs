using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

// Source of truth is the context written by Codex for this exact turn.
// Do not take a model from chat text, a deep link or a profile preference.
sealed class RelayModel {
    internal sealed class Unavailable : IOException {
        internal Unavailable():base("接手账号不支持原模型或推理强度，未发送。"){}
    }
    internal readonly string id,effort,sandbox;
    internal string Display=>id+(effort==null?"":" · "+effort);
    RelayModel(string model,string level,string mode){
        id=model;effort=level;
        // A handoff never imports extra writable paths, credentials, network
        // exceptions or unrestricted access from the source.
        sandbox=mode=="workspace-write"?"workspace-write":"read-only";
    }
    internal static RelayModel Parse(string provider,string model,string effort,string sandbox){
        if(provider!="openai" || !Regex.IsMatch(model??"", @"\A[A-Za-z0-9][A-Za-z0-9._-]{0,119}\z") ||
            (effort!=null && !Regex.IsMatch(effort,@"\A[a-z][a-z0-9_-]{0,31}\z")))return null;
        return new RelayModel(model,effort,sandbox);
    }
    internal bool Matches(RelayModel other)=>other!=null && id==other.id && effort==other.effort;
    public sealed class Effort {
        public string reasoningEffort {get;set;}
    }
    public sealed class Entry {
        public string id {get;set;}
        public string model {get;set;}
        public bool hidden {get;set;}
        public Effort[] supportedReasoningEfforts {get;set;}
    }
    internal bool Supported(Entry e)=>e!=null && !e.hidden && (e.model??e.id)==id &&
        (effort==null || e.supportedReasoningEfforts?.Any(x=>x?.reasoningEffort==effort)==true);
    internal object ThreadOptions(string directory)=>new{
        cwd=directory,model=id,modelProvider="openai",allowProviderModelFallback=false,
        config=effort==null?null:new{model_reasoning_effort=effort},
        threadSource="user",ephemeral=false,sandbox,approvalPolicy="on-request"
    };
    internal object TurnOptions(string thread,string prompt)=>new{
        threadId=thread,model=id,effort,input=new[]{new{type="text",text=prompt}}
    };
    internal string Confirm(RelayAccount.Result result,string directory){
        var thread=result?.thread;
        var local=Relay.Local(result?.cwd);
        if(!Guid.TryParseExact(thread?.id,"D",out _) || thread.ephemeral!=false || local==null ||
            !Relay.SameDirectory(local,directory) || result.modelProvider!="openai" || result.model!=id ||
            (effort!=null && result.reasoningEffort!=effort) ||
            (thread.model!=null && thread.model!=id) ||
            (thread.modelProvider!=null && thread.modelProvider!="openai") ||
            (effort!=null && thread.reasoningEffort!=null && thread.reasoningEffort!=effort))
            throw new IOException("接手会话的项目、模型或推理强度不一致。");
        return thread.id;
    }
}
