using System;
using System.Threading;
using System.Threading.Tasks;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Interop;
using System.Windows.Input;
using System.Windows.Threading;
using Forms=System.Windows.Forms;
using System.Linq;
using System.Collections.Generic;

class Wheel : Window {
    Face face=new Face();
    static readonly string FilterFile=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"hide-empty.mode");
    Forms.NotifyIcon tray;
    DispatcherTimer release=new DispatcherTimer(DispatcherPriority.Input){Interval=TimeSpan.FromMilliseconds(16)};
    IntPtr handle,foregroundBeforeOpen;
    readonly WheelKeys keys;
    readonly WindowFocus focus;
    readonly RelayMonitor monitor;
    RelayWindow relay;
    readonly MemoryCare memory;
    bool held,stayOpen,refreshing,opening,counting,refreshAgain,discovering;
    IntPtr repaired;
    bool warmed;
    long nextQuotaUpdate=long.MaxValue;
    int selection;
    readonly HashSet<int> waking=new HashSet<int>();
    readonly HashSet<int> closing=new HashSet<int>();
    readonly DispatcherTimer badgeTimer=new DispatcherTimer(DispatcherPriority.Background){Interval=TimeSpan.FromMilliseconds(500)};
    ProfileMap map=new ProfileMap();
    RunningTasks.Status lastStatus;
    readonly long[] goodUntil=new long[Profiles.Count];
    readonly System.Diagnostics.Stopwatch uptime=System.Diagnostics.Stopwatch.StartNew();
    int view;
    string Combo=>keys.Caption;
    static void AddProfileMenus(Forms.ContextMenuStrip menu,Func<int,bool> change,Action<int> signIn){
        var counts=new Forms.ToolStripMenuItem();
        var logins=new Forms.ToolStripMenuItem("重新网页登录");
        void Sync(){
            int n=Profiles.EnabledCount-1;
            counts.Text=$"多开数量   {n} 个";
            for(int i=0;i<counts.DropDownItems.Count;i++){
                ((Forms.ToolStripMenuItem)counts.DropDownItems[i]).Checked=i+1==n;
                logins.DropDownItems[i].Available=i<n;
            }
        }
        foreach(int i in Enumerable.Range(1,Profiles.Count-1)){
            var item=new Forms.ToolStripMenuItem(i+" 个"+(i==Profiles.DefaultNumbered?"（默认）":""));
            item.Click+=(s,e)=>{if(i+1!=Profiles.EnabledCount && change(i))Sync();};
            counts.DropDownItems.Add(item);
            logins.DropDownItems.Add(Profiles.Names[i],null,(s,e)=>signIn(i));
        }
        Sync();
        menu.Items.Add(counts);
        menu.Items.Add(logins);
    }
    bool ChangeNumbered(int n){
        if(RelayWorker.ProfilesInUse().Any(i=>i>n)){
            Notice("请等接手任务结束后再隐藏该编号。");
            return false;
        }
        if(Profiles.LoginTarget>n){
            Notice("请先完成或取消"+Profiles.Names[Profiles.LoginTarget]+" 的网页登录。");
            return false;
        }
        if(relay!=null){
            relay.SelectSource(-1);
            Notice("请先保存需要的接力内容并关闭任务接力窗口，再修改多开数量。");
            return false;
        }
        try{Profiles.SaveNumbered(Profiles.CountFile,n);}
        catch(Exception ex){Notice("多开数量未更改，无法保存设置 • "+ex.Message);return false;}
        Profiles.EnabledCount=n+1;
        monitor.Bind();
        face.SetCount(Profiles.EnabledCount);
        view++;
        RefreshQuotas();
        RefreshCounts(true);
        if(IsVisible)HoverAt(Mouse.GetPosition(face));
        return true;
    }
    public Wheel(){
        Title="GPT 轮盘";
        Width=Height=Face.Size;WindowStyle=WindowStyle.None;
        Background=Brushes.Transparent;AllowsTransparency=true;Topmost=true;
        ShowInTaskbar=false;ResizeMode=ResizeMode.NoResize;
        Content=face;
        handle=new WindowInteropHelper(this).EnsureHandle();
        HwndSource.FromHwnd(handle).AddHook(Message);
        keys=new WheelKeys(handle);
        var preferred=WheelKeys.Preferred();
        if(!keys.Bind(preferred))keys.Bind(WheelKeys.Options.Last());
        string theme=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"dark.mode");
        face.dark=File.Exists(theme);
        face.Filter(File.Exists(FilterFile));
        var menu=new Forms.ContextMenuStrip();
        var bindings=new Forms.ToolStripMenuItem("快捷键   "+Combo);
        foreach(var candidate in WheelKeys.Options) {
            var item=new Forms.ToolStripMenuItem(candidate.label){Tag=candidate,Checked=keys.Selected==candidate};
            item.Click+=(s,e)=>{
                if(!keys.Bind(candidate)){
                    Notice("暂时无法使用 "+candidate.label+"，已保留 "+Combo);
                    return;
                }
                foreach(Forms.ToolStripMenuItem other in bindings.DropDownItems)other.Checked=other.Tag==keys.Selected;
                bindings.Text="快捷键   "+Combo;
                tray.Text="GPT 轮盘 · "+Combo;
                try {File.WriteAllText(WheelKeys.FileName,candidate.id);}
                catch(Exception ex){Notice("快捷键已更改，但保存失败 • "+ex.Message);}
            };
            bindings.DropDownItems.Add(item);
        }
        menu.Items.Add(bindings);
        menu.Items.Add("打开轮盘",null,(s,e)=>Dispatcher.BeginInvoke(new Action(()=>Open(false))));
        AddProfileMenus(menu,ChangeNumbered,i=>Dispatcher.BeginInvoke(new Action(()=>SignIn(i))));
        menu.Items.Add("任务接力    F3 + F4",null,(s,e)=>Dispatcher.BeginInvoke(new Action(()=>ShowRelay(-1))));
        var enabled=new Forms.ToolStripMenuItem("耗尽后自动接力 · 原模型");
        enabled.Click+=(s,e)=>monitor.SetEnabled(true);
        var confirm=new Forms.ToolStripMenuItem("耗尽时提醒 · 手动确认");
        confirm.Click+=(s,e)=>monitor.SetEnabled(false);
        menu.Items.Add(enabled);
        menu.Items.Add(confirm);
        var pending=new Forms.ToolStripMenuItem("接力中的任务");
        menu.Items.Add(pending);
        menu.Opening+=(s,e)=>{
            pending.DropDownItems.Clear();
            enabled.Checked=monitor.Enabled;
            confirm.Checked=!monitor.Enabled;
            foreach(var job in monitor.Jobs){
                string project=Relay.TrimText(job.Label,24).Replace("&","&&");
                var item=new Forms.ToolStripMenuItem(Profiles.Names[job.Profile]+" · "+project+" · "+job.Badge);
                item.DropDownItems.Add(new Forms.ToolStripMenuItem(job.status){Enabled=false});
                item.DropDownItems.Add(job.Confirm?"确认接力到最高额度空闲账号":"重新查找空闲账号",null,(o,a)=>monitor.Confirm(job));
                if(job.Markdown!=null)item.DropDownItems.Add("复制 MD 文件和正文",null,(o,a)=>monitor.Copy(job));
                item.DropDownItems.Add("取消本轮接力",null,(o,a)=>monitor.Cancel(job));
                pending.DropDownItems.Add(item);
            }
            foreach(var worker in RelayWorker.Active()){
                var item=new Forms.ToolStripMenuItem(Profiles.Names[worker.profile]+" · "+worker.model.Display);
                item.DropDownItems.Add("查看接手会话",null,async(o,a)=>await worker.View());
                item.DropDownItems.Add("停止接手任务",null,(o,a)=>{
                    try{worker.Interrupt();}
                    catch(Exception){Notice("请核对接手会话，未能确认停止。");}
                });
                pending.DropDownItems.Add(item);
            }
            pending.Visible=pending.DropDownItems.Count>0;
        };
        var themeItem=new Forms.ToolStripMenuItem("深色模式"){Checked=face.dark,CheckOnClick=true};
        themeItem.CheckedChanged+=(s,e)=>{
            face.dark=themeItem.Checked;
            face.InvalidateVisual();
            try { if(face.dark)File.WriteAllText(theme,"1");else File.Delete(theme); }
            catch(Exception err){Notice("无法保存外观设置 • "+err.Message);}
        };
        menu.Items.Add(themeItem);
        focus=new WindowFocus();
        var solo=new Forms.ToolStripMenuItem("自动最小化其他 GPT 窗口"){Checked=focus.Enabled};
        solo.Click+=(s,e)=>{
            try{
                focus.Set(!focus.Enabled);
                if(focus.Enabled && !focus.Watching)Notice("当前只能在轮盘选取窗口时自动最小化");
            }catch(Exception ex){Notice("无法更改窗口设置 • "+ex.Message);}
            solo.Checked=focus.Enabled;
        };
        menu.Items.Add(solo);
        memory=new MemoryCare(()=>map,()=>opening || IsVisible,Notice);
        var lowMemory=new Forms.ToolStripMenuItem("内存紧张时回收空闲窗口内存"){Checked=memory.Enabled};
        lowMemory.Click+=(s,e)=>{
            try{memory.Set(!memory.Enabled);}
            catch(Exception ex){Notice("无法保存内存设置 • "+ex.Message);}
            lowMemory.Checked=memory.Enabled;
        };
        menu.Items.Add(lowMemory);
        menu.Items.Add("立即回收空闲窗口内存",null,(s,e)=>memory.Run(true));
        var startup=new Forms.ToolStripMenuItem("开机自启"){Checked=LoginStart.Enabled};
        startup.Click+=(s,e)=>{
            try {LoginStart.Set(!LoginStart.Enabled);}
            catch(Exception ex){Notice("无法更改开机自启 • "+ex.Message);}
            startup.Checked=LoginStart.Enabled;
        };
        menu.Opening+=(s,e)=>startup.Checked=LoginStart.Enabled;
        menu.Items.Add(startup);
        menu.Items.Add("使用说明",null,(s,e)=>System.Diagnostics.Process.Start(Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"使用说明.txt")));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("退出",null,(s,e)=>Close());
        tray=new Forms.NotifyIcon{Icon=System.Drawing.Icon.ExtractAssociatedIcon(System.Reflection.Assembly.GetExecutingAssembly().Location),
            Text="GPT 轮盘 · "+Combo,ContextMenuStrip=menu,Visible=true};
        tray.MouseClick+=(s,e)=>{if(e.Button==Forms.MouseButtons.Left)Dispatcher.BeginInvoke(new Action(()=>Open(false)));};
        monitor=new RelayMonitor(Notice);
        tray.BalloonTipClicked+=(s,e)=>Dispatcher.BeginInvoke(new Action(()=>{
            var job=monitor.Jobs.LastOrDefault(j=>j.Confirm);
            if(job!=null)ShowRelay(job.Profile,new RelayFocus(job.Profile,job.Id));
        }));
        Closing+=(s,e)=>{
            if(RelayWorker.Active().Length==0 && Relay.Sending.CurrentCount>0)return;
            e.Cancel=true;
            Notice("接力任务仍在运行。请先在托盘查看或停止接手任务，再退出轮盘。");
        };
        Closed+=(s,e)=>{monitor.Stop();login?.Cancel();release.Stop();badgeTimer.Stop();memory.Dispose();focus.Dispose();keys.Dispose();tray.Visible=false;tray.Dispose();menu.Dispose();Application.Current.Shutdown();};
        MouseMove+=(s,e)=>HoverAt(e.GetPosition(face));
        MouseLeave+=(s,e)=>Hover(-1);
        MouseLeftButtonDown+=(s,e)=>{e.Handled=true;ClickAt(e.GetPosition(face),false);};
        MouseRightButtonDown+=(s,e)=>{e.Handled=true;ClickAt(e.GetPosition(face),true);};
        PreviewKeyDown+=(s,e)=>{if(e.Key==Key.Escape || e.SystemKey==Key.Escape)Dismiss();e.Handled=true;};
        Deactivated+=(s,e)=>{if(IsVisible && !stayOpen)Dismiss();};
        release.Tick+=(s,e)=>{
            if(stayOpen){
                // A passive wheel never receives a click on the underlying desktop.
                FrameworkElement surface=face;
                double mid=Face.Size/2;
                if((InputHealth.ButtonDown() && !surface.IsMouseOver &&
                    ((Mouse.GetPosition(surface)-new Point(mid,mid)).Length>194)) ||
                   (Native.GetAsyncKeyState(18)<0 && Native.GetAsyncKeyState(9)<0) ||
                   (!keys.PassiveOpen && Native.GetAsyncKeyState(27)<0))Dismiss();
                return;
            }
            if(held && (!keys.Down() || (keys.PassiveOpen && !opening &&
                Native.GetForegroundWindow()!=foregroundBeforeOpen)))Dismiss();
        };
        monitor.Updated+=(i,path)=>{
            if(!IsVisible)return;
            RefreshCounts();
            if(path!=null)RefreshQuotas(i,path);
        };
        badgeTimer.Tick+=(s,e)=>{
            UpdateForeground();
            if(DateTimeOffset.UtcNow.ToUnixTimeSeconds()>=nextQuotaUpdate)PaintQuotas(face.quotas);
        };
        Dispatcher.BeginInvoke(DispatcherPriority.Background,new Action(()=>{
            Discover();
            RefreshQuotas();
        }));
        if(focus.Enabled && !focus.Watching)Notice("当前只能在轮盘选取窗口时自动最小化");
        if(keys.Selected!=preferred)Notice("无法启用 "+preferred.label+"，当前方式为 "+Combo+"。");
    }
    void Notice(string text)=>tray.ShowBalloonTip(3500,"GPT 轮盘",text,Forms.ToolTipIcon.Info);
    BrowserLogin login;
    async void SignIn(int i,bool fromWheel=false){
        if(monitor.Reserved(i) && !fromWheel){Notice("该账号正在接力，请稍后再登录。");return;}
        string title=Profiles.Names[i]+" · 网页登录";
        if(Profiles.LoginTarget>=0){
            if(login!=null && login.IsVisible){login.WindowState=WindowState.Normal;login.Activate();}
            Notice(Profiles.Names[Profiles.LoginTarget]+" 正在登录，请先完成或取消。");
            return;
        }
        Profiles.LoginTarget=i;
        try{
            var desktop=Profiles.FindCodex();
            bool hasLogin;
            try{hasLogin=await Task.Run(()=>Profiles.HasLogin(i,desktop));}
            catch(Exception ex) when(fromWheel && (ex is FileNotFoundException || ex is TimeoutException ||
                ex is System.ComponentModel.Win32Exception)){
                Notice("无法检查本机登录状态，将直接打开桌面端。");
                Profiles.LoginTarget=-1;
                Profiles.Launch(i);
                return;
            }
            if(!fromWheel || !hasLogin){
                if((await Profiles.ProcessesAsync(i,true)).ContainsValue(i)){
                    MessageBox.Show("请先保存工作，取消之前的授权并完全退出"+Profiles.Names[i]+"，再选择此编号。",title);
                    return;
                }
                if(hasLogin && MessageBox.Show("此编号已有登录记录，重新授权可能更换账号。继续网页登录吗？",
                    title,MessageBoxButton.OKCancel,MessageBoxImage.Question,MessageBoxResult.Cancel)!=MessageBoxResult.OK)return;
                login=new BrowserLogin(i);
                if(!await login.Run(i,desktop,hasLogin))return;
            }
            Profiles.LoginTarget=-1;
            Profiles.Launch(i);
        }catch(Exception ex){MessageBox.Show(ex.Message,title,MessageBoxButton.OK,MessageBoxImage.Warning);}
        finally{login=null;Profiles.LoginTarget=-1;monitor.Wake();}
    }
    int relayRequest;
    bool relayOpening;
    async void RelayFromShortcut(IntPtr foreground){
        int request=++relayRequest;
        // A second press also cancels a slow lookup before the window appears.
        if(relayOpening){relayOpening=false;return;}
        if(relay!=null && relay.IsVisible && relay.WindowState!=WindowState.Minimized){
            relay.CollapseRelay();
            return;
        }
        relayOpening=true;
        RelayFocus current=null;
        if(foreground!=IntPtr.Zero && foreground==Native.GetForegroundWindow()){
            try{
                var profiles=await Profiles.ProcessesAsync();
                current=await Task.Run(()=>RelayFocus.Capture(foreground,profiles));
            }catch(Exception){/* Preserve the normal account picker if the window is unavailable. */}
        }
        if(request!=relayRequest)return;
        relayOpening=false;
        if(foreground!=Native.GetForegroundWindow())return;
        ShowRelay(current?.profile??-1,current);
    }
    void ShowRelay(int i,RelayFocus current=null){
        if(opening)return;
        if(i>=Profiles.EnabledCount){i=-1;current=null;}
        relayRequest++;
        relayOpening=false;
        if(IsVisible)Dismiss();
        if(relay==null){
            relay=new RelayWindow(i,face.dark,initial:current,monitor:monitor);
            relay.Closed+=(s,e)=>relay=null;
        }
        relay.SelectSource(i,current);
    }
    void ClickAt(Point pt,bool right){
        if(!right && Face.Center(pt)){
            if(opening)return;
            KeepOpen();
            face.Filter(!face.HideEmpty);
            HoverAt(pt);
            try{
                if(face.HideEmpty)File.WriteAllText(FilterFile,"1");
                else File.Delete(FilterFile);
            }catch(Exception){Notice("这次已切换，但无法保存隐藏偏好。");}
            return;
        }
        int i=face.Index(pt);
        if(i>=0 && !right && Native.GetAsyncKeyState(17)<0 && keys.Selected?.modifier!=3){
            ShowRelay(i);
            return;
        }
        if(i>=0)OpenWindow(i,right);else Dismiss();
    }
    IntPtr Message(IntPtr h,int msg,IntPtr w,IntPtr l,ref bool handled){
        // WM_MOUSEACTIVATE: accept the click without moving keyboard focus.
        if(msg==0x21 && keys!=null && keys.PassiveOpen){
            handled=true;
            return new IntPtr(3);
        }
        if(keys!=null && keys.Handles(msg,w)){
            handled=true;
            if(keys.IsCancel(msg,w))Dismiss();
            else if(keys.IsRelay(msg,w))RelayFromShortcut(l);
            else if(keys.IsRelease(msg,w)){if(held)Dismiss();}
            else if(keys.Down()){
                if(stayOpen)Dismiss();else Open(true);
            }
        }
        return IntPtr.Zero;
    }
    void HoverAt(Point pt)=>Hover(face.Index(pt),Face.Center(pt));
    void Hover(int i,bool center=false){
        if(face.hover==i && face.centerHot==center)return;
        face.centerHot=center;
        face.hover=i;face.Cursor=i<0 && !center?Cursors.Arrow:Cursors.Hand;face.InvalidateVisual();
    }
    void KeepOpen(){
        // Detach from both key-up paths on mouse-down, before any async work.
        held=false;
        stayOpen=true;
        release.Start();
    }
    void Dismiss(){
        held=stayOpen=false;
        keys.PassiveOpen=false;release.Stop();badgeTimer.Stop();Hide();
        if(!opening){
            focus.Pause(false);
            if(repaired!=IntPtr.Zero && Native.GetForegroundWindow()==repaired)focus.Schedule(repaired);
        }
        repaired=IntPtr.Zero;
    }
    void SetMap(ProfileMap fresh){
        map=fresh;
        int mask=0;
        foreach(int index in fresh.Values)mask|=1<<index;
        face.openMask=mask;
        if(IsVisible)UpdateForeground();
    }
    void UpdateForeground(){
        var front=Native.GetForegroundWindow();
        int index=Profiles.DisplayedIndex(front==handle?foregroundBeforeOpen:front,map);
        if(index==face.active)return;
        face.active=index;
        face.InvalidateVisual();
    }
    async void Discover(){
        if(discovering)return;
        discovering=true;
        try{
            var fresh=await Profiles.ProcessesAsync();
            if(fresh==map)return;
            bool changed=map.Count!=fresh.Count || map.Any(p=>!fresh.TryGetValue(p.Key,out int idx) || idx!=p.Value || !map.Live(p.Key));
            if(changed)SetMap(fresh);
            if(!IsVisible && lastStatus==null)RefreshCounts(true);
            if(IsVisible && changed)RefreshCounts();
        }catch(Exception ex){
            if(IsVisible)WindowHealth.Record(-1,"discovery-"+ex.GetType().Name,0);
        }finally{discovering=false;}
    }
    async void RefreshCounts(bool preload=false){
        if(counting || (!IsVisible && !preload))return;
        counting=true;
        var current=map;
        int generation=view;
        try{
            var next=await Task.Run(()=>RunningTasks.Snapshot(current));
            if(current!=map || view!=generation)return;
            long now=uptime.ElapsedMilliseconds;
            for(int i=0;i<Profiles.Count;i++){
                if(next.Running[i]>=0)goodUntil[i]=now+8000;
                else if(now<goodUntil[i])next.Retain(lastStatus,i);
            }
            lastStatus=next;
            if(!next.Running.SequenceEqual(face.running) || !next.Unread.SequenceEqual(face.completed) || !next.Failed.SequenceEqual(face.failed)){
                face.running=next.Running;
                face.completed=next.Unread;
                face.failed=next.Failed;
                if(IsVisible)face.InvalidateVisual();
            }
        }catch(Exception ex){WindowHealth.Record(-1,"badges-"+ex.GetType().Name,0);}
        finally{
            counting=false;
            if(IsVisible && (current!=map || view!=generation))RefreshCounts();
        }
    }
    async void RefreshQuotas(int profile=-1,string path=null){
        if(refreshing){refreshAgain=true;return;}
        refreshing=true;
        try{
            Quota[] data;
            if(profile<0)data=await Task.Run(Profiles.ReadQuotas);
            else{
                data=(Quota[])face.quotas.Clone();
                data[profile]=await Task.Run(()=>Quota.ChangedFile(path,data[profile]));
            }
            PaintQuotas(data);
            if(!warmed){
                warmed=true;
                _=Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle,new Action(()=>{
                    if(!IsVisible)face.Warm();
                }));
            }
        }catch(Exception ex){WindowHealth.Record(-1,"quota-"+ex.GetType().Name,0);}
        finally{
            refreshing=false;
            if(refreshAgain){refreshAgain=false;RefreshQuotas();}
        }
    }
    void PaintQuotas(Quota[] data){
        long now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if(!data.SequenceEqual(face.quotas) || now>=nextQuotaUpdate){
            nextQuotaUpdate=long.MaxValue;
            foreach(var q in data){
                if(q?.week!=null)nextQuotaUpdate=Math.Min(nextQuotaUpdate,q.week.NextUpdate(now));
                if(q?.shortTerm!=null)nextQuotaUpdate=Math.Min(nextQuotaUpdate,q.shortTerm.NextUpdate(now));
            }
            face.quotas=data;
            if(face.Reflow(now) && IsVisible)HoverAt(Mouse.GetPosition(face));
            if(IsVisible)face.InvalidateVisual();
        }
    }
    void Open(bool hot){
        if(opening)return;
        FrameworkElement surface=face;
        view++;
        stayOpen=false;
        repaired=IntPtr.Zero;
        focus.Pause(true);
        held=hot;
        if(held)release.Start();else release.Stop();
        if(!IsVisible)foregroundBeforeOpen=Native.GetForegroundWindow();
        // Never flash a stale red or green badge after a long time hidden.
        if(lastStatus!=null && goodUntil.Any(t=>t>0 && t<uptime.ElapsedMilliseconds)){
            face.running=(int[])lastStatus.Running.Clone();
            face.completed=(bool[])lastStatus.Unread.Clone();
            face.failed=(bool[])lastStatus.Failed.Clone();
            for(int i=0;i<Profiles.Count;i++)if(goodUntil[i]<uptime.ElapsedMilliseconds){
                face.running[i]=0;face.completed[i]=face.failed[i]=false;
            }
        }
        face.Reflow(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        int live=0;
        foreach(var p in map)if(map.Live(p.Key))live|=1<<p.Value;
        face.openMask=live;
        UpdateForeground();
        Hover(-1);face.InvalidateVisual();
        var cursor=Forms.Cursor.Position;
        var area=Forms.Screen.FromPoint(cursor).WorkingArea;
        var t=HwndSource.FromHwnd(handle).CompositionTarget.TransformFromDevice;
        double width=area.Width*t.M11,height=area.Height*t.M22;
        int design=Face.Size;
        double size=Math.Min(design,Math.Min(width,height));
        Width=Height=size;
        if(surface.LayoutTransform.Value.M11!=size/design)
            surface.LayoutTransform=new ScaleTransform(size/design,size/design);
        surface.Width=surface.Height=design;
        Left=area.Left*t.M11+Math.Max(0,Math.Min(width-size,(cursor.X-area.Left)*t.M11-size/2));
        Top=area.Top*t.M22+Math.Max(0,Math.Min(height-size,(cursor.Y-area.Top)*t.M22-size/2));
        if(!IsVisible && SystemParameters.ClientAreaAnimation){
            var scale=new ScaleTransform(1,1);
            surface.RenderTransformOrigin=new Point(.5,.5);
            surface.RenderTransform=scale;
            var enter=new DoubleAnimation(.935,1,TimeSpan.FromMilliseconds(126)){
                EasingFunction=new CubicEase{EasingMode=EasingMode.EaseOut},FillBehavior=FillBehavior.Stop};
            scale.BeginAnimation(ScaleTransform.ScaleXProperty,enter);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty,enter);
            surface.BeginAnimation(OpacityProperty,new DoubleAnimation(.55,1,TimeSpan.FromMilliseconds(90)){FillBehavior=FillBehavior.Stop});
        }
        keys.PassiveOpen=(hot && keys.Selected==WheelKeys.Options[0]);
        ShowActivated=!keys.PassiveOpen;
        Show();
        if(!keys.PassiveOpen)Activate();
        Discover();
        RefreshCounts();
        badgeTimer.Start();
        HoverAt(Mouse.GetPosition(face));
        RefreshQuotas();
    }
    internal static bool CanFocus(IntPtr current,IntPtr target,IntPtr wheel,IntPtr original)=>
        current==target || current==wheel || current==original || current==IntPtr.Zero;
    async void StartExit(int i,ProfileMap pressed){
        // Release the wheel while this instance handles WM_CLOSE. Block only
        // attempts to re-open or exit the very same profile until it finishes.
        if(!closing.Add(i))return;
        var elapsed=System.Diagnostics.Stopwatch.StartNew();
        string outcome="exit-error";
        try{outcome=await ExitProfile(i,pressed);}
        catch(Exception ex){
            outcome="exit-error-"+ex.GetType().Name;
            Notice(Profiles.Names[i]+" 无法确认状态或完成退出，请稍后重试。");
        }finally{
            closing.Remove(i);
            WindowHealth.Record(i,outcome,elapsed.ElapsedMilliseconds);
        }
    }
    async Task<string> ExitProfile(int i,ProfileMap pressed){
        string name=Profiles.Names[i];
        var target=await Profiles.ProcessesAsync(force:true);
        SetMap(target);
        int pid=ProfileExit.Target(target,i);
        if(pid==0){Notice(name+" 未在运行。");return "exit-absent";}
        if(pid<0 || ProfileExit.Target(pressed,i)!=pid || !pressed.Live(pid) || waking.Contains(pid)){
            Notice(name+" 的实例已变化或正在唤醒，已取消退出。");
            return "exit-changed";
        }
        string reason=await Task.Run(()=>ProfileExit.Close(target,i,pid));
        if(reason!=null){Notice(name+" "+reason);return "exit-stopped";}
        face.openMask&=~(1<<i);
        Discover();
        return "exit pid="+pid;
    }
    internal static bool WantsExit(bool right,bool shift)=>right && !shift;
    async void OpenWindow(int i,bool right){
        if(opening)return;
        // A previous click may have closed or refocused the original foreground.
        if(stayOpen){
            var foreground=Native.GetForegroundWindow();
            if(foreground!=handle)foregroundBeforeOpen=foreground;
        }
        if(right)KeepOpen();
        if(closing.Contains(i)){Notice(Profiles.Names[i]+" 正在退出，请稍后重试。");return;}
        opening=true;
        // Freeze the gesture at mouse-down. Quota never changes the action.
        bool exit=WantsExit(right,Native.GetAsyncKeyState(16)<0);
        bool recover=right && !exit;
        var pressed=map;
        memory.Touch(i);
        int ticket=++selection;
        IntPtr confirmed=IntPtr.Zero;
        var elapsed=System.Diagnostics.Stopwatch.StartNew();
        string outcome="failed";
        try {
            // Do not transfer the matching button-up to a different application.
            while(InputHealth.ButtonDown() && elapsed.ElapsedMilliseconds<1500)await Task.Delay(12);
            if(InputHealth.ButtonDown()){outcome="button-held";return;}
            if(right && !stayOpen){outcome="cancel";return;}
            if(Mouse.Captured!=null)Mouse.Capture(null);
            if(exit){
                StartExit(i,pressed);
                outcome=null;
                return;
            }
            // Shift + right click cycles focus through the wheel. A normal
            // selection leaves the current editor alone until the target is ready.
            if(recover && keys.PassiveOpen && Native.GetForegroundWindow()==foregroundBeforeOpen){
                int originalPid,profile;
                Native.GetWindowThreadProcessId(foregroundBeforeOpen,out originalPid);
                if(map.TryGetValue(originalPid,out profile) && profile==i)
                    WindowHealth.Record(i,"before-refocus "+InputHealth.State(foregroundBeforeOpen,originalPid),0);
                Activate();
            }
            var fresh=await Profiles.ProcessesAsync(i);
            if(recover && !stayOpen){outcome="cancel";return;}
            SetMap(fresh);
            var h=Profiles.Windows(fresh)[i];
            if(!CanFocus(Native.GetForegroundWindow(),h,handle,foregroundBeforeOpen)){
                outcome="focus-changed";
                return;
            }
            if(h==IntPtr.Zero){
                if(recover){outcome="no-window";Notice(Profiles.Names[i]+" 没有可恢复的窗口。");return;}
                Dismiss();
                if(i>0 && !fresh.ContainsValue(i)){
                    SignIn(i,true);
                    outcome="login-check";
                    return;
                }
                await Task.Run(()=>Profiles.Launch(i));
                outcome="launch";
                return;
            }
            int pid,index;
            Native.GetWindowThreadProcessId(h,out pid);
            if(!fresh.TryGetValue(pid,out index) || index!=i || !fresh.Live(pid))return;
            if(waking.Contains(pid)){outcome="already-waking";return;}
            if(recover)InputHealth.Diagnose(i,h,pid,"manual");
            var mode=WindowHealth.Mode(Native.IsWindowVisible(h),Native.IsIconic(h));
            bool restoring=mode!=WindowHealth.RestoreMode.Activate;
            bool appWake=mode==WindowHealth.RestoreMode.Hidden;
            if(restoring){
                if(!await WindowHealth.Responsive(h,pid) && !await WindowHealth.Responsive(h,pid)){
                    outcome="blocked-before-restore";
                    InputHealth.Diagnose(i,h,pid,outcome);
                    Notice(Profiles.Names[i]+" 暂未响应或有弹窗，已暂停恢复。");
                    return;
                }
                if(recover && !stayOpen){outcome="cancel";return;}
                if(!WindowHealth.SameWindow(h,pid) || !CanFocus(Native.GetForegroundWindow(),h,handle,foregroundBeforeOpen)){
                    outcome="focus-changed";
                    return;
                }
                if(appWake){
                    if(!recover)Dismiss();
                    // Waiting for Electron can take seconds. Release the wheel
                    // immediately and never focus an obsolete selection.
                    WakeHidden(i,h,pid,recover,ticket,foregroundBeforeOpen);
                    outcome="waking pid="+pid;
                    return;
                }else if(Native.IsWindowVisible(h) && Native.IsIconic(h)){
                    Native.ShowWindowAsync(h,9);
                }
            }
            bool ready=await WindowHealth.WaitReady(()=>WindowHealth.SameWindow(h,pid),
                ()=>Profiles.Displayed(h),()=>WindowHealth.Responsive(h,pid));
            if(recover && !stayOpen){outcome="cancel";return;}
            if(!ready){
                outcome="not-ready";
                InputHealth.Diagnose(i,h,pid,outcome);
                Notice(Profiles.Names[i]+" 尚未恢复或有弹窗。已保留原窗口，请稍后重试。");
                return;
            }
            var current=Native.GetForegroundWindow();
            if(!CanFocus(current,h,handle,foregroundBeforeOpen)){
                outcome="focus-changed";
                return;
            }
            if(current!=h)Native.SetForegroundWindow(h);
            if(!recover)Dismiss();
            if(Native.GetForegroundWindow()!=h)await Task.Delay(90);
            if(!WindowHealth.SameWindow(h,pid) || Native.GetForegroundWindow()!=h || !Profiles.Displayed(h)){
                outcome="not-foreground";
                Notice("已找到"+Profiles.Names[i]+"，请点击任务栏中闪烁的窗口。");
                return;
            }
            if(recover){
                await Task.Delay(65);
                if(InputHealth.CancelStaleCapture(h,pid))WindowHealth.Record(i,"cancel-capture",elapsed.ElapsedMilliseconds);
                WindowHealth.Repaint(h,pid);
            }
            confirmed=h;
            if(stayOpen)TrackRecovery(i,h);
            outcome=(recover?"refocus":restoring?"restore-minimized":"activate")+" pid="+pid;
            ObserveInput(i,h,pid,recover,false,ticket);
        } catch(Exception ex){Notice("操作失败 • "+ex.Message);}
        finally{
            if(IsVisible && !stayOpen)Dismiss();
            opening=false;
            if(!IsVisible){
                focus.Pause(false);
                if(confirmed!=IntPtr.Zero)focus.Schedule(confirmed);
            }
            if(outcome!=null)WindowHealth.Record(i,outcome,elapsed.ElapsedMilliseconds);
        }
    }
    void TrackRecovery(int i,IntPtr h){
        repaired=foregroundBeforeOpen=h;
        face.active=i;
        face.InvalidateVisual();
    }
    async void WakeHidden(int i,IntPtr h,int pid,bool manual,int ticket,IntPtr original){
        if(!waking.Add(pid))return;
        int generation=view;
        var sw=System.Diagnostics.Stopwatch.StartNew();
        bool current()=>ticket==selection && generation==view && (!IsVisible || (manual && stayOpen)) && WindowHealth.SameWindow(h,pid) &&
            CanFocus(Native.GetForegroundWindow(),h,handle,original);
        try{
            bool ok=await WindowHealth.Wake(h,pid,()=>Profiles.Launch(i),()=>current() && !Native.IsWindowVisible(h));
            if(!current())return;
            if(!ok){
                InputHealth.Diagnose(i,h,pid,"hidden-wake-unconfirmed");
                Notice(Profiles.Names[i]+" 暂未确认页面恢复，已保留原进程。");
                return;
            }
            if(Native.GetForegroundWindow()!=h)Native.SetForegroundWindow(h);
            await Task.Delay(90);
            if(!current() || Native.GetForegroundWindow()!=h)return;
            if(manual)WindowHealth.Repaint(h,pid);
            if(stayOpen)TrackRecovery(i,h);else focus.Schedule(h);
            WindowHealth.Record(i,"hidden-wake pid="+pid,sw.ElapsedMilliseconds);
            ObserveInput(i,h,pid,manual,true,ticket);
        }catch(Exception ex){
            WindowHealth.Record(i,"wake-error "+ex.GetType().Name,sw.ElapsedMilliseconds);
            if(current())Notice("唤醒失败 • "+ex.Message);
        }finally{waking.Remove(pid);}
    }
    async void ObserveInput(int i,IntPtr h,int pid,bool manual,bool appWake,int ticket){
        var sw=System.Diagnostics.Stopwatch.StartNew();
        await Task.Delay(650);
        if(!WindowHealth.SameWindow(h,pid) || Native.GetForegroundWindow()!=h)return;
        bool ok=await WindowHealth.Responsive(h,pid);
        if(!WindowHealth.SameWindow(h,pid) || Native.GetForegroundWindow()!=h)return;
        // Repair a frame already left visible by an earlier external SW_SHOW.
        // Give a normal restore time to reattach the page. Never retry in a loop.
        bool current()=>ticket==selection && !opening && (!IsVisible || (manual && stayOpen && repaired==h)) && WindowHealth.SameWindow(h,pid) &&
            Native.GetForegroundWindow()==h && Profiles.Displayed(h) && WindowHealth.IsWindowEnabled(h);
        bool eligible()=>current() && InputHealth.SafeToRefocus(h,pid) &&
            WindowHealth.MayRepair(Native.GetForegroundWindow()==h,Profiles.Displayed(h),WindowHealth.IsWindowEnabled(h),
                WindowHealth.HasPage(h,pid) && InputHealth.HasInput(h,pid),appWake);
        if(!current())return;
        if(ok && InputHealth.StaleCapture(h,pid,out var captured)){
            await Task.Delay(350);
            if(current() && InputHealth.StaleCapture(h,pid,out var again) && again==captured &&
                InputHealth.CancelStaleCapture(h,pid)){
                WindowHealth.Record(i,"release-stale-capture pid="+pid,sw.ElapsedMilliseconds);
                WindowHealth.Repaint(h,pid);
            }
        }
        if(ok && eligible()){
            await Task.Delay(450);
            if(eligible() && waking.Add(pid)){
                try{
                    WindowHealth.Record(i,"repair-input "+InputHealth.State(h,pid),sw.ElapsedMilliseconds);
                    bool restored=await WindowHealth.Wake(h,pid,()=>Profiles.Launch(i),eligible);
                    if(restored)restored=await WindowHealth.WaitReady(current,()=>InputHealth.HasInput(h,pid),
                        ()=>WindowHealth.Responsive(h,pid),1200);
                    WindowHealth.Record(i,(restored?"page-restored ":"wake-unconfirmed ")+InputHealth.State(h,pid),sw.ElapsedMilliseconds);
                    if(!restored && WindowHealth.SameWindow(h,pid) && Native.GetForegroundWindow()==h){
                        InputHealth.Diagnose(i,h,pid,"missing-after-wake");
                        Notice(Profiles.Names[i]+" 页面仍未就绪，已记录诊断，未结束任务。");
                    }
                    if(restored && Native.GetForegroundWindow()==h && !opening && !IsVisible)focus.Schedule(h);
                }catch(Exception ex){WindowHealth.Record(i,"wake-error "+ex.GetType().Name,sw.ElapsedMilliseconds);Notice("唤醒失败 • "+ex.Message);}
                finally{waking.Remove(pid);}
                return;
            }
        }
        if(!current())return;
        if(!ok || !InputHealth.HasInput(h,pid) || !WindowHealth.HasPage(h,pid)){
            InputHealth.Diagnose(i,h,pid,ok?"input-missing":"blocked-after-focus");
            if(manual)Notice(Profiles.Names[i]+" 尚未确认输入焦点，请检查弹窗。已记录状态，未关闭窗口。");
        }else WindowHealth.Record(i,"followup "+InputHealth.State(h,pid),sw.ElapsedMilliseconds);
    }
    [STAThread] static int Main(string[] args) {
        try {
            if(args.Contains("--check"))return Check();
            Profiles.EnabledCount=Profiles.ReadNumbered(Profiles.CountFile)+1;
            if(args.Length==2 && args[0]=="--preview"){new Face().Save(args[1]);return 0;}
            if(args.Contains("--enable-startup")){LoginStart.Set(true);return 0;}
            using(var m=new Mutex(true,@"Local\GPTWheel.Share.1",out bool created)){
                if(!created){if(args.Contains("--startup"))return 0; MessageBox.Show("轮盘已在运行。将鼠标移到托盘彩色圆环上可查看快捷键。","GPT 轮盘");return 0;}
                foreach(string k in Environment.GetEnvironmentVariables().Keys)
                    if(Profiles.RemoveInheritedSetting(k))Environment.SetEnvironmentVariable(k,null);
                var app=new Application{ShutdownMode=ShutdownMode.OnExplicitShutdown};
                var wheel=new Wheel();
                return app.Run();
            }
        }catch(Exception ex){if(args.Contains("--check"))Console.WriteLine(ex);else MessageBox.Show(ex.Message,"GPT 轮盘");return 1;}
    }
    static void CheckProfileMenus(){
        string path=Path.Combine(Path.GetTempPath(),Guid.NewGuid()+".mode");
        try{
            if(Profiles.ReadNumbered(path)!=4 || Profiles.EnabledCount!=5)throw new Exception("default numbered count");
            foreach(string text in new[]{"","0","-1","19","four"}){
                File.WriteAllText(path,text);
                if(Profiles.ReadNumbered(path)!=4)throw new Exception("invalid count");
            }
            int login=-1;
            using(var menu=new Forms.ContextMenuStrip()){
                AddProfileMenus(menu,n=>{
                    Profiles.SaveNumbered(path,n);
                    Profiles.EnabledCount=Profiles.ReadNumbered(path)+1;
                    return true;
                },i=>login=i);
                var counts=((Forms.ToolStripMenuItem)menu.Items[0]).DropDownItems;
                var logins=((Forms.ToolStripMenuItem)menu.Items[1]).DropDownItems;
                foreach(int n in new[]{4,18,1,7,4}){
                    counts[n-1].PerformClick();
                    if(Profiles.EnabledCount!=n+1)throw new Exception("profile count round trip");
                    for(int j=0;j<Profiles.Count-1;j++){
                        if(((Forms.ToolStripMenuItem)counts[j]).Checked!=(j+1==n) || logins[j].Available!=(j<n))
                            throw new Exception("profile menu "+n);
                    }
                    logins[n-1].PerformClick();
                    if(login!=n)throw new Exception("login menu target");
                }
            }
            new Face().CheckCounts();
            Console.WriteLine("Passed: profile settings, tray menu, login choices, 1-18 layouts and embedded avatars.");
        }finally{File.Delete(path);}
    }
    static int Check(){
        // The console self-test has no WinForms message loop to resume async checks.
        Forms.WindowsFormsSynchronizationContext.AutoInstall=false;
        CheckProfileMenus();
        Profiles.EnabledCount=Profiles.Count;
        Regression.Check();
        CheckSwitching().GetAwaiter().GetResult();
        Profiles.CheckLaunch();
        BrowserLogin.Check();
        new RelayWindow(0,false,sample:true).Close();
        Face.CheckArea();
        new Face().Warm();
        var sample=new ProfileMap();
        for(int i=0;i<Profiles.Count;i++){
            int pid=i+101;
            sample.Add(pid,i);
            var window=new IntPtr(i+1);
            if(Profiles.DisplayedIndex(window,pid,sample,p=>p==pid,h=>h==window)!=i ||
               Profiles.DisplayedIndex(window,pid,sample,p=>true,h=>false)!=-1 ||
               Profiles.DisplayedIndex(window,pid,sample,p=>false,h=>true)!=-1 ||
               Profiles.DisplayedIndex(IntPtr.Zero,pid,sample,p=>true,h=>true)!=-1)
                throw new Exception("active avatar mapping");
        }
        if(Profiles.DisplayedIndex(new IntPtr(99),99,sample,p=>true,h=>true)!=-1)throw new Exception("unrelated foreground");
        var f=new Face();
        var clockwise=new[]{4,1,2,10,15,17,5,7,9,13,14,12,8,6,18,16,11,3,0};
        var centers=Enumerable.Range(0,Profiles.Count).Select(k=>k*2*Math.PI/Profiles.Count)
            .Select(a=>new Point(208+118*Math.Sin(a),208-118*Math.Cos(a)));
        if(!centers.Select(f.Index).SequenceEqual(clockwise) ||
           f.Index(new Point(208,208))!=-1 || f.Index(new Point(2,2))!=-1)throw new Exception("hit testing");
        if(Profiles.Names.Length!=Profiles.Count || Profiles.Homes.Length!=Profiles.Count)throw new Exception("profile count");
        if(f.Index(new Point(208,78))!=4 || f.Index(new Point(208,120))!=4 || f.Index(new Point(208,26))!=4)throw new Exception("04 placement");
        if(f.Index(new Point(360,108))!=10 || f.Index(new Point(56,108))!=11 ||
           f.Index(new Point(384,163))!=15 || f.Index(new Point(32,163))!=16 ||
           f.Index(new Point(295,368))!=9 || f.Index(new Point(121,368))!=12 ||
           f.Index(new Point(238,388))!=13 || f.Index(new Point(178,388))!=14 ||
           f.Index(new Point(389,223))!=17 || f.Index(new Point(27,223))!=18)throw new Exception("outer sector placement");
        if(Profiles.Identify("ChatGPT.exe --user-data-dir=other","")!=-1)throw new Exception("unknown window");
        if(new Quota.Slot{used_percent=13,resets_at=1000}.Left!=null || new Quota.Slot{used_percent=13}.Left!=87)throw new Exception("limits");
        return 0;
    }
    static async Task CheckSwitching(){
        if(WindowHealth.Mode(false,true)!=WindowHealth.RestoreMode.Hidden ||
           WindowHealth.Mode(false,false)!=WindowHealth.RestoreMode.Hidden ||
           WindowHealth.Mode(true,true)!=WindowHealth.RestoreMode.Minimized ||
           WindowHealth.Mode(true,false)!=WindowHealth.RestoreMode.Activate)
            throw new Exception("hidden and minimized routes");
        for(int bits=0;bits<32;bits++){
            if(WindowHealth.MayRepair((bits&1)!=0,(bits&2)!=0,(bits&4)!=0,(bits&8)!=0,(bits&16)!=0)!=(bits==7))
                throw new Exception("page recovery guard");
        }
        if(await WindowHealth.Wake(IntPtr.Zero,0,()=>throw new Exception("invalid launch"),()=>true))
            throw new Exception("stale wake");
        IntPtr target=new IntPtr(1),wheel=new IntPtr(2),original=new IntPtr(3);
        if(CanFocus(new IntPtr(4),target,wheel,original) ||
           !CanFocus(original,target,wheel,original) || !CanFocus(wheel,target,wheel,original) ||
           !CanFocus(target,target,wheel,original))throw new Exception("foreground changed");
        for(int i=0;i<Profiles.Count;i++){
            if(WindowFocus.MayMinimize(target,target) || WindowFocus.MayMinimize(IntPtr.Zero,target) ||
               !WindowFocus.MayMinimize(original,target))throw new Exception("minimize scope");
        }
        if(Profiles.Identify("ChatGPT.exe",
            @"C:\Program Files\WindowsApps\OpenAI.Codex_test\app\ChatGPT.exe")!=0)
            throw new Exception("default profile with launch flag");
        int ticks=0,pings=0;
        bool ok=await WindowHealth.WaitReady(()=>true,()=>++ticks>5,()=>Task.FromResult(++pings>1));
        if(!ok || pings!=2)throw new Exception("slow window");
        if(await WindowHealth.WaitReady(()=>true,()=>false,()=>throw new Exception("hidden window ping"),80))
            throw new Exception("hidden window accepted");
        if(await WindowHealth.WaitReady(()=>true,()=>true,()=>Task.FromResult(false),80))
            throw new Exception("unresponsive window accepted");
        bool valid=true;
        if(await WindowHealth.WaitReady(()=>valid,()=>true,()=>{valid=false;return Task.FromResult(true);}))
            throw new Exception("stale window accepted");
        Console.WriteLine("Switch checks passed: foreground, launch scope, slow restore, hidden, unresponsive, stale window.");
    }
}
