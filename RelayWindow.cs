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
    readonly Button refresh,copy,edit;
    readonly Brush ink,muted,accent,warning;
    Relay.Draft draft;
    RelayFocus shortcut;
    int version;
    bool sending,closed,requested,bindingSource;
    string prepared;
    sealed class Choice {
        internal int index;
        internal List<Relay.Chat> items;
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
        targets=Enumerable.Range(0,Profiles.EnabledCount).Where(i=>i!=(source.SelectedItem as Choice)?.index && Relay.Left(data[i])>0)
            .OrderByDescending(i=>data[i].shortTerm?.Left!=null && data[i].week?.Left!=null)
            .ThenByDescending(i=>Relay.Left(data[i])).ThenByDescending(i=>data[i].shortTerm?.Left).ToArray();
        dial.RelayTargets(data,targets);
    }
    internal RelayWindow(int index,bool dark,bool sample=false,RelayFocus initial=null){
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
        preview.TextChanged+=(s,e)=>{prepared=null;requested=false;Controls();};

        edit.Click+=(s,e)=>TogglePreview();
        copy.Click+=(s,e)=>Transfer(true);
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
        ready=!sending && draft!=null && !string.IsNullOrWhiteSpace(TextValue) &&
            dial.active>=0 && (chats.SelectedItem as Relay.Chat)?.idle==true;
        copy.IsEnabled=ready;
        edit.IsEnabled=!sending && (draft!=null || editor.Visibility==Visibility.Visible);
        source.IsEnabled=chats.IsEnabled=refresh.IsEnabled=!sending;
        preview.IsReadOnly=sending || draft==null;
        dial.relayAction=sending?"准备中":requested?"已请求":ready?(shortcut!=null?"确认发送":"一键接力"):
            draft!=null && dial.active<0?"暂无额度":draft!=null && (chats.SelectedItem as Relay.Chat)?.idle==true?"内容为空":action;
        dial.InvalidateVisual();
    }
    static Choice ReadChoice(int i){
        var choice=new Choice{index=i};
        try{choice.items=Relay.Prioritize(RunningTasks.Chats(i));}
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
            var next=await Task.Run(()=>Relay.Preview(c));
            if(ticket!=version || closed)return;
            draft=next;SetText(draft.text);
            if(!c.idle){action=c.State;Info("请先停止原任务，再刷新。",true);}
            else toast.Visibility=Visibility.Collapsed;
        }catch(Exception e){if(ticket==version){action="无法预览";Info(e.Message,true);}}
        finally{if(ticket==version)Controls();}
    }
    async void Transfer(bool clipboard){
        if(!ready || !(chats.SelectedItem is Relay.Chat c))return;
        int dest=dial.active;
        sending=true;Controls();Info("正在核对会话、目录和接手额度…");
        try{
            string text="# 任务接力\n原项目  "+c.dir+"\n原会话状态  "+c.State+"\n\n"+TextValue;
            var focus=clipboard?null:shortcut;
            var snapshot=draft;
            void Validate(){
                if(focus!=null && !focus.StillCurrent(c))throw new IOException("原会话已切换，请重新按 F3 + F4。");
                Relay.Validate(c,snapshot,dest);
            }
            await Task.Run(Validate);
            if(prepared==null || !File.Exists(prepared))prepared=Relay.Save(text);
            string prompt=Relay.Prompt(prepared,c.dir);
            if(clipboard){
                Clipboard.SetText(prompt);
                Info("已复制，在"+Profiles.Names[dest]+" 的原项目粘贴发送。");
            }else{
                Info("正在打开 "+Profiles.Names[dest]+"…");
                Action confirm=focus==null?null:(Action)Validate;
                bool invoked=await Task.Run(()=>Relay.Open(dest,c.dir,prompt,confirm));
                requested=true;
                if(invoked){sending=false;Close();return;}
                Info("请在"+Profiles.Names[dest]+" 核对后发送。未预填可点复制。");
            }
        }catch(Exception e){Info(e.Message,true);}
        finally{sending=false;Controls();}
    }
}

sealed class RelayMonitor {
    readonly DispatcherTimer timer=new DispatcherTimer(DispatcherPriority.Background){Interval=TimeSpan.FromMinutes(1)};
    readonly int[] previous=Enumerable.Repeat(-1,Profiles.Count).ToArray();
    readonly Action<string> notice;
    bool busy;
    internal RelayMonitor(Action<string> notify){
        notice=notify;
        timer.Tick+=(s,e)=>Update();
        timer.Start();
        Update();
    }
    internal void Stop()=>timer.Stop();
    async void Update(){
        if(busy)return;
        busy=true;
        try{
            var alerts=await Task.Run(()=>{
                var names=new List<string>();
                try{Relay.Cleanup();}catch(IOException){}catch(UnauthorizedAccessException){}
                foreach(int i in Profiles.Processes().Values.Distinct()){
                    if(i>=Profiles.EnabledCount)continue;
                    try{
                        var left=Relay.Left(Quota.Read(Profiles.Homes[i]));
                        if(left==null)continue;
                        int level=left==0?0:left<=1?1:left<=5?5:left<=10?10:100;
                        if(level<=1 && previous[i]>level)names.Add(Profiles.Names[i]);
                        previous[i]=level;
                        Relay.Prepare(i,left);
                    }catch(Exception){/* One busy profile must not stop the other profiles. */}
                }
                return names;
            });
            if(timer.IsEnabled && alerts.Count>0)notice(string.Join("、",alerts)+" 额度不足，按 F3 + F4 接力。");
        }catch(Exception){/* Retry on the next tick. */}
        finally{busy=false;}
    }
}
