using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

// The official app-server owns the callback and credential storage. Never log
// RPC payloads, browser addresses or raw error details.
sealed class BrowserLogin : Window {
    readonly TextBlock status=new TextBlock{Text="正在准备网页登录…",FontSize=18,FontWeight=FontWeights.SemiBold};
    readonly Button check=new Button{Content="网页已完成，检查登录",IsEnabled=false,Padding=new Thickness(12,7,12,7)};
    readonly CancellationTokenSource stop=new CancellationTokenSource();
    bool confirmed,closed;
    internal BrowserLogin(int i){
        Title=Profiles.Names[i]+" · 网页登录";
        Width=452;
        SizeToContent=SizeToContent.Height;
        WindowStartupLocation=WindowStartupLocation.CenterScreen;
        ResizeMode=ResizeMode.CanMinimize;
        FontFamily=new FontFamily("Microsoft YaHei UI");
        Background=Brushes.White;
        var body=new StackPanel{Margin=new Thickness(24)};
        Content=body;
        body.Children.Add(status);
        body.Children.Add(new ProgressBar{Height=4,IsIndeterminate=true,Margin=new Thickness(0,14,0,0)});
        body.Children.Add(new TextBlock{Text="请在这台电脑的默认浏览器中核对账号并授权。完成后会自动打开"+Profiles.Names[i]+
            "。请保留此窗口，不要转发登录链接。",TextWrapping=TextWrapping.Wrap,FontSize=14,
            LineHeight=23,Foreground=Brushes.DarkSlateGray,Margin=new Thickness(0,14,0,20)});
        var buttons=new StackPanel{Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right};
        buttons.Children.Add(check);
        var cancel=new Button{Content="取消登录",Padding=new Thickness(12,7,12,7),Margin=new Thickness(10,0,0,0)};
        cancel.Click+=(s,e)=>Close();
        buttons.Children.Add(cancel);
        body.Children.Add(buttons);
        Closed+=(s,e)=>{closed=true;Cancel();};
    }
    internal void Cancel(){if(!stop.IsCancellationRequested)stop.Cancel();}
    internal async Task<bool> Run(int i,string desktop,bool replacing){
        // A previous login cannot confirm a new authorization.
        if(replacing)check.Visibility=Visibility.Collapsed;
        check.Click+=async(s,e)=>{
            check.IsEnabled=false;
            bool ok=false;
            try{ok=await Task.Run(()=>Profiles.HasLogin(i,desktop));}catch(Exception){}
            if(closed || stop.IsCancellationRequested)return;
            if(ok){confirmed=true;Cancel();return;}
            status.Text="暂未确认登录，请检查浏览器中的授权";
            check.IsEnabled=true;
        };
        Show();
        try{
            var token=stop.Token;
            await Task.Run(()=>Authenticate(i,desktop,url=>{
                using(var browser=Process.Start(new ProcessStartInfo(url){UseShellExecute=true})){}
                Dispatcher.BeginInvoke(new Action(()=>{
                    if(closed)return;
                    status.Text="等待浏览器授权 · "+Profiles.Names[i];
                    check.IsEnabled=!replacing;
                }));
            },token));
            if(closed)return false;
            status.Text="正在确认本机登录状态…";
            check.IsEnabled=false;
            if(!await Task.Run(()=>Profiles.HasLogin(i,desktop)))
                throw new LoginError("网页授权已完成，但此编号未保存登录状态。请检查 Codex 的凭据存储设置。");
            return !closed;
        }catch(OperationCanceledException){return confirmed && !closed;}
        catch(LoginError ex){if(!closed)MessageBox.Show(ex.Message,Title);}
        catch(Exception){if(!closed)MessageBox.Show("未完成网页登录。请检查 Codex 版本和网络，再试一次。",Title);}
        finally{if(!closed)Close();stop.Dispose();}
        return false;
    }

