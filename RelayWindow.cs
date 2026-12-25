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
            .OrderByDescending(i=>data[i].shortTerm?.Left!=null && data[i].week?.Left!=null)
            .ThenByDescending(i=>Relay.Left(data[i])).ThenByDescending(i=>data[i].shortTerm?.Left).ToArray();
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
            if(job!=null){monitor.Cancel(job);Reload(true);return;}
            if(monitor.Watching(chat)){monitor.Skip(chat);Reload(true);return;}
            if(monitor.Arm(chat))Close();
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
        automatic.Content=armed || watching?"取消本轮接力":"自动接力 · "+AutoRelay.Threshold+"%";
        automatic.ToolTip=armed?job.status:watching?"正在后台监测。只取消这一轮，后续新任务仍会自动检测。":edited?"请刷新后使用自动摘要，预览编辑仅用于手动接力":
            "保留原模型和推理强度。五小时剩余不超过 5% 时自动交给空闲账号，否则挂起。";
        automatic.IsEnabled=monitor!=null && !sending && (armed || watching || (chat!=null && job==null && !edited &&
            !requested && draft!=null && AutoRelay.CanArm(chat,dial.quotas[chat.profile])));
        ready=!sending && draft!=null && !string.IsNullOrWhiteSpace(TextValue) &&
            !armed && dial.active>=0 && monitor?.Reserved(dial.active)!=true && chat?.idle==true;
        copy.IsEnabled=ready;
        edit.IsEnabled=!sending && (draft!=null || editor.Visibility==Visibility.Visible);
        source.IsEnabled=chats.IsEnabled=refresh.IsEnabled=!sending;
        preview.IsReadOnly=sending || draft==null || armed;
        dial.relayAction=sending?"准备中":armed?job.Badge:
            requested?"已请求":ready?(shortcut!=null?"确认发送":"预填草稿"):
            draft!=null && (dial.active<0 || monitor?.Reserved(dial.active)==true)?"暂无空闲":draft!=null && chat?.idle==true?"内容为空":action;
        dial.relayHint=draft==null?null:armed?(job.Suspended?"有可用账号后自动继续":job.status):
            watching?"自动监测中 · 保留原模型":automatic.IsEnabled?"开启自动接力后，有空闲账号时会继续":"可稍后刷新账号状态和额度";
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
            var next=await Task.Run(()=>job?.Id==c.id && c.idle?Relay.Extract(c,true):Relay.Preview(c));
            if(ticket!=version || closed)return;
            draft=next;SetText(draft.text);edited=false;
            if(draft.model!=null)folder.ToolTip=c.dir+"\n"+draft.model.Display;
            if(job?.Id==c.id)Info(job.status);
            else if(!c.idle){action=c.State;Info(AutoRelay.Running(c)?
                monitor?.Enabled==true && monitor.Allowed(c)?"后台自动监测中 · "+(draft.model?.Display??"等待原模型记录"):
                "可单独开启本轮自动接力。":"请等待排队完成或刷新状态。");}
            else toast.Visibility=Visibility.Collapsed;
        }catch(Exception e){if(ticket==version){action="无法预览";Info(e.Message,true);}}
        finally{if(ticket==version)Controls();}
    }
    async void Transfer(bool clipboard){
        if(!ready || !(chats.SelectedItem is Relay.Chat c))return;
        if(!Relay.Sending.Wait(0)){Info("其他接力正在进行，请稍后再试。",true);return;}
        int dest=dial.active;
        bool committed=false;
        sending=true;Controls();Info("正在核对会话、目录和接手额度…");
        try{
            string text="# 任务接力\n原项目  "+c.dir+"\n原会话状态  "+c.State+"\n\n"+TextValue;
            var focus=clipboard?null:shortcut;
            var snapshot=draft;
            void Validate(){
                if(monitor?.Reserved(dest)==true || monitor?.For(c.profile,c.id)!=null)
                    throw new IOException("账号正在自动接力，请先核对。");
                if(focus!=null && !focus.StillCurrent(c))throw new IOException("原会话已切换，请重新按 F3 + F4。");
                Relay.Validate(c,snapshot,dest);
            }
            await Task.Run(Validate);
            if(prepared==null || !File.Exists(prepared))prepared=Relay.Save(text);
            string prompt=Relay.Prompt(prepared,c.dir);
            if(clipboard){
                Clipboard.SetText(prompt);
                Info("已复制。手动发送前请核对 "+(snapshot.model?.Display??"原对话模型")+"。");
            }else if(focus==null){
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
    readonly DispatcherTimer timer=new DispatcherTimer(DispatcherPriority.Background){Interval=TimeSpan.FromMinutes(1)};
    readonly DispatcherTimer auto=new DispatcherTimer(DispatcherPriority.Background){Interval=TimeSpan.FromSeconds(5)};
    readonly int[] previous=Enumerable.Repeat(-1,Profiles.Count).ToArray();
    readonly bool[] warned=new bool[Profiles.Count];
    readonly Action<string> notice;
    volatile AutoRelay[] jobs=new AutoRelay[0];
    readonly HashSet<AutoRelay> active=new HashSet<AutoRelay>();
    readonly RelayDiscovery discovery=new RelayDiscovery();
    readonly Dispatcher ui=Dispatcher.CurrentDispatcher;
    readonly RelayDesktop desktop;
    internal event Action Changed;
    internal AutoRelay[] Jobs=>jobs;
    internal AutoRelay For(int profile,string id=null)=>jobs.FirstOrDefault(j=>j.Profile==profile && (id==null || j.Id==id));
    internal bool Reserved(int i)=>For(i)!=null || jobs.Any(j=>j.destination==i) || RelayWorker.Busy(i);
    internal bool Allowed(Relay.Chat c)=>discovery.Allowed(c);
    internal bool Watching(Relay.Chat c)=>Enabled && AutoRelay.Running(c) && Allowed(c);
    internal void Skip(Relay.Chat c){
        discovery.Dismiss(c);
        Changed?.Invoke();
        notice("已取消本轮自动接力。后续任务仍会自动检测。");
    }
    internal bool Enabled{get;private set;}
    bool busy,scanning,stopped,scanLogged;
    long since;
    int generation;
    internal RelayMonitor(Action<string> notify){
        notice=notify;
        // The automatic dispatcher already holds Relay.Sending. Exclude
        // other source jobs, but don't reject its own reserved destination.
        desktop=new RelayDesktop(Relay.Folder,i=>For(i)!=null || RelayWorker.Busy(i));
        RelayWorker.Notify=text=>ui.BeginInvoke(new Action(()=>{if(!stopped)notice(text);}));
        Enabled=!File.Exists(RelayDiscovery.OffFile);
        WindowHealth.Record(-1,"relay monitor="+(Enabled?"on":"off")+" threshold=5% preserve-model",0);
        since=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        Restore();
        auto.Tick+=(s,e)=>Poll();
        auto.Start();
        Poll();
        timer.Tick+=(s,e)=>Update();
        timer.Start();
        Update();
    }
    void Restore(){
        for(int i=0;i<Profiles.Count;i++){
            try{
                foreach(var job in AutoRelay.RestoreAll(i,desktop)){
                    if((!job.Discovered || Enabled) && For(i,job.Id)==null)jobs=jobs.Concat(new[]{job}).ToArray();
                }
            }catch(Exception){notice(Profiles.Names[i]+" 的挂起记录不可用，未自动接力。");}
        }
    }
    internal void SetEnabled(bool value){
        if(value==Enabled)return;
        try{
            if(value)File.Delete(RelayDiscovery.OffFile);
            else File.WriteAllText(RelayDiscovery.OffFile,"1");
        }catch(Exception){notice("无法保存自动监测设置，请检查程序目录权限。");return;}
        generation++;
        Enabled=value;
        scanLogged=false;
        WindowHealth.Record(-1,"relay monitor="+(Enabled?"on":"off"),0);
        if(value){
            since=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            Restore();Poll();
        }else{
            foreach(var job in jobs.Where(j=>j.Discovered))job.Cancel(true);
            jobs=jobs.Where(j=>!j.Discovered).ToArray();
        }
        notice(value?"已开启后台自动接力，保留原模型。":"已暂停后台自动接力，保留挂起记录。");
        Changed?.Invoke();
    }
    async void Poll(){
        if(stopped)return;
        foreach(var job in jobs)if(!active.Contains(job))Run(job);
        if(scanning || !Enabled)return;
        int pass=generation;
        long from=since;
        scanning=true;
        try{
            var candidates=await Task.Run(()=>RelayDiscovery.Scan(from));
            if(stopped || !Enabled || generation!=pass)return;
            if(!scanLogged){
                WindowHealth.Record(-1,"relay scan ready candidates="+candidates.Count,0);
                scanLogged=true;
            }
            foreach(var chat in candidates)
                if(Allowed(chat) && For(chat.profile,chat.id)==null)Arm(chat,true);
        }catch(Exception){/* Skip a failed process snapshot, retry next tick. */}
        finally{scanning=false;}
    }
    internal bool Arm(Relay.Chat c,bool automatic=false){
        if(For(c.profile,c.id)!=null || jobs.Any(j=>j.destination==c.profile) ||
            c.profile>=Profiles.EnabledCount || c.profile==Profiles.LoginTarget){
            if(!automatic)notice("该会话已有接力或正在登录，请先查看托盘。");
            return false;
        }
        var job=new AutoRelay(c,desktop,automatic);
        jobs=jobs.Concat(new[]{job}).ToArray();
        notice(Profiles.Names[c.profile]+" "+(automatic?"五小时额度不足，正在核对原任务和模型":job.status)+"。可在托盘取消。");
        Changed?.Invoke();
        Run(job);
        return true;
    }
    void Remove(AutoRelay job){
        discovery.Dismiss(job);
        jobs=jobs.Where(j=>j!=job).ToArray();
    }
    internal void Cancel(AutoRelay job){
        if(!jobs.Contains(job))return;
        try{job.Cancel();}
        catch(Exception){notice("无法移除挂起记录，请检查文件权限。");return;}
        Remove(job);
        Changed?.Invoke();
        notice(Profiles.Names[job.Profile]+" 已取消自动接力。已停止的任务不会自动恢复。");
    }
    internal void Stop(){
        stopped=true;
        timer.Stop();auto.Stop();
        foreach(var job in jobs)job.Cancel(true);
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
        if(job.done || before!=job.status){
            notice(Profiles.Names[i]+" · "+job.status);
            WindowHealth.Record(i,"relay "+job.status,0);
            Changed?.Invoke();
        }
    }
    async void Update(){
        if(busy)return;
        busy=true;
        try{
            var alerts=await Task.Run(()=>{
                var names=new List<string>();
                var low=new List<string>();
                try{Relay.Cleanup();}catch(IOException){}catch(UnauthorizedAccessException){}
                foreach(int i in Profiles.Processes().Values.Distinct()){
                    if(i>=Profiles.EnabledCount)continue;
                    try{
                        var quota=Quota.Read(Profiles.Homes[i]);
                        var left=Relay.Left(quota);
                        if(left==null)continue;
                        int level=left==0?0:left<=1?1:left<=5?5:left<=10?10:100;
                        bool near=AutoRelay.Low(quota);
                        if(For(i)==null){
                            if(!Enabled && near && !warned[i] && RunningTasks.Chats(i).Any(AutoRelay.Running))low.Add(Profiles.Names[i]);
                            else if(!Enabled && level<=1 && previous[i]>level)names.Add(Profiles.Names[i]);
                        }
                        warned[i]=near;
                        previous[i]=level;
                        if(For(i)==null)Relay.Prepare(i,left);
                    }catch(Exception){/* One busy profile must not stop the other profiles. */}
                }
                return low.Count>0?string.Join("、",low)+" 五小时额度剩余不超过 5%，在任务窗口按 F3 + F4 可自动接力。":
                    names.Count>0?string.Join("、",names)+" 额度不足，按 F3 + F4 接力。":null;
            });
            if(timer.IsEnabled && alerts!=null)notice(alerts);
        }catch(Exception){/* Retry on the next tick. */}
        finally{busy=false;}
    }
}
