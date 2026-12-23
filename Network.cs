using System;
using System.IO;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Web.Script.Serialization;
using System.Text.RegularExpressions;

internal static partial class Fleet {
 const string Preset="";
 static string TargetVPN {get{return ControlServer;}}
 static string Domain {get{return String.IsNullOrEmpty(ControlServer)?"не настроен":new Uri(ControlServer).IdnHost;}}
 enum Mode { Checking, Absent, Ready, Ours, Protected, Waiting, Failed, Cloud, CloudActive, Mismatch }
 static Mode current=Mode.Checking;
 static bool probing, enrolling;
 static class Ts {
   internal class Peer { public bool Online {get;set;} }
   internal class Status { public string[] TailscaleIPs {get;set;} public Peer Self {get;set;}  public string BackendState {get;set;} public string AuthURL {get;set;} }
   internal class Prefs { public bool? ShieldsUp {get;set;} public string ControlURL {get;set;} }
   public static ProcessStartInfo Command(string args){
     var i=LoginInfo();i.Arguments=args;i.CreateNoWindow=true;
     i.RedirectStandardOutput=i.RedirectStandardError=true;
     return i;
   }
   public static T Read<T>(string args){
     using(var p=Process.Start(Command(args))){
       var output=p.StandardOutput.ReadToEndAsync();
       p.BeginErrorReadLine();
       if(!p.WaitForExit(4000)){p.Kill();throw new TimeoutException();}
       if(p.ExitCode!=0)throw new InvalidOperationException();
       string json=output.Result;
       if(String.IsNullOrWhiteSpace(json))throw new InvalidDataException();
       return new JavaScriptSerializer{MaxJsonLength=4194304}.Deserialize<T>(json);
     }
   }
 }
 static bool CloudControl(string control){
   string server=(control??"").TrimEnd('/');
   return server=="https://controlplane.tailscale.com"||server=="https://login.tailscale.com";
 }
 static Mode Classify(Ts.Status st,string control,bool adapter,int profiles){
   if(st==null||String.IsNullOrWhiteSpace(st.BackendState))return Mode.Failed;
   string server=(control??"").TrimEnd('/');
   bool ours=TargetVPN!=""&&server==TargetVPN,cloud=CloudControl(server);
   bool active=adapter||(st.TailscaleIPs!=null&&st.TailscaleIPs.Length>0)||(st.Self!=null&&st.Self.Online);
   if(st.BackendState=="Running")return ours?Mode.Ours:cloud?Mode.CloudActive:Mode.Protected;
   if(st.BackendState!="NeedsLogin"&&st.BackendState!="NeedsMachineAuth")return Mode.Protected;
   string auth=(st.AuthURL??"").Trim();
   if(TrustedURL(auth)!="")return ours||server==""?Mode.Waiting:Mode.Mismatch;
   bool standard=Regex.IsMatch(auth,@"\Ahttps://login\.tailscale\.com/a/[A-Za-z0-9_.~-]+/?\z");
   if(auth!=""&&!standard)return Mode.Mismatch;
   if(!ours&&!cloud&&server!="")return Mode.Mismatch;
   if(st.BackendState=="NeedsMachineAuth")return ours&&!standard?Mode.Waiting:Mode.Mismatch;
   if(active)return Mode.Protected;
   if(standard||cloud)return Mode.Cloud;
   return profiles==0?Mode.Ready:Mode.Protected;
 }
 static void TestCloud(){
   var st=new Ts.Status{BackendState="NeedsLogin",AuthURL="https://login.tailscale.com/a/fixture"};
   const string cloud="https://controlplane.tailscale.com";
   Assert(Classify(st,cloud,false,0)==Mode.Cloud);
   Assert(Classify(st,TargetVPN,false,0)==Mode.Cloud);
   Assert(Classify(st,cloud,true,0)==Mode.Protected);
   st.TailscaleIPs=new[]{"example"};Assert(Classify(st,cloud,false,0)==Mode.Protected);st.TailscaleIPs=null;
   st.Self=new Ts.Peer{Online=true};Assert(Classify(st,cloud,false,0)==Mode.Protected);st.Self=null;
   st.BackendState="Running";
   Assert(Classify(st,cloud,false,0)==Mode.CloudActive);
   Assert(Classify(st,TargetVPN,true,1)==Mode.Ours);
   st.BackendState="Starting";Assert(Classify(st,cloud,false,0)==Mode.Protected);
   st.BackendState="NeedsMachineAuth";Assert(Classify(st,cloud,false,0)==Mode.Mismatch);
   st.BackendState="NeedsLogin";st.AuthURL=TargetVPN+"/register/sample";
   Assert(Classify(st,TargetVPN,false,0)==Mode.Waiting);
   Assert(Classify(st,cloud,false,0)==Mode.Mismatch);
   st.AuthURL="https://login.tailscale.com.example.org/a/test";
   Assert(Classify(st,cloud,false,0)==Mode.Mismatch);
   st.AuthURL="";Assert(Classify(st,cloud,false,0)==Mode.Cloud);
   Assert(Classify(st,TargetVPN,false,0)==Mode.Ready);
   Assert(Classify(st,TargetVPN,false,1)==Mode.Protected);
   Assert(Classify(st,"https://example.org",false,0)==Mode.Mismatch);
   Assert(!LoginInfo().Arguments.Contains("force-reauth")&&!LoginInfo().Arguments.Contains("logout"));
   Paint(Mode.Cloud);
   Assert(Btn("VpnAct").Content.ToString()=="К Headscale"&&Txt("Footer").Text.Contains("Tailscale"));
   Paint(Mode.CloudActive);Assert(!Btn("VpnAct").IsEnabled);
   Paint(Mode.Waiting);Assert(Btn("VpnAct").Content.ToString()=="Заявка");
   Console.WriteLine("20 cloud, Headscale, active profile and UI checks passed (offline).");
 }
 static Mode Inspect(){
   try{
     string service=LocalService("Tailscale");
     if(!File.Exists(LoginInfo().FileName)&&service=="не установлена")return Mode.Absent;
     if(service!="Running")return Mode.Failed;
     var st=Ts.Read<Ts.Status>("status --json");
     var prefs=Ts.Read<Ts.Prefs>("debug prefs");
     if(prefs==null||st==null)return Mode.Failed;
     bool adapter=VpnIp()!="";
     var mode=Classify(st,prefs.ControlURL,adapter,0);
     if(mode!=Mode.Ready)return mode;
     var list=Ts.Read<object[]>("switch --list --json");
     return Classify(st,prefs.ControlURL,adapter,list==null?0:list.Length);
   }catch{return Mode.Failed;}
 }
 static void Paint(Mode m){
   current=m;
   var button=Btn("VpnAct");
   button.IsEnabled=!enrolling&&m!=Mode.Checking&&m!=Mode.CloudActive;
   if(ControlServer==""&&m!=Mode.Absent){button.Content="Настройка";button.IsEnabled=!enrolling;Txt("Footer").Text="Headscale не задан. Фактическая сеть и ShieldsUp — в разделе «SSH и VPN».";return;}
   if(m==Mode.Cloud||m==Mode.CloudActive||m==Mode.Mismatch||m==Mode.Protected){
     button.Content=m==Mode.Cloud?"К Headscale":m==Mode.CloudActive?"Другая сеть":"Подробнее";
     Txt("Footer").Text=m==Mode.Cloud?"Выбран облачный Tailscale. Цель — "+Domain+". Нажмите «К Headscale» для отдельного входа.":m==Mode.CloudActive?"Подключён облачный Tailscale. Смена сети заблокирована.":m==Mode.Mismatch?"Сервер и ссылка не соответствуют "+Domain+". Вход заблокирован.":"Текущий профиль защищён. Переключение отключено.";
     Txt("Hint").Text=m==Mode.Cloud?"Облачный вход Tailscale не регистрирует ПК в Headscale.":m==Mode.CloudActive?"Активное соединение Tailscale сохранено.":"Проверьте профиль Tailscale. Сеть не изменена.";
     return;
   }
   button.Content=m==Mode.Absent?"Скачать VPN":m==Mode.Ready?"Подключить":m==Mode.Ours?"Подключено":m==Mode.Waiting?"Заявка":m==Mode.Checking?"Проверка…":"Подробнее";
   Txt("Footer").Text=configError!=""?configError:"Headscale  •  "+Domain+"     "+(m==Mode.Ours?"Подключено. Действующая сеть сохранена.":m==Mode.Protected?"Существующий профиль сохранён. Смена сети отключена.":m==Mode.Waiting?"Нажмите «Заявка», чтобы открыть текущую ссылку.":m==Mode.Failed?"Проверьте службу и доступ к Tailscale.":m==Mode.Checking?"Проверка профиля…":"Вход с подтверждением пользователя и администратора.");
 }
 static async void PollVpn(){
   Paint(current);
   if(probing||enrolling)return;
   probing=true;
   try{var mode=await Task.Run(new Func<Mode>(Inspect));if(!enrolling)Paint(mode);}finally{probing=false;}
 }
 static string Registration(string line){
   var match=Regex.Match(line??"",Regex.Escape(TargetVPN)+@"/(?:register|auth)/[a-zA-Z0-9_.~-]+(?=\s|$)");
   return match.Success?TrustedURL(match.Value):"";
 }
 static async Task<int> LoginDialog(){
   var box=new StackPanel{Margin=new Thickness(22)};
   var info=new TextBlock{Text="Запрашиваем ссылку у "+Domain+"…",TextWrapping=TextWrapping.Wrap,FontSize=15};
   var field=new TextBox{IsReadOnly=true,TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,14,0,14),Padding=new Thickness(8)};
   var copy=new Button{Content="Копировать ссылку",Height=34,IsEnabled=false};
   copy.Click+=delegate{try{Clipboard.SetText(field.Text);copy.Content="Скопировано";}catch{field.SelectAll();field.Focus();}};
   box.Children.Add(info);box.Children.Add(field);box.Children.Add(copy);
   var dlg=new Window{Title="Регистрация • "+Environment.MachineName,Owner=win,Width=540,SizeToContent=SizeToContent.Height,WindowStartupLocation=WindowStartupLocation.CenterOwner,Content=box};
   var start=Ts.Command(LoginInfo().Arguments);
   var done=new TaskCompletionSource<int>();
   using(var p=new Process{StartInfo=start,EnableRaisingEvents=true}){
     DataReceivedEventHandler read=delegate(object sender,DataReceivedEventArgs e){
       if((e.Data??"").Contains("https://login.tailscale.com/a/")){
         dlg.Dispatcher.BeginInvoke(new Action(delegate{if(dlg.IsVisible)info.Text="Получен облачный запрос Tailscale вместо Headscale. Не подтверждайте облачную ссылку. Закройте окно и проверьте профиль."; }));return;
       }
       string url=Registration(e.Data);if(url=="")return;
       dlg.Dispatcher.BeginInvoke(new Action(delegate{
         if(!dlg.IsVisible)return;
         field.Text=url;copy.IsEnabled=true;
         info.Text="Ожидаем одобрения на "+Domain+" для "+Environment.MachineName+". Передайте ссылку только администратору для сверки устройства. Ожидание до 5 минут.";
       }));
     };
     p.OutputDataReceived+=read;p.ErrorDataReceived+=read;
     p.Exited+=delegate{done.TrySetResult(p.ExitCode);};
     dlg.Closed+=delegate{try{if(!p.HasExited)p.Kill();}catch{}done.TrySetResult(-1);};
     if(!p.Start())throw new InvalidOperationException();
     p.BeginOutputReadLine();p.BeginErrorReadLine();
     dlg.Show();
     int code=await done.Task;
     if(dlg.IsVisible)dlg.Close();
     return code;
   }
 }
 static async void VpnClick(){
   if(enrolling)return;bool review=current==Mode.Waiting||current==Mode.Failed;
   enrolling=true;
   try{
     Paint(Mode.Checking);
     var state=await Task.Run(new Func<Mode>(Inspect));
     if(state!=Mode.Absent&&ControlServer==""){Msg("Для своей сети задайте headscale в betrika.ini рядом с программой. Для обычной сети используйте Tailscale.");return;}
     if((review&&state==Mode.Ready)||state==Mode.Waiting||state==Mode.Failed){Paint(state);ExistingRequest();return;}if(state==Mode.Absent){ShowInstaller();return;}
     if(state==Mode.Waiting||state==Mode.Failed){Paint(state);ExistingRequest();return;}if(state==Mode.Mismatch){Msg("Ссылка или выбранный сервер не соответствуют "+Domain+". Проверьте профиль Tailscale. Изменения не внесены.");return;}if(state!=Mode.Ready&&state!=Mode.Cloud){
       Msg(state==Mode.Ours?"Уже подключено к "+Domain+". Изменений нет.":state==Mode.Absent?"Установка не завершена.":state==Mode.Failed?"Не удалось проверить Tailscale. Проверьте службу и права.":"Есть другой профиль или незавершённое подключение. Автоматическое переключение запрещено.");return;
     }
     Paint(state);
     string intro=state==Mode.Cloud?"Выбран облачный вход Tailscale. Он не подключает ПК к нашему серверу. Начать отдельный вход в Headscale? Незавершённая облачная заявка может стать недействительной.\n\n":"";
     if(MessageBox.Show(win,intro+"Зарегистрировать "+Environment.MachineName+" на "+Domain+"?\n"+TargetVPN+"\n\nСервер получит сведения об устройстве. Требуется отдельное одобрение администратора. VPN сохранится после закрытия. Входящие подключения заблокированы, DNS и маршруты сети не принимаются.","Подключить VPN",MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No)!=MessageBoxResult.Yes)return;
     if(await Task.Run(new Func<Mode>(Inspect))!=state||!win.IsVisible||ControlServer!=TargetVPN){Msg("Состояние изменилось. Вход отменён.");return;}
     Paint(Mode.Waiting);
     int code=await LoginDialog();
     var final=await Task.Run(new Func<Mode>(Inspect));
     if(final==Mode.Cloud||final==Mode.Mismatch){Msg("Tailscale не подтвердил вход на "+Domain+". Не используйте облачную ссылку для Headscale. Проверьте выбранный профиль.");return;}if(final==Mode.Waiting){Paint(final);ExistingRequest();return;}Msg(final==Mode.Ours?"Подключено к "+Domain:code==0?"Проверьте статус подключения в Tailscale.":"Ожидание завершено. Подключение не подтверждено. Проверьте Tailscale перед повтором.");
   }catch(Exception e){Msg("Вход не завершён. "+e.GetType().Name);}
   finally{enrolling=false;PollVpn();}
 }
 static bool Pending(Ts.Status value){
   return value!=null && value.BackendState!="Running" &&
     (value.BackendState=="NeedsMachineAuth"||!String.IsNullOrWhiteSpace(value.AuthURL));
 }
 static string TrustedURL(string input){
   if(TargetVPN==""||String.IsNullOrWhiteSpace(input)||input.Length>1024)return "";
   string url=input.Trim();
   return Regex.IsMatch(url,@"\A"+Regex.Escape(TargetVPN)+@"/(?:register|auth)/[A-Za-z0-9_-][A-Za-z0-9_.~-]*/?\z")?url:"";
 }
 sealed class RequestPanel {
   internal readonly StackPanel Box=new StackPanel{Margin=new Thickness(22)};
   internal readonly TextBlock Info=new TextBlock{TextWrapping=TextWrapping.Wrap,FontSize=15};
   internal readonly TextBox Field=new TextBox{IsReadOnly=true,TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,14,0,14),Padding=new Thickness(8)};
   internal readonly Button Copy=new Button{Content="Копировать ссылку",Height=34,Width=180};
   internal readonly Button Open=new Button{Content="Открыть страницу",Height=34,Width=180,Margin=new Thickness(10,0,0,0)};
   internal RequestPanel(){
     Box.Children.Add(Info);Box.Children.Add(Field);
     var row=new StackPanel{Orientation=Orientation.Horizontal};
     row.Children.Add(Copy);row.Children.Add(Open);Box.Children.Add(row);
     Copy.Click+=delegate{
       if(TrustedURL(Field.Text)=="")return;
       try{Clipboard.SetText(Field.Text);Copy.Content="Скопировано";}catch{Field.SelectAll();Field.Focus();}
     };
     Open.Click+=delegate{
       string url=TrustedURL(Field.Text);
       if(url=="")return;
       try{Process.Start(new ProcessStartInfo(url){UseShellExecute=true});}
       catch{Info.Text="Не удалось открыть браузер. Скопируйте ссылку и откройте её вручную.";}
     };
   }
   internal void Render(Ts.Status st){
     string value=Pending(st)?TrustedURL(st.AuthURL):"";
     if(Field.Text!=value){Field.Text=value;Copy.Content="Копировать ссылку";}
     Copy.IsEnabled=Open.IsEnabled=value!="";
     Field.Visibility=value==""?Visibility.Collapsed:Visibility.Visible;
     string fallback=" Откройте вкладку регистрации, которую уже показал Tailscale, или найдите страницу "+Domain+"/register/ в истории браузера. Нажмите «Обновить» для повторного чтения статуса. Новый запрос не создаётся.";
     if(st==null)Info.Text="Не удалось прочитать статус Tailscale. Проверьте службу."+fallback;
     else if(st.BackendState=="Running")Info.Text="Tailscale уже работает. Закройте окно и проверьте сеть на панели.";
     else if(value!="")Info.Text="Ожидается одобрение ПК "+Environment.MachineName+" на "+Domain+". Откройте страницу и передайте Auth ID только вашему администратору. Перед одобрением сверьте имя устройства.";
     else if(!String.IsNullOrWhiteSpace(st.AuthURL))Info.Text="Ссылка не соответствует адресу регистрации "+Domain+". Не передавайте её. Проверьте выбранный сервер в Tailscale.";
     else Info.Text=(st.BackendState=="NeedsMachineAuth"?"Заявка ждёт одобрения администратора. Попросите его проверить устройство "+Environment.MachineName+".":"Tailscale не вернул ссылку.")+fallback;
   }
 }
 static void ExistingRequest(){
   var view=new RequestPanel();
   var refresh=new Button{Content="Обновить",Margin=new Thickness(0,14,0,0),Height=34};
   view.Box.Children.Add(refresh);
   var dialog=new Window{Title="Текущая заявка • "+Environment.MachineName,Owner=win,Width=550,SizeToContent=SizeToContent.Height,WindowStartupLocation=WindowStartupLocation.CenterOwner,Content=view.Box};
   var timer=new System.Windows.Threading.DispatcherTimer{Interval=TimeSpan.FromSeconds(5)};
   Action update=async delegate{
     if(!refresh.IsEnabled||!dialog.IsVisible)return;
     refresh.IsEnabled=false;
     Ts.Status st=null;
     try{st=await Task.Run(()=>Ts.Read<Ts.Status>("status --json"));}catch{}
     if(dialog.IsVisible){view.Render(st);refresh.IsEnabled=true;}
   };
   view.Render(null);view.Info.Text="Читаем текущую заявку Tailscale…";
   refresh.Click+=delegate{update();};timer.Tick+=delegate{update();};
   dialog.Loaded+=delegate{timer.Start();update();};
   dialog.Closed+=delegate{timer.Stop();view.Field.Clear();};
   dialog.ShowDialog();
 }
 static void TestRequests(){
   var view=new RequestPanel();
   var serializer=new JavaScriptSerializer();
   var sample=serializer.Deserialize<Ts.Status>("{\"BackendState\":\"NeedsLogin\",\"AuthURL\":\""+TargetVPN+"/register/sample_ID-42\"}");
   view.Render(sample);
   Assert(Pending(sample)&&view.Copy.IsEnabled&&view.Open.IsEnabled&&view.Field.Text==sample.AuthURL);
   foreach(string bad in new[]{TargetVPN+".example.org/register/test", TargetVPN+"@example.org/register/test",TargetVPN+"/register/../else",TargetVPN+"/register/X?redirect=abc", "http://example.org/register/test",TargetVPN+"/register/"}){
     sample.AuthURL=bad;view.Render(sample);Assert(!view.Open.IsEnabled&&!view.Copy.IsEnabled&&view.Field.Text=="");
   }
   sample.BackendState="NeedsMachineAuth";sample.AuthURL="";view.Render(sample);
   Assert(Pending(sample)&&!view.Open.IsEnabled&&view.Info.Text.Contains("одобрения"));
   sample.AuthURL=TargetVPN+"/register/example";view.Render(sample);Assert(view.Copy.IsEnabled);
   sample.BackendState="Running";view.Render(sample);Assert(!Pending(sample)&&view.Field.Text=="");
   view.Render(null);Assert(!view.Open.IsEnabled&&view.Info.Text.Contains("Обновить"));
   Console.WriteLine("Existing request panel: 11 offline status and URL checks passed.");
 }

 static void TestNetwork(){TestRequests();TestCloud();
   Assert(Registration(" https://example.org/register/test")=="");
   Assert(Registration(" "+TargetVPN+"/register/test")==TargetVPN+"/register/test");
   Assert(LoginInfo().Arguments.StartsWith("login --login-server="+TargetVPN+" "));
   Console.WriteLine("VPN checks OK. Local mode: "+Inspect());
 }
}