    sealed class LoginError : Exception {internal LoginError(string message):base(message){}}
    public sealed class Result {
        public string type {get;set;}
        public string loginId {get;set;}
        public string authUrl {get;set;}
        public bool success {get;set;}
    }
    public sealed class Reply {
        public string id {get;set;}
        public string method {get;set;}
        public Result result {get;set;}
        public Result @params {get;set;}
        public object error {get;set;}
    }
    static bool Allowed(string url){
        return Uri.TryCreate(url,UriKind.Absolute,out var uri) && uri.Scheme=="https" && uri.IsDefaultPort &&
            uri.UserInfo.Length==0 && (uri.Host=="auth.openai.com" || uri.Host=="chatgpt.com");
    }
    static bool Matches(Reply msg,string id)=>!string.IsNullOrEmpty(id) && msg.method=="account/login/completed" &&
        msg.@params!=null && msg.@params.loginId==id;
    static bool Busy(IPEndPoint[] ports,int port)=>ports.Any(p=>p.Port==port &&
        (p.Address.Equals(IPAddress.Any) || p.Address.Equals(IPAddress.Loopback)));
    static void CheckPorts(){
        try{
            var ports=IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners();
            if(Busy(ports,1455) && Busy(ports,1457))
                throw new LoginError("本机 1455 和 1457 都在使用中。请先完成或取消其他 Codex 登录，再重新点击编号。");
        }catch(NetworkInformationException){} // Codex still checks when binding.
    }
    const string PortHelp="无法启动网页登录。请检查 1455、1457 是否已被占用或被 Windows 保留，确认商店版 Codex 已更新。";
    const string NetworkHelp="网页登录未完成。请关闭旧授权页，确认代理允许本机 127.0.0.1 和 localhost 直连，且 Codex 可访问 OpenAI 登录服务，再点击编号重试。";
    internal static async Task Authenticate(int i,string desktop,Action<string> open,CancellationToken cancel){
        cancel.ThrowIfCancellationRequested();
        var info=Profiles.LoginInfo(i,desktop,false);
        Directory.CreateDirectory(info.WorkingDirectory);
        CheckPorts();
        using(var p=Process.Start(info)){
            try{
                p.ErrorDataReceived+=(s,e)=>{};
                p.BeginErrorReadLine();
                p.StandardInput.AutoFlush=true;
                await BrowserFlow(p.StandardOutput,p.StandardInput,open,cancel).ConfigureAwait(false);
            }finally{
                try{p.StandardInput.Close();}catch(IOException){}catch(InvalidOperationException){}
                if(!p.WaitForExit(2000) && !p.HasExited){
                    try{p.Kill();}catch(InvalidOperationException){}
                }
            }
        }
    }
    static async Task BrowserFlow(TextReader output,TextWriter input,Action<string> open,CancellationToken cancel){
        var json=new JavaScriptSerializer();
        using(var timeout=CancellationTokenSource.CreateLinkedTokenSource(cancel)){
            var deadline=Task.Delay(Timeout.Infinite,timeout.Token);
            timeout.CancelAfter(20000);
            string loginId=null;
            bool initialized=false,complete=false;
            try{
                input.WriteLine(@"{""id"":1,""method"":""initialize"",""params"":{""clientInfo"":{""name"":""gptwheel"",""version"":""3.0""}}}");
                while(true){
                    var read=output.ReadLineAsync();
                    await Task.WhenAny(read,deadline).ConfigureAwait(false);
                    cancel.ThrowIfCancellationRequested();
                    if(timeout.IsCancellationRequested)throw new LoginError(loginId==null?PortHelp:"等待授权超过 5 分钟。"+NetworkHelp);
                    string line=await read.ConfigureAwait(false);
                    if(line==null)throw new LoginError(loginId==null?PortHelp:NetworkHelp);
                    var msg=json.Deserialize<Reply>(line);
                    if(msg==null)continue;
                    if(!initialized && msg.id=="1"){
                        if(msg.error!=null)throw new LoginError("无法初始化 Codex 登录服务，请更新商店版 Codex。");
                        initialized=true;
                        input.WriteLine(@"{""method"":""initialized""}");
                        input.WriteLine(@"{""id"":2,""method"":""account/login/start"",""params"":{""type"":""chatgpt"",""useHostedLoginSuccessPage"":true,""appBrand"":""codex""}}");
                    }else if(initialized && loginId==null && msg.id=="2"){
                        if(msg.error!=null || msg.result?.type!="chatgpt" || string.IsNullOrEmpty(msg.result.loginId))
                            throw new LoginError(PortHelp);
                        loginId=msg.result.loginId;
                        if(!Allowed(msg.result.authUrl))throw new LoginError("未识别官方登录地址，已停止打开网页。");
                        timeout.CancelAfter(TimeSpan.FromMinutes(5));
                        cancel.ThrowIfCancellationRequested();
                        try{open(msg.result.authUrl);}
                        catch(Exception){throw new LoginError("无法打开登录页，请检查 Windows 默认浏览器设置。");}
                    }else if(Matches(msg,loginId)){
                        complete=true;
                        if(!msg.@params.success)throw new LoginError(NetworkHelp);
                        return;
                    }
                }
            }finally{
                timeout.Cancel();
                try{
                    if(!complete && loginId!=null)
                        input.WriteLine(json.Serialize(new{id=3,method="account/login/cancel",@params=new{loginId}}));
                }catch(IOException){}catch(InvalidOperationException){}
            }
        }
    }
    internal static void Check(){
        if(!Allowed("https://auth.openai.com/oauth/authorize") || !Allowed("https://chatgpt.com/") ||
            Allowed("http://auth.openai.com/") || Allowed("https://auth.openai.com.example.org/") ||
            Allowed("https://test@chatgpt.com/") || Allowed("file:///ignored"))throw new Exception("Login origin");
        var msg=new Reply{method="account/login/completed",@params=new Result{loginId="one",success=true}};
        if(!Matches(msg,"one") || Matches(msg,"two") || Matches(msg,null))throw new Exception("Login routing");
        var sample=new[]{new IPEndPoint(IPAddress.Loopback,1455)};
        if(!Busy(sample,1455) || Busy(sample,1457))throw new Exception("Login ports");
        foreach(var mode in new[]{"success","failure","untrusted","cancel"}){
            var json=new JavaScriptSerializer();
            var transcript=string.Join("\n",new[]{
                json.Serialize(new{id=1,result=new{}}),
                json.Serialize(new{id=2,result=new{type="chatgpt",loginId="test",
                    authUrl=mode=="untrusted"?"https://example.org/":"https://auth.openai.com/"}}),
                json.Serialize(new{method="account/login/completed",@params=new{loginId="other",success=true}}),
                json.Serialize(new{method="account/login/completed",@params=new{loginId="test",success=mode=="success"}})
            });
            var input=new StringWriter();
            int opens=0;
            using(var stop=new CancellationTokenSource()){
                try{
                    BrowserFlow(new StringReader(transcript),input,url=>{
                        opens++;
                        if(mode=="cancel")stop.Cancel();
                    },stop.Token).GetAwaiter().GetResult();
                    if(mode!="success")throw new Exception("Unexpected login success");
                }catch(LoginError) when(mode=="untrusted" || mode=="failure"){}
                catch(OperationCanceledException) when(mode=="cancel"){}
            }
            if(opens!=(mode=="untrusted"?0:1) || !input.ToString().Contains("account/login/start") ||
                input.ToString().Contains("account/login/cancel")!=(mode=="cancel" || mode=="untrusted"))
                throw new Exception("Browser flow "+mode);
        }
        new BrowserLogin(1).Close();
        Console.WriteLine("Passed: browser login success, failure, cancellation, origin, login IDs, callback ports.");
    }
}
