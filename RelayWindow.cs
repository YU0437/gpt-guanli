using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Input;
using System.Windows.Threading;
using System.Windows.Documents;
using System.Windows.Markup;

sealed class RelayWindow : Window {
    readonly ComboBox source,chats;
    readonly Face dial=new Face{relayAction="读取中"};
    readonly Border editor,toast;
    readonly TextBlock editLabel;
    readonly DispatcherTimer timeout=new DispatcherTimer{Interval=TimeSpan.FromSeconds(4)};
    int[] targets=new int[0];
    bool ready;
    string action="读取中";
    readonly RichTextBox preview;
    readonly TextBlock folder,status;
    readonly Button refresh,copy,edit,automatic;
    readonly RelayMonitor monitor;
    readonly Brush ink,muted,accent,warning;
    Relay.Draft draft;
    RelayFocus shortcut;
    int version;
    bool sending,closed,requested,bindingSource,edited;
    string prepared;
    sealed class Choice {
        internal int index;
        internal List<Relay.Chat> items;
        internal bool idle;
        internal string error;
        public bool NeedsRelay=>items?.FirstOrDefault()?.NeedsRelay==true;
        public string Name=>Profiles.Names[index];
        public ImageSource Portrait=>Face.Portrait(index);
        public override string ToString()=>Name;
    }
    string TextValue=>new TextRange(preview.Document.ContentStart,preview.Document.ContentEnd).Text.Trim();
    void SetText(string value){
        var doc=new FlowDocument{PagePadding=new Thickness(1),FontFamily=new FontFamily("Microsoft YaHei UI"),FontSize=14,Foreground=ink};
        foreach(string raw in value.Split('\n')){
            string line=raw.TrimEnd();
            if(line.Length==0 || line=="# 任务接力" || line.StartsWith("原项目  ") || line.StartsWith("原会话状态  "))continue;
            bool heading=line.StartsWith("## ");
            var p=new Paragraph(new Run(heading?line.Substring(3):line)){
                Margin=new Thickness(0,heading?9:0,0,heading?5:4),LineHeight=21,
                Foreground=heading?accent:ink,FontWeight=heading?FontWeights.SemiBold:FontWeights.Normal
            };
            doc.Blocks.Add(p);
        }
        preview.Document=doc;
        preview.ScrollToHome();
    }
    void TogglePreview(){
        bool show=editor.Visibility!=Visibility.Visible;
        editor.Visibility=show?Visibility.Visible:Visibility.Collapsed;
        dial.Visibility=show?Visibility.Collapsed:Visibility.Visible;
        editLabel.Text=show?"返回轮盘":"预览";
        toast.Visibility=Visibility.Collapsed;
    }
    void Pointer(Point pt){
        int hover=dial.Index(pt);
        bool center=Face.Center(pt);
        dial.Cursor=hover>=0 || (center && ready)?Cursors.Hand:Cursors.Arrow;
        if(hover==dial.hover && center==dial.centerHot)return;
        dial.hover=hover;dial.centerHot=center;dial.InvalidateVisual();
    }
    void Pick(int i){
        if(i<0 || sending || !targets.Contains(i))return;
        requested=false;dial.active=i;toast.Visibility=Visibility.Collapsed;Controls();
    }
    void SetTargets(Quota[] data){
        targets=source.Items.Cast<Choice>().Where(a=>a.idle).Select(a=>a.index)
            .Where(i=>i!=(source.SelectedItem as Choice)?.index && Relay.Left(data[i])>0 && monitor?.Reserved(i)!=true)
            .OrderByDescending(i=>data[i].shortTerm?.Left).ThenByDescending(i=>data[i].week?.Left).ThenBy(i=>i).ToArray();
        dial.RelayTargets(data,targets);
    }
    internal RelayWindow(int index,bool dark,bool sample=false,RelayFocus initial=null,RelayMonitor monitor=null){
        this.monitor=monitor;
        Title="任务接力 · GPT 轮盘";
        WindowStartupLocation=WindowStartupLocation.CenterScreen;
        WindowStyle=WindowStyle.None;AllowsTransparency=true;Background=Brushes.Transparent;
        ResizeMode=ResizeMode.NoResize;
        double scale=Math.Min(1,Math.Min((SystemParameters.WorkArea.Width-20)/416,(SystemParameters.WorkArea.Height-20)/518));
        Width=416*scale;Height=518*scale;
        Border root;
        using(var stream=typeof(RelayWindow).Assembly.GetManifestResourceStream("Relay.xaml"))
            root=(Border)XamlReader.Load(stream);
        Brush Theme(string key,string night,string day){
            var b=(Brush)new BrushConverter().ConvertFromString(dark?night:day);
            b.Freeze();root.Resources[key]=b;return b;
        }
        ink=Theme("Ink","#F0F4FA","#182639");
        muted=Theme("Muted","#A0AFC4","#5C6C82");
        accent=Theme("Accent","#67E4C3","#007C68");
        warning=Theme("Warn","#FFAB8B","#BB451E");
        Theme("Panel","#242832","#FFFFFF");
        Theme("Edge","#30394A","#D8E0EA");
        Theme("Hover","#283244","#E5EDF7");
        Theme("Selected","#193735","#D9F7F0");
        if(scale<1)root.LayoutTransform=new ScaleTransform(scale,scale);
        Content=root;
        T Get<T>(string name)=>(T)root.FindName(name);
        source=Get<ComboBox>("source");chats=Get<ComboBox>("chats");
        preview=Get<RichTextBox>("preview");status=Get<TextBlock>("status");folder=Get<TextBlock>("folder");
        editor=Get<Border>("editor");toast=Get<Border>("toast");editLabel=Get<TextBlock>("editLabel");
        refresh=Get<Button>("refresh");copy=Get<Button>("copy");edit=Get<Button>("edit");var cancel=Get<Button>("cancel");
        automatic=Get<Button>("automatic");
        dial.dark=dark;
        Get<Grid>("body").Children.Insert(0,dial);
        dial.MouseMove+=(s,e)=>Pointer(e.GetPosition(dial));
        dial.MouseLeave+=(s,e)=>Pointer(new Point(-1,-1));
        dial.MouseLeftButtonDown+=(s,e)=>{
            var pt=e.GetPosition(dial);
            if(Face.Center(pt)){if(ready && !requested)Transfer(false);return;}
            int i=dial.Index(pt);
            if(i>=0)Pick(i);else if(e.LeftButton==MouseButtonState.Pressed)DragMove();
        };
        dial.MouseWheel+=(s,e)=>{
            int n=targets.Length;
            if(n>0)Pick(targets[(Array.IndexOf(targets,dial.active)+(e.Delta<0?1:-1)+n)%n]);
        };
        Get<Border>("header").MouseLeftButtonDown+=(s,e)=>{if(e.LeftButton==MouseButtonState.Pressed)DragMove();};
        timeout.Tick+=(s,e)=>{timeout.Stop();toast.Visibility=Visibility.Collapsed;};
        Closed+=(s,e)=>timeout.Stop();
        DataObject.AddPastingHandler(preview,(s,e)=>{
            if(e.DataObject.GetDataPresent(DataFormats.UnicodeText))e.FormatToApply=DataFormats.UnicodeText;
            else e.CancelCommand();
        });
        source.ItemsSource=Enumerable.Range(0,Profiles.EnabledCount).Select(i=>new Choice{index=i}).ToArray();
        source.SelectedIndex=Math.Max(0,index);
        Controls();
        if(sample)return;
        void FirstLoad(object sender,RoutedEventArgs e){
            Loaded-=FirstLoad;
            Reload(false,index,initial);
        }
        Loaded+=FirstLoad;
        source.SelectionChanged+=(s,e)=>{if(!bindingSource && source.SelectedItem is Choice current)Reload(false,current.index);};
        refresh.Click+=(s,e)=>Reload(true);
        chats.SelectionChanged+=(s,e)=>SelectChat();
        preview.TextChanged+=(s,e)=>{edited=true;prepared=null;requested=false;Controls();};

        edit.Click+=(s,e)=>TogglePreview();
        copy.Click+=(s,e)=>Transfer(true);
        automatic.Click+=(s,e)=>{
            if(!(chats.SelectedItem is Relay.Chat chat) || monitor==null)return;
            var job=monitor.For(chat.profile,chat.id);
            if(job!=null){
                if(job.Confirm)monitor.Confirm(job);else monitor.Cancel(job);
                Reload(true);return;
            }
            if(monitor.Watching(chat)){monitor.Skip(chat);Reload(true);return;}
            if(monitor.Arm(chat,false))Close();
        };
        if(monitor!=null){
            monitor.Changed+=Controls;
            Closed+=(s,e)=>monitor.Changed-=Controls;
        }
        cancel.Click+=(s,e)=>Close();
        PreviewKeyDown+=(s,e)=>{if(e.Key==Key.Escape){if(editor.IsVisible)TogglePreview();else Close();}};
        Closing+=(s,e)=>{if(sending)e.Cancel=true;else closed=true;};
    }
    internal void CollapseRelay(){
        chats.IsDropDownOpen=source.IsDropDownOpen=false;
        timeout.Stop();toast.Visibility=Visibility.Collapsed;
        Hide();
    }
    internal void SelectSource(int index,RelayFocus current=null){
        bool sameChat=current?.id!=null && chats.SelectedItem is Relay.Chat chat &&
            chat.id==current.id && chat.profile==current.profile;
        if(IsLoaded && !sending && sameChat){
            shortcut=current;
            Controls();
        }else if(IsLoaded && !sending && current!=null){
            if(editor.Visibility==Visibility.Visible)TogglePreview();
            Reload(false,current.profile,current);
        }else if(!sending && index>=0 && (source.SelectedItem as Choice)?.index!=index)
            source.SelectedItem=source.Items.Cast<Choice>().First(c=>c.index==index);
        if(WindowState==WindowState.Minimized)WindowState=WindowState.Normal;
        Show();
        if(ShowActivated)Activate();
    }
    void Info(string message,bool warn=false){
        status.Text=message;status.Foreground=warn?warning:ink;
        toast.Visibility=Visibility.Visible;timeout.Stop();timeout.Start();
    }
    void Controls(){
        var chat=chats.SelectedItem as Relay.Chat;
        var job=chat==null?null:monitor?.For(chat.profile,chat.id);
        bool armed=job!=null && job.Id==chat.id;
        bool watching=monitor?.Watching(chat)==true;
        automatic.Content=job?.Confirm==true?"确认接力":armed || watching?"取消本轮接力":"择优接力";
        automatic.ToolTip=armed?job.status:watching?"额度耗尽时会提示。取消仅对本轮有效。":
            edited?"刷新后可按原始摘要择优接力":"保留原模型，查询空闲账号的实时额度并交给剩余最高者。";
        automatic.IsEnabled=monitor!=null && !sending && (armed || watching || (chat?.idle==true &&
            chat.NeedsRelay && !edited && !requested && draft?.model!=null));
        ready=!sending && draft!=null && !string.IsNullOrWhiteSpace(TextValue) &&
            !armed && dial.active>=0 && monitor?.Reserved(dial.active)!=true && chat?.idle==true;
        copy.IsEnabled=!sending && draft!=null && !string.IsNullOrWhiteSpace(TextValue);
        edit.IsEnabled=!sending && (draft!=null || editor.Visibility==Visibility.Visible);
        source.IsEnabled=chats.IsEnabled=refresh.IsEnabled=!sending;
        preview.IsReadOnly=sending || draft==null || armed;
        dial.relayAction=sending?"准备中":armed?job.Badge:
            requested?"已请求":ready?(shortcut!=null?"确认发送":"预填草稿"):
            draft!=null && (dial.active<0 || monitor?.Reserved(dial.active)==true)?"暂无空闲":draft!=null && chat?.idle==true?"内容为空":action;
        dial.relayHint=draft==null?null:armed?(job.Confirm?"请确认接力或复制 MD":job.Suspended?"账号空闲后自动继续":job.status):
            watching?(monitor.Enabled?"耗尽后自动接力 · 原模型":"耗尽时提醒 · 手动确认"):
            automatic.IsEnabled?"择优接力会自动选择空闲账号":"可刷新账号状态和额度";
        dial.InvalidateVisual();
    }
    static Choice ReadChoice(int i){
        var choice=new Choice{index=i};
        try{choice.items=Relay.Prioritize(RunningTasks.Chats(i));choice.idle=RunningTasks.CanReceive(i);}
        catch(Exception ex) when(ex is IOException || ex is UnauthorizedAccessException){
            choice.error=ex.Message;choice.items=new List<Relay.Chat>();
        }
        return choice;
    }
    async void Reload(bool keep=false,int index=-1,RelayFocus focus=null){
        if(keep && source.SelectedItem is Choice current)index=current.index;
        if(keep)focus=shortcut;
        shortcut=null;
        string selected=keep?(chats.SelectedItem as Relay.Chat)?.id:null;
        int chosen=keep?dial.active:-1;
        action="读取中";draft=null;prepared=null;requested=false;chats.ItemsSource=null;
        SetTargets(new Quota[Profiles.Count]);toast.Visibility=Visibility.Collapsed;
        SetText("");folder.Text="";Controls();
        int ticket=++version;
        try{
            var result=await Task.Run(()=> (accounts:Enumerable.Range(0,Profiles.EnabledCount).Select(ReadChoice)
                .OrderByDescending(a=>a.NeedsRelay).ThenByDescending(a=>a.NeedsRelay?a.items[0].updated:0).ToArray(),
                data:Profiles.ReadQuotas()));
            if(ticket!=version || closed)return;
            var account=result.accounts.FirstOrDefault(a=>a.index==index) ??
                result.accounts.FirstOrDefault(a=>a.NeedsRelay) ??
                result.accounts.FirstOrDefault(a=>a.items.Count>0 && Relay.Left(result.data[a.index])==0) ??
                result.accounts.FirstOrDefault(a=>a.items.Count>0) ?? result.accounts[0];
            bindingSource=true;
            try{source.ItemsSource=result.accounts;source.SelectedItem=account;}
            finally{bindingSource=false;}
            SetTargets(result.data);
            if(targets.Contains(chosen))dial.active=chosen;
            chats.ItemsSource=account.items;
            if(account.items.Count==0){
                action=account.error==null?"暂无会话":"读取失败";
                if(account.error!=null)Info(account.error,true);
                Controls();return;
            }
            if(focus!=null){
                int match=focus.Match(account.items);
                if(match<0){
                    action="请选择会话";Controls();
                    Info("未能确认当前会话，请从顶部选择。",true);
                    chats.IsDropDownOpen=true;
                    return;
                }
                shortcut=focus;
                chats.SelectedIndex=match;
            }else chats.SelectedIndex=Math.Max(0,account.items.FindIndex(t=>t.id==selected));
        }catch(Exception e){if(ticket==version){action="读取失败";Controls();Info(e.Message,true);}}
    }
    async void SelectChat(){
        int ticket=++version;
        action="读取中";draft=null;prepared=null;requested=false;SetText("");Controls();
        if(!(chats.SelectedItem is Relay.Chat c))return;
        if(shortcut!=null && (shortcut.profile!=c.profile || shortcut.id!=c.id))shortcut=null;
        folder.Text=c.dir;folder.ToolTip=c.dir;
        chats.ToolTip=c.Name+"\n"+c.dir;
        try{
            var job=monitor?.For(c.profile,c.id);
            var next=await Task.Run(()=>Relay.Extract(c,job?.Id==c.id && c.idle));
            if(ticket!=version || closed)return;
            draft=next;SetText(draft.text);edited=false;
            if(draft.model!=null)folder.ToolTip=c.dir+"\n"+draft.model.Display;
            if(job?.Id==c.id)Info(job.status);
            else if(!c.idle){action=c.State;Info(AutoRelay.Running(c)?
                monitor?.Watching(c)==true?"额度耗尽时会提示 · "+(draft.model?.Display??"等待原模型记录"):
                "本轮接力已取消。":"请等待排队完成或刷新状态。");}
            else toast.Visibility=Visibility.Collapsed;
        }catch(Exception e){if(ticket==version){action="无法预览";Info(e.Message,true);}}
        finally{if(ticket==version)Controls();}
    }
    async void Transfer(bool clipboard){
        if(!(chats.SelectedItem is Relay.Chat c) || draft==null || sending)return;
        if(clipboard){
            try{
                if(!draft.Matches(c))throw new IOException("会话有变化，请刷新后再复制。");
                var job=monitor?.For(c.profile,c.id);
                if(job?.Markdown!=null){monitor.Copy(job);return;}
                if(prepared==null || !File.Exists(prepared))
                    prepared=Relay.Save(edited?"# 任务接力\n原项目  "+c.dir+"\n原会话状态  "+c.State+"\n\n"+TextValue:draft.text);
                RelayMonitor.CopyFile(prepared);
                Info("已复制 MD 文件和正文。");
            }catch(Exception e){Info(e.Message,true);}
            return;
        }
        if(!ready)return;
        if(!Relay.Sending.Wait(0)){Info("其他接力正在进行，请稍后再试。",true);return;}
        int dest=dial.active;
        bool committed=false;
        sending=true;Controls();Info("正在核对会话、目录和接手额度…");
        try{
            string text="# 任务接力\n原项目  "+c.dir+"\n原会话状态  "+c.State+"\n\n"+TextValue;
            var focus=shortcut;
            var snapshot=draft;
            void Validate(){
                if(monitor?.Reserved(dest)==true || monitor?.For(c.profile,c.id)!=null)
                    throw new IOException("账号正在自动接力，请先核对。");
                if(focus!=null && !focus.StillCurrent(c))throw new IOException("原会话已切换，请重新按 F3 + F4。");
                Relay.Validate(c,snapshot,dest);
            }
            await Task.Run(Validate);
            if(prepared==null || !File.Exists(prepared) || File.ReadAllText(prepared)!=text)prepared=Relay.Save(text);
            string prompt=Relay.Prompt(prepared,c.dir);
            if(focus==null){
                await Task.Run(()=>Relay.OpenDraft(dest,c.dir,prompt,Validate));
                requested=true;
                Info("已请求预填。请先核对 "+(snapshot.model?.Display??"原对话模型")+" 再手动发送。");
            }else{
                if(snapshot.model==null)throw new IOException("无法核实原模型，未发送。");
                Info("正在核对 "+snapshot.model.Display+"…");
                bool received=await Task.Run(async()=>{
                    var token=System.Threading.CancellationToken.None;
                    var original=await RelayAccount.Read(c.profile,false,token);
                    var receiver=await RelayAccount.Read(dest,true,token);
                    if(!original.Different(receiver) || !AutoRelay.Available(receiver.quota))
                        throw new IOException("请选用其他已登录且有足够额度的空闲账号。");
                    var choice=new RelayDesktop.Choice{profile=dest,account=receiver,quota=receiver.quota};
                    return await RelayWorker.Start(choice,c,snapshot.model,prompt,Validate,()=>{
                        Validate();
                        if(File.ReadAllText(prepared)!=text)throw new IOException("交接内容有变化，未发送。");
                        committed=true;
                    },token);
                });
                requested=true;
                if(received){sending=false;Close();return;}
                Info("请核对接手会话，未确认接收，不会重发。",true);
            }
        }catch(Exception e){
            if(committed)requested=true;
            Info(committed?"请核对接手会话，不会重复发送。":e.Message,true);
        }
        finally{Relay.Sending.Release();sending=false;Controls();}
    }
}

