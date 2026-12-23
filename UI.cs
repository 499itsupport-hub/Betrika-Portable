using System;
using System.IO;
using System.Diagnostics;
using System.Linq;
using System.ServiceProcess;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Reflection;
internal static partial class Fleet {
 [DllImport("kernel32.dll")] static extern bool AllocConsole();
 static Window win;
 static string address="",configError="";
 static DispatcherTimer tick;
 static bool busy;
 static T El<T>(string n) where T:FrameworkElement {return (T)win.FindName(n);}
 static Button Btn(string n){return El<Button>(n);}
 static TextBlock Txt(string n){return El<TextBlock>(n);}
 static Brush Ink(string value){return (Brush)new BrushConverter().ConvertFromString(value);}
 static void Msg(string value){MessageBox.Show(win,value,"Betrika Portable",MessageBoxButton.OK,MessageBoxImage.Information);}
 static void Link(string id,Action a){
   Btn(id).Click+=delegate{
     if(busy)return;
     busy=true;
     try{a();}catch(Exception e){Msg("Действие не завершено. "+e.Message);}
     finally{busy=false;RefreshPanel();}
   };
 }
 static void Child(string mode){
   Process.Start(new ProcessStartInfo(Assembly.GetExecutingAssembly().Location,mode){UseShellExecute=true,WorkingDirectory=Environment.SystemDirectory});
 }
 static void Capture(Action a){
   var old=Console.Out;var log=new StringWriter();
   try{Console.SetOut(log);a();}finally{Console.SetOut(old);}
   if(log.ToString().Trim()!="")Msg(log.ToString().Trim());
 }
 static string Boot(string service){
   try{using(var key=Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\"+service)){
     switch(Convert.ToInt32(key.GetValue("Start"))){case 2:return "Автоматически";case 3:return "Вручную";case 4:return "Отключена";}
   }}catch{}return "Режим неизвестен";
 }
 static string LabelState(string s){
   switch(s){case "Running":return "Работает";case "Stopped":return "Остановлена";case "StartPending":return "Запускается";case "StopPending":return "Завершается";case "Paused":return "Приостановлена";case "не установлена":return "Нет службы";case "нет данных":return "Нет данных";default:return s;}
 }
 static void Row(string n,string install,string state,string mode,string act,bool ok){
   Txt(n+"Install").Text=install;
   Txt(n+"State").Text=state;
   Txt(n+"State").Foreground=Ink(ok?"#087354":"#A4530A");
   Txt(n+"Mode").Text=mode;
   var b=Btn(n+"Act");b.Content=act;
   b.Background=Ink(ok?"#EDF2F9":"#FFF0D7");b.Foreground=Ink(ok?"#234B7A":"#894208");
 }
 static string SystemTool(string rel){return Path.Combine(Environment.SystemDirectory,rel);}
 static string VersionOf(string file){
   try{return FileVersionInfo.GetVersionInfo(file).FileVersion.Split(' ')[0];}catch{return "Версия неизвестна";}
 }
 static string InstallText(bool exists){return exists?"Установлен":"Не установлен";}
 static string SvcText(string state){return state=="нет данных"?"Не определено":InstallText(state!="не установлена");}
 static string PowerPath=SystemTool(@"WindowsPowerShell\v1.0\powershell.exe");
 static string ClientPath=SystemTool(@"OpenSSH\ssh.exe");
 static void RefreshPanel(){
   if(busy)return;
   string vpn=LocalService("Tailscale"),ss=LocalService("sshd");
   bool app=File.Exists(LoginInfo().FileName),client=File.Exists(ClientPath),power=File.Exists(PowerPath);
   bool server=ss!="не установлена"&&ss!="нет данных";
   bool v=app&&vpn=="Running",s=ss=="Running";
   address=v?VpnIp():"";
   bool hasIP=address!="";
   Txt("IP").Text=hasIP?address:"Нет адреса";Btn("CopyIP").IsEnabled=hasIP;
   Row("Vpn",app&&vpn=="не установлена"?"Частично":!app&&vpn=="не установлена"?"Не установлен":!app?"Нет клиента":SvcText(vpn),LabelState(vpn),app?Boot("Tailscale"):"",!app?"Скачать":!v?"Службы":!hasIP?"Войти":"Открыть",v&&hasIP);
   Row("Server",SvcText(ss),LabelState(ss),server?Boot("sshd"):"",ss=="не установлена"?"Установить":ss=="Stopped"&&Boot("sshd")!="Отключена"?"Запустить":s?"Отпечатки":"Службы",s);
   Row("Client",InstallText(client),client?"Доступен":"Отсутствует",client?VersionOf(ClientPath):"Для входа по SSH",client?"Сведения":"Компоненты",client);
   Row("PS",InstallText(power),power?"Доступен":"Отсутствует",power?VersionOf(PowerPath):"Для диагностики",power?"Открыть":"Справка",power);
   Btn("SSH").IsEnabled=client;Btn("GPT").IsEnabled=client&&power&&configError=="";
   int total=(app&&vpn!="не установлена"&&vpn!="нет данных"?1:0)+(server?1:0)+(client?1:0)+(power?1:0);
   Txt("Count").Text="Установлено "+total+" из 4";
   bool good=total==4&&s&&v&&hasIP;
   El<Border>("Chip").Background=Ink(good?"#DAF7EE":"#FFF0D7");
   Txt("Count").Foreground=Ink(good?"#08634D":"#894208");
   Txt("Hint").Text=!app?"Установите Tailscale для подключения к VPN.":!v?"Проверьте службу Tailscale в Windows.":!hasIP?"Войдите в Tailscale для получения VPN-адреса.":ss=="не установлена"?"Для входа на этот ПК установите OpenSSH Server.":!s?"Проверьте запуск службы OpenSSH Server.":!client?"Для исходящих подключений установите клиент OpenSSH.":!power?"Проверьте наличие Windows PowerShell.":"Обе службы работают. Все компоненты установлены.";
   Txt("Footer").Text=configError!=""?configError:"Показано состояние этого ПК. Вход по SSH проверяется отдельно.  "+(Endpoint==""?"Fleet не настроен.":"Fleet доступен в меню консоли.");
   Txt("Stamp").Text="Проверено в "+DateTime.Now.ToString("HH:mm:ss");
 }
 static void LaunchSystem(string path,string args){
   Process.Start(new ProcessStartInfo(path,args){UseShellExecute=true,WorkingDirectory=Environment.SystemDirectory});
 }
 static void Services(){LaunchSystem(SystemTool("mmc.exe"),"services.msc");}
 static void VpnClick(){
   string cli=LoginInfo().FileName;
   if(!File.Exists(cli)){Capture(ShowInstaller);return;}
   if(LocalService("Tailscale")!="Running"){Services();return;}
   if(address==""&&ControlServer!=""&&configError==""){Child("--vpn");return;}
   string ui=Path.Combine(Path.GetDirectoryName(cli),"tailscale-ipn.exe");
   if(File.Exists(ui))LaunchSystem(ui,"");else Msg("Откройте Tailscale через меню «Пуск». Для своего Headscale задайте headscale в betrika.ini.");
 }
 static void ServerClick(){
   string st=LocalService("sshd");
   if(st=="не установлена")Capture(AskSsh);
   else if(st=="Stopped"&&Boot("sshd")!="Отключена")Capture(LocalStartMenu);
   else if(st=="Running")Child("--keys");
   else Services();
 }

