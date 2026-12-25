using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;

// Only the owner of a stdio turn can answer its requests. Do not assume the
// desktop will see them. No session-wide approvals or policy amendments.
static class RelayInteraction {
    static string Text(Dictionary<string,object> p,string name)=>p.TryGetValue(name,out var v)?v as string:null;
    static IEnumerable<Dictionary<string,object>> Rows(Dictionary<string,object> p,string name){
        if(p.TryGetValue(name,out var items) && items is IEnumerable rows)
            return rows.OfType<Dictionary<string,object>>();
        return Enumerable.Empty<Dictionary<string,object>>();
    }
    internal static bool Answer(RelayChannel channel,RelayChannel.Message request,int i,string turn){
        var p=request.@params;
        if(p==null || Text(p,"turnId")!=turn || Application.Current==null)return false;
        bool input=request.method=="item/tool/requestUserInput";
        bool command=request.method=="item/commandExecution/requestApproval";
        bool change=request.method=="item/fileChange/requestApproval";
        if(!input && !command && !change)return false;
        Application.Current.Dispatcher.BeginInvoke(new Action(()=>{
            if(!RelayWorker.Active().Any(j=>j.profile==i && j.turn==turn))return;
            object result=null;
            try{
                string title=Profiles.Names[i]+" · 接力任务";
                if(input){
                    var answers=new Dictionary<string,object>();
                    foreach(var item in Rows(p,"questions")){
                        var key=Text(item,"id");
                        if(key==null || (item.TryGetValue("isSecret",out var secret) && true.Equals(secret)))break;
                        var options=Rows(item,"options").Select(o=>Text(o,"label")+"  "+Text(o,"description"));
                        var answer=Ask(title+"需要补充信息",Text(item,"question")+"\n\n"+string.Join("\n",options),true);
                        if(string.IsNullOrWhiteSpace(answer))break;
                        answers[key]=new{answers=new[]{answer}};
                    }
                    result=new{answers};
                }else{
                    string details=new JavaScriptSerializer().Serialize(p);
                    var approved=Ask(title+(command?"请求执行命令":"请求修改文件"),
                        (Text(p,"reason")??"请先核对操作范围")+"\n\n"+Text(p,"command")+"\n\n完整请求\n"+details,false);
                    result=new{decision=approved!=null?"accept":"decline"};
                }
            }catch(Exception){/* An unreadable request gets no approval. */}
            try{
                if(result==null)channel.Unsupported(request);
                else channel.Write(new{id=request.id,result});
            }catch(IOException){}catch(InvalidOperationException){}
        }));
        return true;
    }
    static string Ask(string title,string message,bool input){
        var window=new Window{Title=title,Width=560,Height=405,MinWidth=350,MinHeight=270,
            WindowStartupLocation=WindowStartupLocation.CenterScreen,ShowInTaskbar=true};
        var body=new DockPanel{Margin=new Thickness(16)};
        var buttons=new StackPanel{Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right};
        DockPanel.SetDock(buttons,Dock.Bottom);body.Children.Add(buttons);
        var reply=new TextBox{Margin=new Thickness(0,10,0,0),Padding=new Thickness(7)};
        if(input){DockPanel.SetDock(reply,Dock.Bottom);body.Children.Add(reply);}
        var details=new TextBox{Text=message,IsReadOnly=true,TextWrapping=TextWrapping.Wrap,Padding=new Thickness(8),
            VerticalScrollBarVisibility=ScrollBarVisibility.Auto};
        body.Children.Add(details);
        var no=new Button{Content=input?"跳过":"拒绝",IsCancel=true,IsDefault=true};
        var yes=new Button{Content=input?"提交回答":"仅允许本次"};
        foreach(var b in new[]{no,yes}){
            b.Padding=new Thickness(17,6,17,6);b.Margin=new Thickness(8,12,0,0);buttons.Children.Add(b);
        }
        no.Click+=(s,e)=>window.DialogResult=false;
        yes.Click+=(s,e)=>window.DialogResult=true;
        window.Content=body;
        return window.ShowDialog()==true?reply.Text:null;
    }
}