sealed class RelayMonitor {
    readonly Action<string> notice;
    volatile AutoRelay[] jobs=new AutoRelay[0];
    readonly HashSet<AutoRelay> active=new HashSet<AutoRelay>(),again=new HashSet<AutoRelay>();
    readonly RelayDiscovery discovery=new RelayDiscovery();
    readonly Dispatcher ui=Dispatcher.CurrentDispatcher;
    readonly RelayDesktop desktop;
    readonly DispatcherTimer reset=new DispatcherTimer(DispatcherPriority.Background);
    readonly DispatcherTimer settle=new DispatcherTimer(DispatcherPriority.Background){Interval=TimeSpan.FromMilliseconds(450)};
    bool stopped;
    internal event Action Changed;
    internal event Action<int,string> Updated;
    internal AutoRelay[] Jobs=>jobs;
    internal AutoRelay For(int profile,string id=null)=>jobs.FirstOrDefault(j=>j.Profile==profile && (id==null || j.Id==id));
    internal bool Reserved(int i)=>For(i)!=null || jobs.Any(j=>j.destination==i) || RelayWorker.Busy(i);
    internal bool Watching(Relay.Chat c)=>AutoRelay.Running(c) && discovery.Allowed(c);
    internal void Skip(Relay.Chat c){
        discovery.Dismiss(c);Changed?.Invoke();
        notice("已取消本轮接力。后续任务仍会自动检测。");
    }
    internal bool Enabled{get;private set;}
    void Post(Action a){
        if(!ui.HasShutdownStarted)ui.BeginInvoke(new Action(()=>{if(!stopped)a();}));
    }
    internal RelayMonitor(Action<string> notify){
        notice=notify;
        desktop=new RelayDesktop(Relay.Folder,i=>For(i)!=null || RelayWorker.Busy(i));
        RelayWorker.Notify=text=>Post(()=>notice(text));
        RelayWorker.Released=()=>Post(Wake);
        Enabled=!File.Exists(RelayDiscovery.OffFile);
        // Both timers are one-shot. No wakeups without a signal or a known reset.
        settle.Tick+=(s,e)=>{settle.Stop();Retry();};
        reset.Tick+=(s,e)=>{reset.Stop();Retry();};
        try{Relay.Cleanup();}catch(IOException){}catch(UnauthorizedAccessException){}
        Bind();
        Restore();
    }
    internal void Bind(){
        discovery.Bind(c=>Post(()=>{
            var prior=For(c.profile,c.id);
            if(prior!=null && prior.Turn!=c.turn && prior.destination<0)Cancel(prior);
            if(discovery.Allowed(c) && For(c.profile,c.id)==null)Arm(c,true);
        }),(i,ended,path)=>Post(()=>{
            Updated?.Invoke(i,path);
            if(ended)Wake();
        }),i=>Post(()=>notice(Profiles.Names[i]+" 的接力事件未能核实，请按 F3 + F4 检查。")),i=>{
            // History WAL writes are frequent. Only a previously busy receiver
            // with a suspended job can cause a local idle check.
            if(jobs.Any(j=>j.WaitingFor(i)))Post(()=>CheckIdle(i));
        },(i,minutes)=>Post(()=>{
            if(For(i)==null)notice(Profiles.Names[i]+(minutes==300?" 五小时":" 本周")+"额度已耗尽。若当前任务因此中断，"+
                (Enabled?"将按原模型自动接力。":"将提示你确认接力。"));
        }));
        WindowHealth.Record(-1,"relay events="+(Enabled?"auto":"confirm")+" profiles="+Profiles.EnabledCount,0);
        Wake();
    }
    void Restore(){
        for(int i=0;i<Profiles.Count;i++){
            try{
                foreach(var job in AutoRelay.RestoreAll(i,desktop)){
                    if(For(i,job.Id)!=null)continue;
                    jobs=jobs.Concat(new[]{job}).ToArray();
                    if(job.Discovered && !Enabled && !job.Confirm && !job.Approved)job.RequireConfirmation();
                    Run(job);
                }
            }catch(Exception){notice(Profiles.Names[i]+" 的挂起记录不可用，未自动接力。");}
        }
    }
    internal void SetEnabled(bool value){
        if(value==Enabled)return;
        try{
            if(value)File.Delete(RelayDiscovery.OffFile);
            else File.WriteAllText(RelayDiscovery.OffFile,"1");
        }catch(Exception){notice("无法保存接力设置，请检查程序目录权限。");return;}
        Enabled=value;
        if(!value){
            foreach(var job in jobs.Where(j=>j.Discovered && !j.Confirm)){
                job.Cancel(true);
                jobs=jobs.Where(j=>j!=job).ToArray();
            }
            Restore();
        }
        notice(value?"后续额度耗尽时将自动接力，保留原模型。":"额度耗尽时将提示你，确认后才接力。");
        Changed?.Invoke();
    }
    internal bool Arm(Relay.Chat c,bool discovered){
        if(For(c.profile,c.id)!=null || c.profile>=Profiles.EnabledCount || c.profile==Profiles.LoginTarget)return false;
        var job=new AutoRelay(c,desktop,discovered,discovered && !Enabled);
        jobs=jobs.Concat(new[]{job}).ToArray();
        if(discovered && Enabled)notice(Profiles.Names[c.profile]+" 额度已耗尽，正在整理 MD 并选择空闲账号。");
        Changed?.Invoke();
        Run(job);
        return true;
    }
    internal void Confirm(AutoRelay job){
        if(!jobs.Contains(job) || active.Contains(job))return;
        try{job.Approve();Run(job);}
        catch(Exception){notice("无法保存确认状态，请检查挂起记录。");}
    }
    internal static void CopyFile(string path){
        var data=new DataObject();
        data.SetText(File.ReadAllText(path));
        data.SetFileDropList(new System.Collections.Specialized.StringCollection{path});
        Clipboard.SetDataObject(data,true);
    }
    internal void Copy(AutoRelay job){
        try{CopyFile(job.Markdown);notice("已复制 MD 文件和正文。");}
        catch(Exception){notice("复制失败，请核对交接文件或重试。");}
    }
    void Remove(AutoRelay job){
        discovery.Dismiss(job);
        jobs=jobs.Where(j=>j!=job).ToArray();
        again.Remove(job);
        ScheduleReset();
    }
    internal void Cancel(AutoRelay job){
        if(!jobs.Contains(job))return;
        try{job.Cancel();}
        catch(Exception){notice("无法移除挂起记录，请检查文件权限。");return;}
        Remove(job);
        Changed?.Invoke();
        notice(Profiles.Names[job.Profile]+" 已取消本轮接力。");
    }
    internal void Stop(){
        stopped=true;
        discovery.Dispose();
        settle.Stop();reset.Stop();
        RelayWorker.Released=null;
        foreach(var job in jobs)job.Cancel(true);
    }
    readonly HashSet<int> checking=new HashSet<int>();
    async void CheckIdle(int i){
        if(!checking.Add(i))return;
        try{
            await Task.Delay(320);
            if(!stopped && jobs.Any(j=>j.WaitingFor(i)) && await Task.Run(()=>RunningTasks.CanReceive(i)) && !stopped)Wake();
        }finally{checking.Remove(i);}
    }
    internal void Wake(){
        if(jobs.Any(j=>!j.Confirm)){settle.Stop();settle.Start();}
    }
    void ScheduleReset(){
        reset.Stop();
        var next=jobs.Where(j=>!j.Confirm && !active.Contains(j)).Select(j=>j.WakeAt).Min();
        if(!next.HasValue)return;
        reset.Interval=TimeSpan.FromSeconds(Math.Min(604801,Math.Max(1,(next.Value-DateTimeOffset.UtcNow).TotalSeconds+1)));
        reset.Start();
    }
    void Retry(){
        foreach(var job in jobs.Where(j=>!j.Confirm)){
            if(active.Contains(job))again.Add(job);
            else Run(job);
        }
    }
    async void Run(AutoRelay job){
        int i=job.Profile;
        if(!active.Add(job))return;
        string before=job.status;
        try{await Task.Run(job.Step);}
        catch(Exception){/* Keep the pending ticket on transient failures. */}
        finally{active.Remove(job);}
        if(stopped || !jobs.Contains(job))return;
        if(job.done)Remove(job);
        else ScheduleReset();
        if(job.done || before!=job.status){
            notice(Profiles.Names[i]+" · "+job.status);
            WindowHealth.Record(i,"relay "+job.status,0);
        }
        Changed?.Invoke();
        if(again.Remove(job) && !job.done && !job.Confirm)Run(job);
    }
}