 static void Wire(){
   Txt("Machine").Text=Environment.MachineName;
   Link("Refresh",()=>{});
   Link("CopyIP",()=>{if(address!=""){Clipboard.SetText(address);Msg("VPN-адрес скопирован.");}});
   Link("VpnAct",VpnClick);Link("ServerAct",ServerClick);
   Link("ClientAct",()=>{if(File.Exists(ClientPath))Msg("OpenSSH Client  "+VersionOf(ClientPath)+"\n"+ClientPath+"\n\nДля входа на другой ПК используйте кнопку «Войти по SSH».");else LaunchSystem("ms-settings:optionalfeatures","");});
   Link("PSAct",()=>{if(File.Exists(PowerPath))LaunchSystem(PowerPath,"-NoProfile");else Msg("Проверьте системные компоненты Windows PowerShell 5.1.");});
   Link("SSH",()=>Child("--login"));Link("GPT",()=>Child("--guided"));Link("Menu",()=>Child("--console"));
   Link("ReportBtn",()=>Capture(ExportReport));
   RefreshPanel();
   tick=new DispatcherTimer{Interval=TimeSpan.FromSeconds(5)};
   tick.Tick+=delegate{try{RefreshPanel();}catch{Txt("Stamp").Text="Ошибка обновления";}};
   tick.Start();win.Closed+=delegate{tick.Stop();};
 }
 static bool Elevated(){
   using(var me=WindowsIdentity.GetCurrent())return new WindowsPrincipal(me).IsInRole(WindowsBuiltInRole.Administrator);
 }
 static void CheckWindow(){
   if(Txt("Machine").Text!=Environment.MachineName||Txt("Count").Text.Length==0)throw new Exception("Invalid UI");
   foreach(string id in new[]{"VpnAct","ServerAct","ClientAct","PSAct","SSH","GPT","Menu","ReportBtn","CopyIP","Refresh"})
     if(Btn(id).Content==null)throw new Exception(id);
   if(LabelState("Stopped")!="Остановлена"||SvcText("не установлена")!="Не установлен"||SvcText("нет данных")!="Не определено")throw new Exception("Status mapping");
   var root=(FrameworkElement)win.Content;
   root.Measure(new Size(850,650));root.Arrange(new Rect(0,0,850,650));root.UpdateLayout();
   var bmp=new RenderTargetBitmap(850,650,96,96,PixelFormats.Pbgra32);
   bmp.Render(root);
   var png=new PngBitmapEncoder();png.Frames.Add(BitmapFrame.Create(bmp));
   using(var file=File.Create("Preview.png"))png.Save(file);
   using(var log=new StreamWriter("checks.txt")){
     log.WriteLine(Txt("Count").Text);
     foreach(string id in new[]{"Vpn","Server","Client","PS"})log.WriteLine(id+" "+Txt(id+"Install").Text+" "+Txt(id+"State").Text+" "+Txt(id+"Mode").Text);
     Console.SetOut(log);SelfTest();
   }
 }
 [STAThread] static int Main(string[] args){
   bool test=args.Length==1&&args[0]=="--ui-test";
   try{
     if(!test&&args.Length>0){
       AllocConsole();
       if(args[0]=="--console")return Classic(new string[0]);
       if(!new[]{"--login","--guided","--keys","--vpn"}.Contains(args[0]))return Classic(args);
       if(Elevated()||Process.GetCurrentProcess().SessionId==0||Console.IsInputRedirected)return 2;
       Console.Title="Betrika Portable 6.3";
       try{
         if(args[0]=="--keys")ShowHostKeys();
         else if(args[0]=="--login")AdminLogin();
         else {Configure();System.Net.ServicePointManager.SecurityProtocol=System.Net.SecurityProtocolType.Tls12;
           if(args[0]=="--vpn")ConnectVpn();else GuidedSSH();}
       }catch(Exception e){Console.WriteLine("Действие прервано. "+e.GetType().Name);}
       Console.WriteLine("\nДля закрытия нажмите Enter.");Console.ReadLine();return 0;
     }
     if(!test&&(Elevated()||Process.GetCurrentProcess().SessionId==0)){MessageBox.Show("Запустите Betrika от обычного пользователя Windows.");return 2;}
     try{Configure();}catch{Endpoint="";ControlServer="";configError="Проверьте betrika.ini рядом с EXE и перезапустите программу.";}
     var app=new Application();
     using(var stream=Assembly.GetExecutingAssembly().GetManifestResourceStream("Main.xaml"))
       win=(Window)System.Windows.Markup.XamlReader.Load(stream);
     win.MaxHeight=SystemParameters.WorkArea.Height;
     Wire();
     if(test){CheckWindow();return 0;}
     return app.Run(win);
   }catch(Exception ex){
     if(test)File.WriteAllText("failure.txt",ex.ToString());else MessageBox.Show(ex.Message,"Betrika Portable");
     return 1;
   }
 }
}
