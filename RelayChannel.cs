using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

// One connection has one reader. After turn/start the owner keeps reading
// until the matching turn ends. Closing stdin on acknowledgement would abort it.
sealed class RelayChannel : IDisposable {
    public sealed class Message {
        public object id {get;set;}
        public string method {get;set;}
        public RelayAccount.Result result {get;set;}
        public object error {get;set;}
        public Dictionary<string,object> @params {get;set;}
    }
    readonly JavaScriptSerializer json=new JavaScriptSerializer{MaxJsonLength=16*1024*1024};
    readonly TextReader input;
    readonly TextWriter output;
    readonly Process server;
    readonly object gate=new object();
    readonly Queue<Message> early=new Queue<Message>();
    int nextId;
    internal RelayChannel(TextReader input,TextWriter output,Process server=null){
        this.input=input;this.output=output;this.server=server;
    }
    internal static RelayChannel Open(int i){
        if(!Directory.Exists(Profiles.Homes[i]) || i==Profiles.LoginTarget)throw new IOException("账号不可用。");
        var p=Process.Start(Profiles.ServerInfo(i,Profiles.FindCodex()));
        try{
            p.ErrorDataReceived+=(s,e)=>{};
            p.BeginErrorReadLine();
            // Framework's default StandardInput encoding can corrupt Chinese paths.
            var utf8=new StreamWriter(p.StandardInput.BaseStream,new UTF8Encoding(false)){AutoFlush=true};
            return new RelayChannel(p.StandardOutput,utf8,p);
        }catch{p.StandardInput.Close();p.Dispose();throw;}
    }
    internal void Write(object message){
        lock(gate)output.WriteLine(new JavaScriptSerializer().Serialize(message));
    }
    async Task<Message> Read(CancellationToken token){
        token.ThrowIfCancellationRequested();
        var read=input.ReadLineAsync();
        if(!read.IsCompleted && token.CanBeCanceled){
            var cancel=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using(token.Register(()=>cancel.TrySetResult(true))){
                await Task.WhenAny(read,cancel.Task).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
            }
        }
        var line=await read.ConfigureAwait(false);
        if(line==null)throw new EndOfStreamException();
        return json.Deserialize<Message>(line)??throw new IOException("无法核实服务响应。");
    }
    internal async Task<RelayAccount.Result> Request(string method,object args,CancellationToken token){
        token.ThrowIfCancellationRequested();
        int id=Interlocked.Increment(ref nextId);
        Write(new{id,method,@params=args});
        while(true){
            var msg=await Read(token).ConfigureAwait(false);
            if(msg.method!=null){
                if(msg.id!=null)Unsupported(msg);
                else if(msg.method=="turn/completed" || msg.method=="model/rerouted")early.Enqueue(msg);
                continue;
            }
            if(msg.id?.ToString()!=id.ToString())continue;
            if(msg.error!=null || msg.result==null)throw new IOException("客户端拒绝请求 "+method);
            return msg.result;
        }
    }
    internal Task<Message> Next()=>early.Count>0?Task.FromResult(early.Dequeue()):Read(CancellationToken.None);
    internal void Unsupported(Message msg)=>Write(new{id=msg.id,error=new{code=-32601,message="Unsupported request"}});
    internal void Interrupt(string threadId,string turnId)=>
        Write(new{method="turn/interrupt",id=Interlocked.Increment(ref nextId),@params=new{threadId,turnId}});
    internal async Task<bool> Supports(RelayModel model,CancellationToken token){
        string cursor=null;
        var seen=new HashSet<string>();
        do{
            var page=await Request("model/list",new{limit=100,includeHidden=false,modelProvider="openai",cursor},token).ConfigureAwait(false);
            if(page.data?.Any(model.Supported)==true)return true;
            cursor=page.nextCursor;
        }while(!string.IsNullOrEmpty(cursor) && seen.Add(cursor));
        return false;
    }
    internal async Task<string> Prepare(RelayModel model,string dir,CancellationToken token){
        if(model==null || !await Supports(model,token).ConfigureAwait(false))throw new RelayModel.Unavailable();
        var result=await Request("thread/start",model.ThreadOptions(dir),token).ConfigureAwait(false);
        return model.Confirm(result,dir);
    }
    internal async Task<string> Start(string thread,RelayModel model,string prompt,Action commit,CancellationToken token){
        token.ThrowIfCancellationRequested();
        // A transport failure after this point must never trigger a second send.
        commit();
        var result=await Request("turn/start",model.TurnOptions(thread,prompt),token).ConfigureAwait(false);
        if(!Guid.TryParseExact(result.turn?.id,"D",out _) || result.turn.status=="failed")
            throw new IOException("接手轮次未确认。");
        return result.turn.id;
    }
    public void Dispose(){
        if(server==null)return;
        try{
            try{output.Close();}catch(IOException){}catch(InvalidOperationException){}
            if(!server.WaitForExit(2000) && !server.HasExited){
                try{server.Kill();}catch(InvalidOperationException){}
            }
        }finally{server.Dispose();}
    }
}
