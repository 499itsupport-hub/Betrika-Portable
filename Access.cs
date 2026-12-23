using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
internal static partial class Fleet {
 static string Origin(string raw){
   Uri u;
   if(String.IsNullOrWhiteSpace(raw))return "—";
   if(!Uri.TryCreate(raw,UriKind.Absolute,out u)||u.Scheme!="https"||u.UserInfo!="")return "недоверенный адрес";
   return u.GetLeftPart(UriPartial.Authority);
 }
 static string PortStatus(){
   try{
     var rows=IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Where(p=>p.Port==22).Select(p=>p.Address.ToString()).Distinct().ToArray();
     return rows.Length==0?"нет LISTEN":"LISTEN  "+String.Join(", ",rows);
   }catch{return "нет данных";}
 }
 static string Summary(){
   string basic="ПК  "+Environment.MachineName+"   •   "+System.Security.Principal.WindowsIdentity.GetCurrent().Name+
     "\nsshd  "+LocalService("sshd")+"   •   TCP 22  "+PortStatus()+"\nVPN IPv4  "+(VpnIp()==""?"—":VpnIp())+"   •   Цель  "+Domain;
   try{
     if(LocalService("Tailscale")!="Running")return basic+"\nTailscale не запущен. Статус VPN неизвестен.";
     var st=Ts.Read<Ts.Status>("status --json");
     var prefs=Ts.Read<Ts.Prefs>("debug prefs");
     return basic+"\nControlURL  "+Origin(prefs.ControlURL)+"\nAuthURL  "+Origin(st.AuthURL)+(String.IsNullOrEmpty(st.AuthURL)?"":"   (путь скрыт)")+
        "\nTailscale  "+st.BackendState+"   •   ShieldsUp  "+(prefs.ShieldsUp==true?"ВКЛ • блокирует входящие":prefs.ShieldsUp==false?"ВЫКЛ":"нет данных");
   }catch{return basic+"\nНе удалось прочитать статус Tailscale.";}
 }
 static string Script(){
   using(var reader=new StreamReader(Assembly.GetExecutingAssembly().GetManifestResourceStream("Access.ps1")))return reader.ReadToEnd();
 }
 static void Wizard(string op){
   if(op!="keys"&&op!="add"&&op!="remove")return;
   string server=op=="add"?Server(ControlServer,true):"";
   if(op=="add"&&(server==""||CloudControl(server)||Inspect()!=Mode.Ours)){
     MessageBox.Show("Требуется подключение к выбранному Headscale. Сверьте адрес сервера и локальный VPN IPv4.");return;
   }
   string question=op=="keys"?"Прочитать только стандартные публичные файлы ключей хоста и показать SHA256?":op=="add"?"Проверить конфликты и открыть мастер точечного правила TCP 22 на "+server+"? Адрес администратора и окончательное согласие запрашиваются отдельно.":"Проверить и предложить снятие только правила Betrika SSH?";
   if(MessageBox.Show(question,"Betrika • права администратора",MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No)!=MessageBoxResult.Yes)return;
   var body=Script();
   if(body.Contains("\"")||server.Contains("'")||server.Contains("\""))throw new InvalidDataException();
   var info=new ProcessStartInfo(PowerPath,"-NoProfile -Command \"& {"+body+"\n} '"+server+"' '"+op+"'\""){
      UseShellExecute=true,Verb="runas",WorkingDirectory=Environment.SystemDirectory,WindowStyle=ProcessWindowStyle.Normal};
   try{using(var process=Process.Start(info))process.WaitForExit();}
   catch(System.ComponentModel.Win32Exception){MessageBox.Show("Окно администратора не открыто. Проверьте согласие UAC.");}
 }
 static void NetworkPanel(){
   var panel=new StackPanel{Margin=new Thickness(20)};
   var dialog=new Window{Title="Betrika • Проверка SSH и VPN",Content=panel,Width=640,SizeToContent=SizeToContent.Height,WindowStartupLocation=WindowStartupLocation.CenterScreen};
   if(win!=null)dialog.Owner=win;
   var status=new TextBlock{Text=Summary(),FontSize=14,TextWrapping=TextWrapping.Wrap,LineHeight=23};
   panel.Children.Add(status);
   panel.Children.Add(new TextBlock{Text="LISTEN означает локальный сокет. Доступность извне зависит от VPN, ACL, брандмауэра и службы. Сверьте IP администратора на сервере Headscale.",TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,12,0,8)});
   Action<string,Action> add=(label,action)=>{
     var b=new Button{Content=label,Height=34,Margin=new Thickness(0,4,0,0)};
     b.Click+=delegate{try{action();status.Text=Summary();}catch{MessageBox.Show("Не удалось завершить действие. Проверьте настройки Windows.");}};
     panel.Children.Add(b);
   };
   add("Обновить",()=>{});
   add("Публичные отпечатки SSH • UAC",()=>Wizard("keys"));
   add("Создать правило для одного VPN-администратора • UAC",()=>Wizard("add"));
   add("Снять правило Betrika SSH • UAC",()=>Wizard("remove"));
   add("Входящие подключения • настройки Tailscale",()=>{
     if(ControlServer==""||CloudControl(ControlServer)||Inspect()!=Mode.Ours){MessageBox.Show("Проверьте выбранный Headscale.");return;}
     if(MessageBox.Show("ShieldsUp защищает все службы. Разрешение входящих затронет весь узел. Убедитесь, что ACL Headscale разрешает только нужному администратору TCP 22 и проверены правила Windows. Открыть Tailscale для ручного выбора «Allow incoming connections»?","Проверка доступа",MessageBoxButton.YesNo,MessageBoxImage.Warning,MessageBoxResult.No)==MessageBoxResult.Yes)
       LaunchSystem(Path.Combine(Path.GetDirectoryName(LoginInfo().FileName),"tailscale-ipn.exe"),"");
   });
   dialog.ShowDialog();
 }
 static void AccessTest(){
   Assert(Origin("https://example.org/register/sample")=="https://example.org");
   Assert(Origin("https://x@example.org/test")=="недоверенный адрес");
   Assert(!Script().Contains("\"")&&Script().Contains("Assert-BetrikaRule"));
   Console.WriteLine("Status origin redaction and local wizard resource verified.");
 }
}
