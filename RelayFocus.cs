using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Automation;

static partial class RunningTasks {
    // Only read the navigation setting. Neither recency nor the last failed
    // turn identifies the thread currently open in the foreground window.
    internal static string LocalRoute(string home){
        var paths=new List<string>();
        Read(Path.Combine(home,".codex-global-state.sqlite"),
            @"SELECT value FROM settings WHERE key='desktop-last-route-v1'
              AND scope LIKE 'electron-owner-atoms:%' LIMIT 2",row=>{
            while(Row(row))paths.Add(Field(row,0));
        });
        return paths.Count==1?RelayFocus.ParseRoute(paths[0]):null;
    }
}

sealed class RelayFocus {
    internal readonly int profile;
    internal readonly string id;
    internal RelayFocus(int profile,string id){this.profile=profile;this.id=id;}

    internal static string ParseRoute(string json){
        if(string.IsNullOrWhiteSpace(json) || json.Length>16384)return null;
        try{
            var value=new JavaScriptSerializer().DeserializeObject(json);
            if(value is Dictionary<string,object> obj)obj.TryGetValue("route",out value);
            if(!(value is string route) || !route.StartsWith("/local/",StringComparison.Ordinal))return null;
            string token=route.Substring(7).Split('?','#')[0].TrimEnd('/');
            return Guid.TryParseExact(token,"D",out var guid)?guid.ToString("D"):null;
        }catch(ArgumentException){return null;}catch(InvalidOperationException){return null;}
    }

    internal static RelayFocus Capture(IntPtr hwnd,ProfileMap map){
        if(hwnd==IntPtr.Zero || !Profiles.Displayed(hwnd))return null;
        Native.GetWindowThreadProcessId(hwnd,out int pid);
        if(!map.TryGetValue(pid,out int i) || i>=Profiles.EnabledCount || !map.Live(pid))return null;
        int windows=0;
        bool found=false;
        Profiles.Windows(map,(w,index)=>{
            if(index!=i)return;
            if(w==hwnd)found=true;
            if(Native.IsWindowVisible(w))windows++;
        });
        if(!found)return null;
        string home=Profiles.Homes[i];
        if(Quota.Read(home)?.Exhausted(DateTimeOffset.UtcNow.ToUnixTimeSeconds())!=true)return null;
        string id=null;
        if(windows==1){
            try{id=RunningTasks.LocalRoute(home);}
            catch(IOException){}catch(UnauthorizedAccessException){}
        }
        return new RelayFocus(i,id);
    }

    internal int Match(IEnumerable<Relay.Chat> chats){
        if(id==null)return -1;
        int n=-1,j=0;
        foreach(var c in chats){
            if(c.profile==profile && string.Equals(c.id,id,StringComparison.OrdinalIgnoreCase)){
                if(n>=0)return -1;
                n=j;
            }
            j++;
        }
        return n;
    }
    internal bool StillCurrent(Relay.Chat c){
        return c.profile==profile && id!=null && id==c.id && RunningTasks.LocalRoute(Profiles.Homes[profile])==id;
    }
}

// Invoked only by an explicit click on the matched chat's confirmation button.
// No global keystrokes or clipboard writes. A missed match leaves a draft.
static class RelaySend {
    static readonly Condition Edit=new PropertyCondition(AutomationElement.ControlTypeProperty,ControlType.Edit);
    static readonly Condition Button=new PropertyCondition(AutomationElement.ControlTypeProperty,ControlType.Button);
    internal static bool Exact(string value,string prompt)=>!string.IsNullOrEmpty(prompt) &&
        string.Equals(value?.Trim(),prompt,StringComparison.Ordinal);
    internal static bool IsSend(string name)=>name=="发送" || name=="发送消息" || name=="Send" || name=="Send message";

    static bool Current(IntPtr hwnd,int pid,ProfileMap map,int target)=>
        hwnd!=IntPtr.Zero && Native.GetForegroundWindow()==hwnd && map.Live(pid) &&
        map.TryGetValue(pid,out int i) && i==target && WindowHealth.SameWindow(hwnd,pid) && Profiles.Displayed(hwnd);
    static bool Matches(AutomationElement input,string prompt){
        return input.Current.ClassName=="ProseMirror" && !input.Current.IsOffscreen && input.Current.IsEnabled &&
            input.TryGetCurrentPattern(ValuePattern.Pattern,out var value) &&
            Exact(((ValuePattern)value).Current.Value,prompt);
    }
    static bool Locate(IntPtr hwnd,string prompt,out AutomationElement input,out InvokePattern send){
        input=null;send=null;
        var root=AutomationElement.FromHandle(hwnd);
        if(root==null)return false;
        foreach(AutomationElement editor in root.FindAll(TreeScope.Descendants,Edit)){
            if(!Matches(editor,prompt))continue;
            if(input!=null)return false;
            input=editor;
        }
        if(input==null)return false;
        var panel=TreeWalker.ControlViewWalker.GetParent(input);
        if(panel==null)return false;
        foreach(AutomationElement b in panel.FindAll(TreeScope.Descendants,Button)){
            if(!IsSend(b.Current.Name) || !b.Current.IsEnabled || b.Current.IsOffscreen)continue;
            if(send!=null || !b.TryGetCurrentPattern(InvokePattern.Pattern,out var pattern))return false;
            send=(InvokePattern)pattern;
        }
        return send!=null;
    }
    internal static async Task<bool> TrySend(IntPtr hwnd,int pid,ProfileMap map,int target,string prompt,Action recheck){
        var elapsed=Stopwatch.StartNew();
        bool seen=false;
        while(elapsed.ElapsedMilliseconds<6500){
            await Task.Delay(230).ConfigureAwait(false);
            if(!Current(hwnd,pid,map,target)){
                if(seen)return false;
                continue;
            }
            seen=true;
            AutomationElement editor;
            InvokePattern send;
            try{if(!Locate(hwnd,prompt,out editor,out send))continue;}
            catch(ElementNotAvailableException){continue;}
            recheck();
            if(!Matches(editor,prompt) || !Current(hwnd,pid,map,target) || elapsed.ElapsedMilliseconds>=6500)return false;
            // Do not retry Invoke, even when the app does not acknowledge it.
            send.Invoke();
            return true;
        }
        return false;
    }
}
