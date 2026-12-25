using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

static partial class Profiles {
    const string Family = "OpenAI.Codex_2p2nqsd0c76g0";
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, ExactSpelling=true)]
    static extern int GetPackagesByPackageFamily(string family, ref uint count, IntPtr names, ref uint length, IntPtr buffer);
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, ExactSpelling=true)]
    static extern int GetPackagePathByFullName(string name, ref uint length, StringBuilder path);

    internal static string FindCodex(){
        uint count=0, chars=0;
        if(GetPackagesByPackageFamily(Family,ref count,IntPtr.Zero,ref chars,IntPtr.Zero)==122 && count>0 && chars>0){
            var names=Marshal.AllocHGlobal(checked((int)count*IntPtr.Size));
            var text=Marshal.AllocHGlobal(checked((int)chars*2));
            try{
                if(GetPackagesByPackageFamily(Family,ref count,names,ref chars,text)==0){
                    Version best=null;
                    string chosen=null;
                    for(int n=0;n<count;n++){
                        string full=Marshal.PtrToStringUni(Marshal.ReadIntPtr(names,n*IntPtr.Size));
                        var pieces=full.Split('_');
                        if(pieces.Length<2 || !Version.TryParse(pieces[1],out var version))continue;
                        uint size=0;
                        if(GetPackagePathByFullName(full,ref size,null)!=122 || size==0)continue;
                        var path=new StringBuilder((int)size);
                        if(GetPackagePathByFullName(full,ref size,path)!=0)continue;
                        string exe=Path.Combine(path.ToString(),"app","ChatGPT.exe");
                        if(File.Exists(exe) && (best==null || version>best)){best=version;chosen=exe;}
                    }
                    if(chosen!=null)return chosen;
                }
            }finally{
                Marshal.FreeHGlobal(text);
                Marshal.FreeHGlobal(names);
            }
        }
        throw new FileNotFoundException("未找到兼容的 Codex 桌面应用。请先安装并打开 Windows 商店版 Codex。");
    }

    internal static bool RemoveInheritedSetting(string key){
        return !key.Equals("CODEX_CA_CERTIFICATE",StringComparison.OrdinalIgnoreCase) &&
            new[]{"CODEX_","OPENAI_","CHATGPT_","ANTHROPIC_"}.Any(prefix=>key.StartsWith(prefix,StringComparison.OrdinalIgnoreCase));
    }
    internal static string LocalExceptions(string existing){
        var entries=(existing??"").Split(',').Select(x=>x.Trim()).Where(x=>x.Length>0);
        return string.Join(",",entries.Concat(new[]{"localhost","127.0.0.1","::1","[::1]"}).Distinct(StringComparer.OrdinalIgnoreCase));
    }
    static ProcessStartInfo ClientInfo(int i,string exe){
        if(i<0 || i>=Count)throw new ArgumentOutOfRangeException(nameof(i));
        var info=new ProcessStartInfo(exe){UseShellExecute=false,WorkingDirectory=Path.GetDirectoryName(exe)};
        foreach(string key in info.EnvironmentVariables.Keys.Cast<string>().ToArray())
            if(RemoveInheritedSetting(key))info.EnvironmentVariables.Remove(key);
        if(i!=0){
            info.EnvironmentVariables["CODEX_HOME"]=Homes[i];
            info.EnvironmentVariables["NO_PROXY"]=LocalExceptions(info.EnvironmentVariables["NO_PROXY"]);
        }
        return info;
    }
    internal static ProcessStartInfo StartInfo(int i,string exe){
        var info=ClientInfo(i,exe);
        if(i!=0){
            string data=Path.Combine(Path.GetDirectoryName(Homes[i]),"desktop-data");
            info.EnvironmentVariables["CODEX_ELECTRON_USER_DATA_PATH"]=data;
            info.Arguments="--user-data-dir=\""+data+"\"";
        }
        return info;
    }
    // Use only the client bundled with the Store app. Codex handles OAuth and storage.
    internal static ProcessStartInfo LoginInfo(int i,string desktop,bool status){
        if(i<=0 || i>=Count)throw new ArgumentOutOfRangeException(nameof(i));
        return ServerInfo(i,desktop,status);
    }
    internal static ProcessStartInfo ServerInfo(int i,string desktop,bool status=false){
        var info=ClientInfo(i,Path.Combine(Path.GetDirectoryName(desktop),"resources","codex.exe"));
        info.Arguments=status?"login status":"app-server --stdio";
        if(!status){
            info.RedirectStandardInput=info.RedirectStandardOutput=info.RedirectStandardError=true;
            info.StandardOutputEncoding=Encoding.UTF8;
        }
        info.WorkingDirectory=Homes[i];
        info.CreateNoWindow=true;
        return info;
    }
    internal static bool HasLogin(int i,string desktop){
        var check=LoginInfo(i,desktop,true);
        if(!File.Exists(check.FileName))throw new FileNotFoundException("未找到随附的 codex.exe，请更新商店版 Codex。");
        if(!Directory.Exists(Homes[i]))return false;
        using(var status=Process.Start(check)){
            if(!status.WaitForExit(15000)){
                if(!status.HasExited)status.Kill();
                throw new TimeoutException("登录状态检查超时。请先打开对应编号核对账号，再决定是否重试。");
            }
            return status.ExitCode==0;
        }
    }
    internal static volatile int LoginTarget=-1;
    public static void Launch(int i){
        if(i==LoginTarget)throw new InvalidOperationException("请等待网页登录结束后再打开该编号。");
        var start=StartInfo(i,FindCodex());
        if(i!=0){
            Directory.CreateDirectory(Homes[i]);
            Directory.CreateDirectory(start.EnvironmentVariables["CODEX_ELECTRON_USER_DATA_PATH"]);
        }
        using(var launched=Process.Start(start)){}
        lock(queryLock)cached=null;
    }
    internal static void CheckLaunch(){
        const string sample=@"C:\Program Files\WindowsApps\OpenAI.Codex_test\app\ChatGPT.exe";
        if(LocalExceptions(null)!="localhost,127.0.0.1,::1,[::1]" ||
            LocalExceptions("internal, localhost,127.0.0.1")!="internal,localhost,127.0.0.1,::1,[::1]" ||
            RemoveInheritedSetting("codex_ca_certificate") || !RemoveInheritedSetting("CODEX_HOME"))
            throw new Exception("Network settings");
        foreach(int id in new[]{-1,0,Count}){
            try{LoginInfo(id,sample,false);throw new Exception("Invalid browser login target");}
            catch(ArgumentOutOfRangeException){}
        }
        if(Homes.Distinct(StringComparer.OrdinalIgnoreCase).Count()!=Count)throw new Exception("Duplicate profiles");
        for(int i=0;i<Count;i++){
            var info=StartInfo(i,sample);
            if(Identify("ChatGPT.exe "+info.Arguments,sample)!=i)throw new Exception("Profile mapping");
            if(i==0 && (info.Arguments!="" || info.EnvironmentVariables["CODEX_HOME"]!=null ||
                info.EnvironmentVariables["CODEX_ELECTRON_USER_DATA_PATH"]!=null))throw new Exception("Default profile");
            if(i>0 && (info.EnvironmentVariables["CODEX_HOME"]!=Homes[i] ||
                info.EnvironmentVariables["CODEX_ELECTRON_USER_DATA_PATH"]!=Path.Combine(Path.GetDirectoryName(Homes[i]),"desktop-data")))
                throw new Exception("Profile environment");
            if(i==0)continue;
            foreach(bool status in new[]{false,true}){
                var login=LoginInfo(i,sample,status);
                if(login.FileName!=Path.Combine(Path.GetDirectoryName(sample),"resources","codex.exe") ||
                    login.Arguments!=(status?"login status":"app-server --stdio") || !login.CreateNoWindow ||
                    login.UseShellExecute || login.RedirectStandardOutput==status || login.RedirectStandardError==status || login.RedirectStandardInput==status ||
                    login.WorkingDirectory!=Homes[i] || login.EnvironmentVariables["CODEX_HOME"]!=info.EnvironmentVariables["CODEX_HOME"] ||
                    login.EnvironmentVariables["CODEX_ELECTRON_USER_DATA_PATH"]!=null ||
                    login.EnvironmentVariables["NO_PROXY"]!=info.EnvironmentVariables["NO_PROXY"] ||
                    !login.EnvironmentVariables["NO_PROXY"].Split(',').Contains("127.0.0.1"))
                    throw new Exception("Browser login isolation");
            }
        }
        Console.WriteLine("Passed: "+(Count-1)+" numbered profiles, browser login, status and proxy exclusions.");
    }
}
