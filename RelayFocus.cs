using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;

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
        string id=null;
        if(windows==1 && ProfileExit.Target(map,i)==pid){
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
