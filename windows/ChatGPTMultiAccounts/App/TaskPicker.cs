using ChatGPTMultiAccounts.Core;
namespace ChatGPTMultiAccounts.App;

sealed class TaskPicker : Form
{
    public Guid? Selected { get; private set; }
    public TaskPicker(string home,string? target)
    {
        bool switching=target!=null;
        Text=switching?"在主空间切换账号":"接续主空间任务";
        Icon=Theme.AppIcon();Font=Theme.Body;
        StartPosition=FormStartPosition.CenterParent;
        MinimizeBox=MaximizeBox=false;FormBorderStyle=FormBorderStyle.FixedDialog;
        AutoScaleMode=AutoScaleMode.None;
        BackColor=Theme.Window;ForeColor=Theme.Text;
        int S(int d)=>d*DeviceDpi/96;
        ClientSize=new Size(S(710),S(490));
        var head=new Label{Text=switching?$"切换到 {target}":"选择要打开的本地任务",Font=Theme.Heading,AutoEllipsis=true,UseMnemonic=false};
        var note=new Label{Text=switching?
          "将退出主窗口和目标账号的独立窗口，移动登录文件后重开主空间。运行中的任务会中断，请先保存并等待完成。发送消息前请核对账号，确认所选任务的上下文可以与新账号共享。":
          "从主空间的本地记录打开任务。其他账号创建的任务可能不在侧栏中，云端会话和权限不会随账号转移。请确认当前账号可以使用所选内容。", ForeColor=Theme.Secondary};
        var search=new TextBox{PlaceholderText="搜索任务名称、项目文件夹或任务 ID",Font=Theme.Body};
        var list=new ListBox{BackColor=Theme.Card,ForeColor=Theme.Text,HorizontalScrollbar=true,IntegralHeight=false,BorderStyle=BorderStyle.FixedSingle,Font=Theme.Body};
        var info=new Label{ForeColor=Theme.Secondary,AutoEllipsis=true,UseMnemonic=false};
        void Place(Control c,int x,int y,int width,int height){c.SetBounds(S(x),S(y),S(width),S(height));Controls.Add(c);}
        Place(head,20,15,670,29);Place(note,20,51,670,63);Place(search,20,118,670,28);
        var hint=new Label{Text="搜索本地任务", ForeColor=Theme.Secondary};
        search.SetBounds(S(127),S(118),S(563),S(28)); Place(hint,20,120,105,28);
        Place(list,20,154,670,228);Place(info,20,393,670,30);
        Button B(string text,int x,int w,bool accent=false){
            var b=new Button{Text=text};Theme.StyleButton(b,accent);b.AutoSize=false;Place(b,x,435,w,35);return b;}
        var cancel=B("取消",20,86);cancel.DialogResult=DialogResult.Cancel;CancelButton=cancel;
        if(switching)B("只切换账号",420,120).Click+=(_,_)=>{Selected=null;DialogResult=DialogResult.OK;};
        var open=B(switching?"切换并接续":"打开任务",550,140,true);
        open.Enabled=false;
        void Choose(){
            if(list.SelectedItem is LocalTask task){Selected=task.Id; DialogResult=DialogResult.OK;}
        }
        open.Click+=(_,_)=>Choose();
        list.DoubleClick+=(_,_)=>{if(!switching)Choose();};
        list.SelectedIndexChanged+=(_,_)=>{open.Enabled=list.SelectedItem is LocalTask;
            if(list.SelectedItem is LocalTask task)info.Text="已选　"+task.Title;};
        List<LocalTask> tasks;
        try{tasks=LocalTasks.Load(home);}catch(Exception ex){info.Text=ex.Message;search.Enabled=false;return;}
        void Fill(){
            var q=search.Text.Trim();
            list.BeginUpdate();list.Items.Clear();
            foreach(var t in tasks)if(q.Length==0||t.Title.Contains(q,StringComparison.OrdinalIgnoreCase)||t.Folder.Contains(q,StringComparison.OrdinalIgnoreCase)||t.Id.ToString().Contains(q,StringComparison.OrdinalIgnoreCase))list.Items.Add(t);
            list.SelectedIndex=-1;list.EndUpdate();open.Enabled=false;
            info.Text=list.Items.Count>0?$"共 {list.Items.Count} 条本地任务，按最近更新排序。请选择一条任务。":"未找到匹配的本地任务。";
        }
        search.TextChanged+=(_,_)=>Fill();Fill();
        Shown+=(_,_)=>search.Focus();
    }
}
